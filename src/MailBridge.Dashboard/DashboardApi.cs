using System.Globalization;
using System.Text;
using System.Text.Json;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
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

    private static async Task<(BackupCreateRequest? Request, IResult? Error)> ReadBackupCreateRequestAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        const int maximumBytes = 16 * 1024;
        if (!request.HasJsonContentType())
        {
            // Older clients posted no body at all. Treat that as an empty request and reject only
            // payloads that actually carry data in another content type.
            bool hasBody = request.ContentLength is > 0
                || (request.ContentLength is null && request.Headers.TransferEncoding.Count > 0);
            return hasBody
                ? (null, Results.Json(
                    new BackupStartResult(false, "The backup request body must be JSON.", null),
                    statusCode: 415))
                : (null, null);
        }

        if (request.ContentLength is > maximumBytes)
        {
            return (null, Results.Json(
                new BackupStartResult(false, "The backup request body is too large.", null),
                statusCode: 413));
        }

        string body;
        using (StreamReader reader = new(
            request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024,
            leaveOpen: true))
        {
            char[] buffer = new char[maximumBytes + 1];
            int total = 0;
            while (total <= maximumBytes)
            {
                int read = await reader.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            if (total > maximumBytes)
            {
                return (null, Results.Json(
                    new BackupStartResult(false, "The backup request body is too large.", null),
                    statusCode: 413));
            }

            body = new string(buffer, 0, total);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            BackupCreateRequest? createRequest = JsonSerializer.Deserialize<BackupCreateRequest>(body, _web);
            return (createRequest, null);
        }
        catch (JsonException)
        {
            return (null, Results.Json(
                new BackupStartResult(false, "The backup request body is not valid JSON.", null),
                statusCode: 400));
        }
    }

    /// <summary>Maps the dashboard endpoints on the application.</summary>
    /// <param name="app">The web application.</param>
    /// <param name="services">The application services over the shared archive.</param>
    /// <param name="store">The concrete store, for the summary queries.</param>
    /// <param name="supervisor">The sync service supervisor.</param>
    /// <param name="startedUtc">When the dashboard started.</param>
    /// <param name="paths">The resolved data directory layout.</param>
    public static void Map(
        WebApplication app,
        ApplicationServices services,
        SqliteMailStore store,
        SyncServiceSupervisor supervisor,
        DateTimeOffset startedUtc,
        MailBridgePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string logDirectory = paths.LogsDirectory;
        string dataDirectory = paths.DataDirectory;
        BackupOperationManager backups = new(paths, store, supervisor, app.Lifetime.ApplicationStopping);

        // A restore replaces the database files underneath the dashboard. Reject other API calls while
        // it runs so polling pages cannot open a connection mid-restore or compete with the restart.
        app.Use(async (context, next) =>
        {
            if (backups.IsRestoreInProgress
                && context.Request.Path.StartsWithSegments("/api")
                && !context.Request.Path.StartsWithSegments("/api/v1/backups")
                && !context.Request.Path.StartsWithSegments("/api/v1/logs"))
            {
                await Results.Json(
                    new OperationResult(false, "A restore operation is running. Wait for it to finish before using the dashboard."),
                    statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        });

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
                List<object> folderDetails = [];
                foreach (Folder folder in folders)
                {
                    folderNames[folder.Id] = folder.Name;
                    int folderMessages = await services.Store.CountMessagesAsync(folder.Id, ct).ConfigureAwait(false);
                    messages += folderMessages;
                    if (folder.Type.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
                    {
                        inboxTotal = folder.TotalMessages;
                    }

                    if (!folder.Virtual && folder.TotalMessages is { } total)
                    {
                        accountProviderTotal = (accountProviderTotal ?? 0) + total;
                    }

                    // The provider's own count for a folder is not always the number of messages the
                    // folder holds, so the dashboard shows both numbers side by side.
                    folderDetails.Add(new
                    {
                        id = folder.Id,
                        name = folder.Name,
                        fullName = folder.FullName,
                        type = folder.Type,
                        isVirtual = folder.Virtual,
                        storedMessages = folderMessages,
                        providerTotal = folder.TotalMessages,
                    });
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
                    pendingFolders = states.TryGetValue(account.Id, out SyncAccountState? pendingState)
                        ? pendingState.PendingFolders ?? []
                        : [],
                    folderDetails,
                    environmentVariables = await services.Store.ListAccountEnvironmentAsync(account.Id, ct).ConfigureAwait(false),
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

        app.MapGet("/api/v1/accounts/{id:guid}/environment", async (Guid id, CancellationToken ct) =>
        {
            Account? account = await services.Store.GetAccountAsync(id, ct).ConfigureAwait(false);
            if (account is null)
            {
                return Results.Json(new OperationResult(false, "the account was not found."), statusCode: 404);
            }

            IReadOnlyList<AccountEnvironmentEntry> entries = await services.Store
                .ListAccountEnvironmentAsync(id, ct)
                .ConfigureAwait(false);
            return Results.Json(entries);
        });

        app.MapPut("/api/v1/accounts/{id:guid}/environment/{name}", async (Guid id, string name, SetEnvironmentVariableRequest? request, CancellationToken ct) =>
        {
            Account? account = await services.Store.GetAccountAsync(id, ct).ConfigureAwait(false);
            if (account is null)
            {
                return Results.Json(new OperationResult(false, "the account was not found."), statusCode: 404);
            }

            if (!SqliteMailStore.IsValidAccountEnvironmentName(name))
            {
                return Results.Json(
                    new OperationResult(false, "Use letters, digits and underscores for the variable name, starting with a letter or underscore."),
                    statusCode: 400);
            }

            if (request is null || string.IsNullOrEmpty(request.Value))
            {
                return Results.Json(new OperationResult(false, "a value is required."), statusCode: 400);
            }

            string normalizedName = name.Trim().ToUpperInvariant();
            try
            {
                await services.Store.SetAccountEnvironmentAsync(id, normalizedName, request.Value, ct).ConfigureAwait(false);
            }
            catch (MailStoreException ex)
            {
                return Results.Json(new OperationResult(false, ex.Message), statusCode: 400);
            }

            return Results.Json(
                new OperationResult(true, "The environment variable " + normalizedName + " was saved for " + account.Address + "."));
        });

        app.MapDelete("/api/v1/accounts/{id:guid}/environment/{name}", async (Guid id, string name, CancellationToken ct) =>
        {
            Account? account = await services.Store.GetAccountAsync(id, ct).ConfigureAwait(false);
            if (account is null)
            {
                return Results.Json(new OperationResult(false, "the account was not found."), statusCode: 404);
            }

            if (!SqliteMailStore.IsValidAccountEnvironmentName(name))
            {
                return Results.Json(
                    new OperationResult(false, "Use letters, digits and underscores for the variable name, starting with a letter or underscore."),
                    statusCode: 400);
            }

            string normalizedName = name.Trim().ToUpperInvariant();
            bool removed = await services.Store.RemoveAccountEnvironmentAsync(id, normalizedName, ct).ConfigureAwait(false);
            return removed
                ? Results.Json(new OperationResult(true, "The environment variable " + normalizedName + " was removed from " + account.Address + "."))
                : Results.Json(
                    new OperationResult(false, "The environment variable " + normalizedName + " is not set for " + account.Address + "."),
                    statusCode: 404);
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

        app.MapGet("/api/v1/backups", async (CancellationToken ct) =>
        {
            try
            {
                IReadOnlyList<BackupListItemView> items = await backups.ListBackupsAsync(ct).ConfigureAwait(false);
                return Results.Json(new
                {
                    directory = backups.BackupsDirectory,
                    items,
                    operation = backups.GetOperation(),
                });
            }
            catch (MailStoreException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 500);
            }
        });

        app.MapGet("/api/v1/backups/status", () =>
        {
            return Results.Json(new { operation = backups.GetOperation() });
        });

        app.MapPost("/api/v1/backups", async (HttpRequest request, CancellationToken ct) =>
        {
            (BackupCreateRequest? createRequest, IResult? error) = await ReadBackupCreateRequestAsync(request, ct).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            BackupStartResult result = backups.StartBackup(createRequest?.IncludeSecrets == true);
            return Results.Json(result, statusCode: result.Started ? 200 : 409);
        });

        app.MapDelete("/api/v1/backups/{name}", (string name) =>
        {
            BackupDeleteResult result = backups.DeleteBackup(name);
            int statusCode = result.Outcome switch
            {
                BackupDeleteOutcome.Removed => StatusCodes.Status200OK,
                BackupDeleteOutcome.InvalidName => StatusCodes.Status400BadRequest,
                BackupDeleteOutcome.NotFound => StatusCodes.Status404NotFound,
                BackupDeleteOutcome.Busy => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status500InternalServerError,
            };

            return Results.Json(new { removed = result.Removed, message = result.Message }, statusCode: statusCode);
        });

        app.MapPost("/api/v1/backups/{name}/restore", (string name, RestoreConfirmation? request, CancellationToken ct) =>
        {
            if (request is null || !request.Confirm)
            {
                return Results.Json(
                    new BackupStartResult(false, "Confirm the restore before replacing local data.", backups.GetOperation()),
                    statusCode: 400);
            }

            if (!backups.TryResolveBackupName(name, out string archivePath))
            {
                return Results.Json(
                    new BackupStartResult(false, "The backup name is not valid.", backups.GetOperation()),
                    statusCode: 400);
            }

            if (!File.Exists(archivePath))
            {
                return Results.Json(
                    new BackupStartResult(false, "The backup archive was not found.", backups.GetOperation()),
                    statusCode: 404);
            }

            BackupStartResult result = backups.StartRestoreFromArchive(archivePath, Path.GetFileName(archivePath));
            return Results.Json(result, statusCode: result.Started ? 200 : 409);
        });

        app.MapPost("/api/v1/backups/restore-upload", async (HttpContext context, CancellationToken ct) =>
        {
            BackupStartResult reservation = backups.BeginUpload();
            if (!reservation.Started || reservation.Operation is null)
            {
                return Results.Json(reservation, statusCode: 409);
            }

            Guid operationId = reservation.Operation.Id;
            string? temporaryPath = null;

            IResult Fail(string message)
            {
                BackupStartResult aborted = backups.AbortUpload(operationId, message);
                return Results.Json(aborted, statusCode: 400);
            }

            try
            {
                if (!context.Request.HasFormContentType)
                {
                    return Fail("Choose a backup zip file to upload.");
                }

                IFormCollection form;
                try
                {
                    form = await context.Request.ReadFormAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return Fail("The upload was cancelled.");
                }
                catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException)
                {
                    return Fail("The upload could not be read: " + ex.Message);
                }

                if (!string.Equals(form["confirm"].ToString(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return Fail("Confirm the restore before replacing local data.");
                }

                IFormFile? file = form.Files.GetFile("file");
                if (file is null || file.Length <= 0)
                {
                    return Fail("Choose a non-empty backup zip file to upload.");
                }

                string archiveName = Path.GetFileName(file.FileName);
                if (string.IsNullOrWhiteSpace(archiveName))
                {
                    archiveName = "uploaded-backup.zip";
                }

                if (!archiveName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    return Fail("Choose a .zip backup archive.");
                }

                temporaryPath = Path.Combine(
                    Path.GetTempPath(),
                    "mailbridge-restore-upload-" + operationId.ToString("N", CultureInfo.InvariantCulture) + ".zip");
                try
                {
                    await using FileStream output = new(
                        temporaryPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        81920,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using Stream input = file.OpenReadStream();
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return Fail("The upload was cancelled.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Fail("The uploaded archive could not be saved: " + ex.Message);
                }

                string uploadedPath = temporaryPath;
                temporaryPath = null;
                BackupStartResult started = backups.LaunchUploadedRestore(operationId, uploadedPath, archiveName);
                if (!started.Started)
                {
                    TryDeleteFile(uploadedPath);
                    return Results.Json(started, statusCode: 409);
                }

                return Results.Json(started, statusCode: 200);
            }
            finally
            {
                if (temporaryPath is not null)
                {
                    TryDeleteFile(temporaryPath);
                }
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

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup of the uploaded temporary archive.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup of the uploaded temporary archive.
        }
    }
}

internal sealed record RestoreConfirmation(bool Confirm);

internal sealed record BackupCreateRequest(bool IncludeSecrets);

internal sealed record SetEnvironmentVariableRequest(string? Value);
