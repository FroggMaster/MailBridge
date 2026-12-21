namespace MailBridge.Core.Abstractions;

/// <summary>The status of the service, as the dashboard and the command line report it.</summary>
/// <param name="Version">The version of the service.</param>
/// <param name="StartedUtc">When the service started.</param>
/// <param name="UptimeSeconds">How long the service has been running.</param>
/// <param name="Accounts">The accounts and their state.</param>
/// <param name="QueuedMessages">The number of messages waiting to be sent.</param>
/// <param name="StoredMessages">The number of stored messages.</param>
/// <param name="StorageBytes">The bytes held in the payload store.</param>
/// <param name="Listeners">The protocol listeners and whether they are up.</param>
public sealed record ServiceStatus(
    string Version,
    DateTimeOffset StartedUtc,
    long UptimeSeconds,
    IReadOnlyList<AccountStatus> Accounts,
    int QueuedMessages,
    long StoredMessages,
    long StorageBytes,
    IReadOnlyList<ListenerStatus> Listeners);

/// <summary>The state of one account.</summary>
/// <param name="Id">The account identifier.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Address">The mail address.</param>
/// <param name="ProviderId">The provider that serves the account.</param>
/// <param name="Enabled">Whether the account is synchronised.</param>
/// <param name="Paused">Whether the account is paused.</param>
/// <param name="AuthenticationState">The authentication state, as a readable word.</param>
/// <param name="MessagesStored">The number of messages stored for the account.</param>
/// <param name="Folders">The number of folders known for the account.</param>
/// <param name="LastSyncUtc">When the account last synchronised.</param>
/// <param name="LastHumanLoginUtc">When a person last signed in to the provider for the account.</param>
/// <param name="LastError">The last error, when there is one.</param>
public sealed record AccountStatus(
    Guid Id,
    string DisplayName,
    string Address,
    string ProviderId,
    bool Enabled,
    bool Paused,
    string AuthenticationState,
    int MessagesStored,
    int Folders,
    DateTimeOffset? LastSyncUtc,
    DateTimeOffset? LastHumanLoginUtc,
    string? LastError);

/// <summary>The state of a protocol listener.</summary>
/// <param name="Protocol">The protocol, for example IMAP.</param>
/// <param name="Endpoint">The address the listener is bound to.</param>
/// <param name="Running">Whether the listener is accepting connections.</param>
public sealed record ListenerStatus(string Protocol, string Endpoint, bool Running);

/// <summary>The request that adds an account.</summary>
/// <param name="Address">The mail address.</param>
/// <param name="DisplayName">The display name, which defaults to the address.</param>
/// <param name="ProviderId">The provider, which defaults to mailcom.</param>
public sealed record AddAccountRequest(string Address, string? DisplayName = null, string? ProviderId = null);

/// <summary>The request that sets the local protocol password of an account.</summary>
/// <param name="Password">The password the operator wants for IMAP and SMTP.</param>
public sealed record SetPasswordRequest(string Password);

/// <summary>The request that supplies a second factor code to a sign-in waiting for one.</summary>
/// <param name="Code">The code the operator read from their authenticator app.</param>
public sealed record SetCodeRequest(string Code);

/// <summary>The outcome of an operation that changes state.</summary>
/// <param name="Succeeded">Whether the operation succeeded.</param>
/// <param name="Message">A readable description of the outcome.</param>
public sealed record OperationResult(bool Succeeded, string Message);

/// <summary>A queued message, as the command line reports it.</summary>
/// <param name="Id">The identifier.</param>
/// <param name="AccountId">The account that will send it.</param>
/// <param name="Subject">The subject.</param>
/// <param name="To">The recipients.</param>
/// <param name="State">The state of the submission.</param>
/// <param name="Attempts">How many times it has been attempted.</param>
/// <param name="CreatedUtc">When it was accepted.</param>
/// <param name="LastError">The reason for the last failure.</param>
public sealed record QueuedMessage(
    Guid Id,
    Guid AccountId,
    string Subject,
    IReadOnlyList<string> To,
    string State,
    int Attempts,
    DateTimeOffset CreatedUtc,
    string? LastError);

/// <summary>A stored message, as the command line reports it.</summary>
/// <param name="Id">The identifier.</param>
/// <param name="Folder">The folder the message is in.</param>
/// <param name="Subject">The subject.</param>
/// <param name="From">The sender.</param>
/// <param name="DateUtc">The date of the message.</param>
/// <param name="SizeBytes">The size of the stored message.</param>
/// <param name="IsRead">Whether the message is read.</param>
/// <param name="IsFlagged">Whether the message is flagged.</param>
/// <param name="Uid">The local UID the message is served under.</param>
public sealed record StoredMessage(
    Guid Id,
    string Folder,
    string Subject,
    string From,
    DateTimeOffset DateUtc,
    long SizeBytes,
    bool IsRead,
    bool IsFlagged,
    uint Uid);
