using System.Globalization;
using System.Net;
using System.Text;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Protocols;
using MailBridge.Sync;

namespace MailBridge.Service;

/// <summary>
/// The management API and the small status page. They are thin adapters over the application services:
/// no business rule is implemented here.
/// </summary>
public static class ManagementApi
{
    /// <summary>Maps the management endpoints on the application.</summary>
    /// <param name="app">The web application.</param>
    /// <param name="services">The application services.</param>
    /// <param name="runtime">The runtime state.</param>
    /// <param name="options">The bound configuration.</param>
    /// <param name="listeners">The protocol listeners, so the status reports whether they are up.</param>
    public static void Map(WebApplication app, ApplicationServices services, RuntimeState runtime, MailBridgeOptions options, IReadOnlyList<IProtocolListener> listeners)
    {
        IReadOnlyList<ListenerStatus> ListenerStatuses() =>
            listeners.Select(static l => new ListenerStatus(l.Protocol, l.Endpoint, l.IsRunning)).ToList();

        app.MapGet("/", async (CancellationToken ct) =>
            Results.Content(await BuildStatusPageAsync(services, runtime, ListenerStatuses(), ct).ConfigureAwait(false), "text/html; charset=utf-8"));

        app.MapGet("/api/v1/status", async (CancellationToken ct) =>
            Results.Json(await services.GetStatusAsync(runtime.StartedUtc, ListenerStatuses(), ct).ConfigureAwait(false)));

        app.MapGet("/api/v1/accounts", async (CancellationToken ct) =>
        {
            IReadOnlyList<Account> accounts = await services.Store.ListAccountsAsync(ct).ConfigureAwait(false);
            return Results.Json(accounts.Select(a => new
            {
                id = a.Id,
                displayName = a.DisplayName,
                address = a.Address,
                providerId = a.ProviderId,
                enabled = a.Enabled,
                paused = a.Paused,
                hasLocalPassword = !string.IsNullOrEmpty(a.LocalPasswordHash),
                state = services.States.StateOf(a.Id),
                lastSyncUtc = services.States.LastSyncOf(a.Id),
                lastError = services.States.LastErrorOf(a.Id),
            }));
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

        app.MapPost("/api/v1/accounts/{id:guid}/code", (Guid id, SetCodeRequest request, ChallengeCoordinator challenges) =>
        {
            // Passes an operator supplied second factor code to a headless sign-in that is waiting for one.
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return Results.Json(new OperationResult(false, "a code is required."), statusCode: 400);
            }

            bool delivered = challenges.SupplyCode(id, request.Code);
            return Results.Json(
                delivered
                    ? new OperationResult(true, "The code was passed to the pending sign-in.")
                    : new OperationResult(false, "No sign-in is waiting for a code for this account."),
                statusCode: delivered ? 200 : 409);
        });

        app.MapPost("/api/v1/accounts/{id:guid}/sync", async (Guid id, CancellationToken ct) =>
        {
            Account? account = await services.Store.GetAccountAsync(id, ct).ConfigureAwait(false);
            if (account is null)
            {
                return Results.Json(new OperationResult(false, "the account was not found."), statusCode: 404);
            }

            IProviderTransport? transport = runtime.GetTransport(account);
            if (transport is null)
            {
                return Results.Json(new OperationResult(false, "no transport is registered for this account."), statusCode: 400);
            }

            try
            {
                // A manual sync is the same pass the worker runs, with the same window and pacing, so the
                // two paths cannot behave differently.
                SyncWorker worker = app.Services.GetRequiredService<SyncWorker>();
                SyncResult result = await worker.RunAccountAsync(account, transport, ct).ConfigureAwait(false);

                OperationResult outcome = new(
                    result.Completed,
                    "Stored " + result.MessagesStored.ToString(CultureInfo.InvariantCulture)
                    + " new and updated " + result.MessagesUpdated.ToString(CultureInfo.InvariantCulture) + " messages"
                    + (result.Completed ? (result.Paused ? "; paused at the pass allowance." : ".") : "; stopped because " + result.StopReason + "."));
                return Results.Json(outcome, statusCode: result.Completed ? 200 : 502);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                services.States.SetError(account.Id, ex.Message);
                return Results.Json(new OperationResult(false, ex.Message), statusCode: 502);
            }
        });

        app.MapGet("/api/v1/queue", async (int? limit, CancellationToken ct) =>
        {
            IReadOnlyList<OutgoingMessage> queued = await services.Store.ListOutgoingAsync(null, Math.Clamp(limit ?? 100, 1, 1000), ct).ConfigureAwait(false);
            return Results.Json(queued.Select(static m => new QueuedMessage(m.Id, m.AccountId, m.Subject, m.To, m.State.ToString(), m.Attempts, m.CreatedUtc, m.LastError)));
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
                messages = -1,
                uidValidity = f.UidValidity,
                uidNext = f.UidNext,
                pop3Include = f.Pop3Include,
            }));
        });

        app.MapGet("/api/v1/folders/{folderId:guid}/messages", async (Guid folderId, int? limit, CancellationToken ct) =>
        {
            IReadOnlyList<Message> messages = await services.Store.ListMessagesAsync(folderId, ct).ConfigureAwait(false);
            return Results.Json(messages.Take(Math.Clamp(limit ?? 50, 1, 500)).Select(static m => new StoredMessage(
                m.Id,
                m.FolderId.ToString("N"),
                m.Subject,
                m.From,
                m.DateUtc,
                m.SizeBytes,
                m.IsRead,
                m.IsFlagged,
                m.LocalUid)));
        });
    }

    private static async Task<string> BuildStatusPageAsync(
        ApplicationServices services,
        RuntimeState runtime,
        IReadOnlyList<ListenerStatus> listeners,
        CancellationToken ct)
    {
        ServiceStatus status = await services.GetStatusAsync(runtime.StartedUtc, listeners, ct).ConfigureAwait(false);

        StringBuilder html = new();
        html.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"15\">");
        html.Append("<title>MailBridge</title><style>body{font-family:system-ui,sans-serif;margin:2rem;color:#1d2330;}");
        html.Append("table{border-collapse:collapse;margin-top:1rem;}th,td{text-align:left;padding:.4rem .8rem;border-bottom:1px solid #e3e7ee;}");
        html.Append("th{color:#5b6475;font-weight:600;font-size:.85rem;text-transform:uppercase;letter-spacing:.03em;}");
        html.Append("code{background:#f3f5f9;padding:.1rem .35rem;border-radius:4px;}</style></head><body>");
        html.Append("<h1>MailBridge</h1>");
        html.Append("<p>Version ").Append(WebUtility.HtmlEncode(status.Version)).Append(", up ").Append(FormatUptime(status.UptimeSeconds)).Append(".</p>");
        html.Append("<p>Stored messages: <strong>").Append(status.StoredMessages.ToString("N0", CultureInfo.InvariantCulture)).Append("</strong>. Queued outgoing: <strong>")
            .Append(status.QueuedMessages.ToString("N0", CultureInfo.InvariantCulture)).Append("</strong>.</p>");

        html.Append("<p>Listeners: ");
        foreach (ListenerStatus listener in status.Listeners)
        {
            html.Append("<code>").Append(WebUtility.HtmlEncode(listener.Protocol)).Append(' ').Append(WebUtility.HtmlEncode(listener.Endpoint)).Append("</code> ")
                .Append(listener.Running ? "running" : "stopped").Append("; ");
        }

        html.Append("</p>");

        html.Append("<table><thead><tr><th>Account</th><th>State</th><th>Enabled</th><th>Messages</th><th>Folders</th><th>Last sync</th><th>Last error</th></tr></thead><tbody>");
        foreach (AccountStatus account in status.Accounts)
        {
            html.Append("<tr><td>").Append(WebUtility.HtmlEncode(account.Address)).Append("</td><td>")
                .Append(WebUtility.HtmlEncode(account.AuthenticationState)).Append("</td><td>")
                .Append(account.Enabled ? "yes" : "no").Append("</td><td>")
                .Append(account.MessagesStored.ToString("N0", CultureInfo.InvariantCulture)).Append("</td><td>")
                .Append(account.Folders.ToString(CultureInfo.InvariantCulture)).Append("</td><td>")
                .Append(account.LastSyncUtc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "never").Append("</td><td>")
                .Append(WebUtility.HtmlEncode(account.LastError ?? string.Empty)).Append("</td></tr>");
        }

        html.Append("</tbody></table>");
        html.Append("<p style=\"margin-top:1.5rem;color:#5b6475;font-size:.9rem\">Point your mail client at the local IMAP and SMTP listeners with the account address and the local protocol password you set. The API is at <code>/api/v1</code>.</p>");
        html.Append("</body></html>");
        return html.ToString();
    }

    private static string FormatUptime(long seconds)
    {
        TimeSpan span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (span.TotalDays >= 1)
        {
            return ((int)span.TotalDays).ToString(CultureInfo.InvariantCulture) + "d " + span.Hours.ToString(CultureInfo.InvariantCulture) + "h";
        }

        if (span.TotalHours >= 1)
        {
            return span.Hours.ToString(CultureInfo.InvariantCulture) + "h " + span.Minutes.ToString(CultureInfo.InvariantCulture) + "m";
        }

        return span.Minutes.ToString(CultureInfo.InvariantCulture) + "m " + span.Seconds.ToString(CultureInfo.InvariantCulture) + "s";
    }
}
