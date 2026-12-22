using System.Collections.Concurrent;
using System.Globalization;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Protocols;
using MailBridge.Sync;

namespace MailBridge.Service;

/// <summary>
/// The internal control endpoint of the sync service. The dashboard uses it to read the runtime state,
/// ask for a synchronisation pass, submit a second factor code and stop the service. It binds to loopback
/// and is not the operator facing API.
/// </summary>
public static class ControlApi
{
    /// <summary>Maps the control endpoints on the application.</summary>
    /// <param name="app">The web application.</param>
    /// <param name="services">The application services.</param>
    /// <param name="runtime">The runtime state.</param>
    /// <param name="syncWorker">The synchronisation worker.</param>
    /// <param name="challenges">The pending second factor code coordinator.</param>
    /// <param name="listeners">The protocol listeners.</param>
    /// <param name="dataDirectory">The data directory the service is using.</param>
    /// <param name="settingsFingerprint">The fingerprint of the settings the service read at start.</param>
    public static void Map(
        WebApplication app,
        ApplicationServices services,
        RuntimeState runtime,
        SyncWorker syncWorker,
        ChallengeCoordinator challenges,
        IReadOnlyList<IProtocolListener> listeners,
        string dataDirectory,
        string settingsFingerprint)
    {
        ConcurrentDictionary<Guid, byte> runningPasses = new();

        app.MapGet("/control/status", async (CancellationToken ct) =>
        {
            IReadOnlyList<Account> accounts = await services.Store.ListAccountsAsync(ct).ConfigureAwait(false);
            List<SyncAccountState> states = [];
            foreach (Account account in accounts)
            {
                states.Add(new SyncAccountState(
                    account.Id,
                    account.Enabled,
                    account.Paused,
                    services.States.StateOf(account.Id),
                    services.States.LastSyncOf(account.Id),
                    services.States.LastErrorOf(account.Id),
                    services.States.PendingFoldersOf(account.Id),
                    services.States.CurrentSyncFolderOf(account.Id)));
            }

            IReadOnlyList<ListenerStatus> listenerStatuses = listeners
                .Select(static l => new ListenerStatus(l.Protocol, l.Endpoint, l.IsRunning))
                .ToList();

            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Results.Json(new SyncServiceStatus(
                Environment.ProcessId,
                runtime.StartedUtc,
                (long)(now - runtime.StartedUtc).TotalSeconds,
                ApplicationServices.ProductVersion,
                states,
                listenerStatuses,
                dataDirectory,
                settingsFingerprint));
        });

        app.MapPost("/control/stop", (IHostApplicationLifetime lifetime) =>
        {
            MailBridgeLog.Info("Control", "A stop was requested through the control endpoint.");
            _ = Task.Run(async () =>
            {
                await Task.Delay(300).ConfigureAwait(false);
                lifetime.StopApplication();
            });
            return Results.Json(new OperationResult(true, "The sync service is stopping."));
        });

        app.MapPost("/control/sync/{accountId:guid}", async (Guid accountId, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            Account? account = await services.Store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            if (account is null)
            {
                return Results.Json(new OperationResult(false, "the account was not found."), statusCode: 404);
            }

            IProviderTransport? transport = runtime.GetTransport(account);
            if (transport is null)
            {
                return Results.Json(new OperationResult(false, "no transport is registered for this account."), statusCode: 400);
            }

            if (syncWorker.IsAccountPassRunning(accountId) || !runningPasses.TryAdd(accountId, 0))
            {
                return Results.Json(new OperationResult(true, "A synchronisation pass is already running for this account."));
            }

            CancellationToken passCancellation = lifetime.ApplicationStopping;
            _ = Task.Run(async () =>
            {
                try
                {
                    SyncResult result = await syncWorker.RunAccountAsync(account, transport, passCancellation).ConfigureAwait(false);
                    MailBridgeLog.Info(
                        "Control",
                        "The requested synchronisation pass finished: " + result.MessagesStored.ToString(CultureInfo.InvariantCulture) + " stored"
                        + (result.Paused ? ", paused." : result.Completed ? ", completed." : ", stopped: " + result.StopReason));
                }
                catch (OperationCanceledException)
                {
                    MailBridgeLog.Info("Control", "The requested synchronisation pass was cancelled because the service is stopping.");
                }
                catch (Exception ex)
                {
                    MailBridgeLog.Error("Control", "The requested synchronisation pass failed: " + ex.Message);
                }
                finally
                {
                    runningPasses.TryRemove(accountId, out _);
                }
            });

            return Results.Json(new OperationResult(true, "A synchronisation pass was started."));
        });

        app.MapPost("/control/code/{accountId:guid}", (Guid accountId, SetCodeRequest request) =>
        {
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return Results.Json(new OperationResult(false, "a code is required."), statusCode: 400);
            }

            bool delivered = challenges.SupplyCode(accountId, request.Code);
            return Results.Json(
                delivered
                    ? new OperationResult(true, "The code was passed to the pending sign-in.")
                    : new OperationResult(false, "No sign-in is waiting for a code for this account."),
                statusCode: delivered ? 200 : 409);
        });
    }
}
