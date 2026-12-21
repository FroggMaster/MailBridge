using System.Globalization;
using System.Text.Json;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Storage;

namespace MailBridge.Dashboard;

/// <summary>
/// The operator facing API of the dashboard. Account data is read from the shared archive directly;
/// runtime state and actions that need the running workers go to the sync service through
/// <see cref="SyncServiceSupervisor"/>.
/// </summary>
public static class DashboardApi
{
    private static readonly JsonSerializerOptions _web = new(JsonSerializerDefaults.Web);

    /// <summary>Maps the dashboard endpoints on the application.</summary>
    /// <param name="app">The web application.</param>
    /// <param name="services">The application services over the shared archive.</param>
    /// <param name="store">The concrete store, for the summary queries.</param>
    /// <param name="supervisor">The sync service supervisor.</param>
    /// <param name="startedUtc">When the dashboard started.</param>
    /// <param name="logDirectory">The directory the shared log file lives in.</param>
    /// <param name="dataDirectory">The data directory the dashboard is using.</param>
    public static void Map(
        WebApplication app,
        ApplicationServices services,
        SqliteMailStore store,
        SyncServiceSupervisor supervisor,
        DateTimeOffset startedUtc,
        string logDirectory,
        string dataDirectory)
    {
        app.MapGet("/api/v1/status", async (CancellationToken ct) =>
        {
            SyncServiceStatus? service = await supervisor.GetStatusAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, SyncAccountState> states = service?.Accounts.ToDictionary(static a => a.Id) ?? [];
            IReadOnlyList<Account> accounts = await services.Store.ListAccountsAsync(ct).ConfigureAwait(false);

            List<object> accountItems = [];
            Dictionary<Guid, string> folderNames = [];
            long storedMessages = 0;
            int folderCount = 0;
            long attachments = 0;
            long providerTotal = 0;
            bool anyProviderTotal = false;
            foreach (Account account in accounts)
            {
                IReadOnlyList<Folder> folders = await services.Store.ListFoldersAsync(account.Id, ct).ConfigureAwait(false);
                int messages = 0;
                int? inboxTotal = null;
                int? accountProviderTotal = null;
                foreach (Folder folder in folders)
                {
                    folderNames[folder.Id] = folder.Name;
                    messages += await services.Store.CountMessagesAsync(folder.Id, ct).ConfigureAwait(false);
                    if (folder.Type.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
                    {
                        inboxTotal = folder.TotalMessages;
                    }

                    if (!folder.Virtual && folder.TotalMessages is { } total)
                    {
                        accountProviderTotal = (accountProviderTotal ?? 0) + total;
                    }
                }

                int accountAttachments = await store.CountAttachmentsAsync(account.Id, ct).ConfigureAwait(false);
                storedMessages += messages;
                folderCount += folders.Count;
                attachments += accountAttachments;
                if (accountProviderTotal is { } providerCount)
                {
                    providerTotal += providerCount;
                    anyProviderTotal = true;
                }

                states.TryGetValue(account.Id, out SyncAccountState? state);
                string authState = service is null ? "service stopped" : state?.AuthenticationState ?? "unknown";
                accountItems.Add(new
                {
                    id = account.Id,
                    displayName = account.DisplayName,
                    address = account.Address,
                    providerId = account.ProviderId,
                    enabled = account.Enabled,
                    paused = account.Paused,
                    state = authState,
                    messagesStored = messages,
                    folders = folders.Count,
                    hasLocalPassword = !string.IsNullOrEmpty(account.LocalPasswordHash),
                    lastSyncUtc = state?.LastSyncUtc,
                    lastHumanLoginUtc = account.LastHumanLoginUtc,
                    lastError = state?.LastError,
                    inboxTotal,
                    providerTotal = accountProviderTotal,
                    remainingToSync = accountProviderTotal is { } accountTotal ? Math.Max(0, accountTotal - messages) : (int?)null,
                });
            }

            IReadOnlyList<OutgoingMessage> allQueued = await services.Store.ListOutgoingAsync(null, 1000, ct).ConfigureAwait(false);
            // The queue shows only messages that are still waiting for delivery or need operator attention;
            // delivered, cancelled and permanently failed rows are history, not queue.
            List<OutgoingMessage> active = allQueued.Where(static m => IsActive(m.State)).ToList();
            int queuedMessages = active.Count;
            List<QueuedMessage> queue = active
                .OrderByDescending(static m => m.CreatedUtc)
                .Take(25)
                .Select(static m => new QueuedMessage(m.Id, m.AccountId, m.Subject, m.To, m.State.ToString(), m.Attempts, m.CreatedUtc, m.LastError))
                .ToList();

            IReadOnlyList<Message> recent = await store.ListRecentMessagesAsync(15, ct).ConfigureAwait(false);
            List<StoredMessage> recentMessages = recent
                .Select(m => new StoredMessage(
                    m.Id,
                    folderNames.TryGetValue(m.FolderId, out string? folderName) ? folderName : m.FolderId.ToString("N", CultureInfo.InvariantCulture),
                    m.Subject,
                    m.From,
                    m.DateUtc,
                    m.SizeBytes,
                    m.IsRead,
                    m.IsFlagged,
                    m.LocalUid))
                .ToList();

            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Results.Json(new
            {
                version = ApplicationServices.ProductVersion,
                dataDirectory,
                nowUtc = now,
                dashboard = new
                {
                    startedUtc,
                    uptimeSeconds = (long)(now - startedUtc).TotalSeconds,
                },
                service = new
                {
                    running = service is not null,
                    processId = service?.ProcessId,
                    startedUtc = service?.StartedUtc,
                    uptimeSeconds = service?.UptimeSeconds,
                    endpoint = supervisor.Endpoint,
                },
                totals = new
                {
                    storedMessages,
                    attachments,
                    queuedMessages,
                    accounts = accounts.Count,
                    folders = folderCount,
                    providerTotal = anyProviderTotal ? providerTotal : (long?)null,
                    remainingToSync = anyProviderTotal ? Math.Max(0, providerTotal - storedMessages) : (long?)null,
                },
                listeners = service?.Listeners ?? [],
                accounts = accountItems,
                recentMessages,
                queue,
            });
        });

        app.MapPost("/api/service/start", async (CancellationToken ct) =>
        {
            OperationResult result = await supervisor.StartAsync(ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 500);
        });

        app.MapPost("/api/service/stop", async (CancellationToken ct) =>
        {
            OperationResult result = await supervisor.StopAsync(ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 500);
        });

        app.MapPost("/api/service/restart", async (CancellationToken ct) =>
        {
            OperationResult result = await supervisor.RestartAsync(ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 500);
        });

        app.MapPost("/api/v1/accounts", async (AddAccountRequest request, CancellationToken ct) =>
        {
            OperationResult result = await services.AddAccountAsync(request, ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 400);
        });

        app.MapDelete("/api/v1/accounts/{id:guid}", async (Guid id, CancellationToken ct) =>
        {
            OperationResult result = await services.RemoveAccountAsync(id, ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 404);
        });

        app.MapPost("/api/v1/accounts/{id:guid}/enable", async (Guid id, CancellationToken ct) =>
        {
            OperationResult result = await services.SetEnabledAsync(id, true, ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 404);
        });

        app.MapPost("/api/v1/accounts/{id:guid}/disable", async (Guid id, CancellationToken ct) =>
        {
            OperationResult result = await services.SetEnabledAsync(id, false, ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 404);
        });

        app.MapPost("/api/v1/accounts/{id:guid}/password", async (Guid id, SetPasswordRequest request, CancellationToken ct) =>
        {
            OperationResult result = await services.SetPasswordAsync(id, request.Password, ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 400);
        });

        app.MapPost("/api/v1/accounts/{id:guid}/sync", async (Guid id, CancellationToken ct) =>
        {
            Account? account = await services.Store.GetAccountAsync(id, ct).ConfigureAwait(false);
            if (account is null)
            {
                return Results.Json(new OperationResult(false, "the account was not found."), statusCode: 404);
            }

            OperationResult result = await supervisor.SendAsync("POST", "control/sync/" + id.ToString("N", CultureInfo.InvariantCulture), null, ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 409);
        });

        app.MapPost("/api/v1/accounts/{id:guid}/code", async (Guid id, SetCodeRequest request, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return Results.Json(new OperationResult(false, "a code is required."), statusCode: 400);
            }

            OperationResult result = await supervisor.SendAsync(
                "POST",
                "control/code/" + id.ToString("N", CultureInfo.InvariantCulture),
                JsonSerializer.Serialize(request, _web),
                ct).ConfigureAwait(false);
            return Results.Json(result, statusCode: result.Succeeded ? 200 : 409);
        });

        app.MapGet("/api/v1/accounts/{id:guid}/folders", async (Guid id, CancellationToken ct) =>
        {
            IReadOnlyList<Folder> folders = await services.Store.ListFoldersAsync(id, ct).ConfigureAwait(false);
            return Results.Json(folders.Select(static f => new
            {
                id = f.Id,
                name = f.Name,
                fullName = f.FullName,
                type = f.Type,
                uidValidity = f.UidValidity,
                uidNext = f.UidNext,
                pop3Include = f.Pop3Include,
                totalMessages = f.TotalMessages,
                unreadMessages = f.UnreadMessages,
            }));
        });

        app.MapGet("/api/v1/folders/{folderId:guid}/messages", async (Guid folderId, int? limit, CancellationToken ct) =>
        {
            IReadOnlyList<Message> messages = await services.Store.ListMessagesAsync(folderId, ct).ConfigureAwait(false);
            return Results.Json(messages.Take(Math.Clamp(limit ?? 50, 1, 500)).Select(static m => new StoredMessage(
                m.Id,
                m.FolderId.ToString("N", CultureInfo.InvariantCulture),
                m.Subject,
                m.From,
                m.DateUtc,
                m.SizeBytes,
                m.IsRead,
                m.IsFlagged,
                m.LocalUid)));
        });

        app.MapGet("/api/v1/logs", (int? lines, CancellationToken ct) =>
        {
            string logPath = Path.Combine(logDirectory, "mailbridge.log");
            (string text, long sizeBytes, bool missing) = ReadLogTail(logPath, Math.Clamp(lines ?? 200, 1, 2000));
            return Results.Json(new { path = logPath, sizeBytes, missing, lines = text });
        });

        app.MapPost("/api/v1/logs/open", () =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(logDirectory) { UseShellExecute = true });
                return Results.Json(new OperationResult(true, "Opened " + logDirectory + " in the file manager."));
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                return Results.Json(new OperationResult(false, "The log directory could not be opened: " + ex.Message), statusCode: 500);
            }
        });

        app.MapGet("/api/v1/queue", async (int? limit, CancellationToken ct) =>
        {
            IReadOnlyList<OutgoingMessage> queued = await services.Store.ListOutgoingAsync(null, Math.Clamp(limit ?? 100, 1, 1000), ct).ConfigureAwait(false);
            return Results.Json(queued.Select(static m => new QueuedMessage(m.Id, m.AccountId, m.Subject, m.To, m.State.ToString(), m.Attempts, m.CreatedUtc, m.LastError)));
        });
    }

    private static (string Text, long SizeBytes, bool Missing) ReadLogTail(string path, int maxLines)
    {
        if (!File.Exists(path))
        {
            return (string.Empty, 0, true);
        }

        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            const int MaxBytes = 512 * 1024;
            long start = Math.Max(0, length - MaxBytes);
            stream.Seek(start, SeekOrigin.Begin);
            byte[] buffer = new byte[length - start];
            int read = 0;
            while (read < buffer.Length)
            {
                int count = stream.Read(buffer, read, buffer.Length - read);
                if (count <= 0)
                {
                    break;
                }

                read += count;
            }

            string text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            string[] all = text.Split('\n');
            int skip = start > 0 && all.Length > 1 ? 1 : 0;
            string[] selected = all.Skip(skip).Select(static line => line.TrimEnd('\r')).Where(static line => line.Length > 0).TakeLast(maxLines).ToArray();
            return (string.Join("\n", selected), length, false);
        }
        catch (IOException)
        {
            return (string.Empty, 0, true);
        }
        catch (UnauthorizedAccessException)
        {
            return (string.Empty, 0, true);
        }
    }

    private static bool IsActive(OutgoingState state)
    {
        return state is OutgoingState.Pending
            or OutgoingState.Processing
            or OutgoingState.RetryScheduled
            or OutgoingState.AuthenticationRequired
            or OutgoingState.Uncertain;
    }
}
