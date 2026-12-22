namespace MailBridge.Core.Abstractions;

/// <summary>The status the sync service reports on its internal control endpoint.</summary>
/// <param name="ProcessId">The process identifier of the sync service.</param>
/// <param name="StartedUtc">When the sync service started.</param>
/// <param name="UptimeSeconds">How long the sync service has been running.</param>
/// <param name="Version">The version of the sync service.</param>
/// <param name="Accounts">The runtime state of each account.</param>
/// <param name="Listeners">The protocol listeners and whether they are up.</param>
/// <param name="DataDirectory">The data directory the service is using, when the service reports it.</param>
/// <param name="SettingsFingerprint">A fingerprint of the settings the service read at start, so the dashboard can show when a restart is pending.</param>
public sealed record SyncServiceStatus(
    int ProcessId,
    DateTimeOffset StartedUtc,
    long UptimeSeconds,
    string Version,
    IReadOnlyList<SyncAccountState> Accounts,
    IReadOnlyList<ListenerStatus> Listeners,
    string? DataDirectory = null,
    string? SettingsFingerprint = null);

/// <summary>The runtime state of one account, as the sync service reports it.</summary>
/// <param name="Id">The account identifier.</param>
/// <param name="Enabled">Whether the account is enabled.</param>
/// <param name="Paused">Whether the account is paused.</param>
/// <param name="AuthenticationState">The authentication state, as a readable phrase.</param>
/// <param name="LastSyncUtc">When the account last completed a synchronisation pass.</param>
/// <param name="LastError">The last error, when there is one.</param>
/// <param name="PendingFolders">The folders whose mail is still being fetched.</param>
/// <param name="CurrentSyncFolder">The folder the account's current pass is processing, when there is one.</param>
public sealed record SyncAccountState(
    Guid Id,
    bool Enabled,
    bool Paused,
    string AuthenticationState,
    DateTimeOffset? LastSyncUtc,
    string? LastError,
    IReadOnlyList<string>? PendingFolders = null,
    string? CurrentSyncFolder = null);
