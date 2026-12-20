# Provider abstraction

Status: **Milestone 1, working design.** The contract set described here is
the design that will be implemented in milestone 3 and 4. See
[ADR-0004](../decisions/ADR-0004-provider-boundary.md) for the decision and
its rationale.

## 1. Purpose

MailBridge must be able to talk to webmail providers that do not offer
IMAP, POP3 or SMTP. The mechanism differs per provider: one provider may
expose a JSON API behind its web front end, another may only be reachable
through DOM automation, a third may require a specific sequence of browser
actions to reach the same data.

The abstraction hides that difference behind a small set of capabilities, so
that the synchronisation engine, the storage layer, the protocol servers, the
forwarding engine and the migration engine are written once.

## 2. Contract set

All contracts live in `MailBridge.Core`, in the namespace
`MailBridge.Core.Providers`.

### 2.1 Descriptor

```csharp
public interface IProviderDescriptor
{
    string ProviderId { get; }            // stable slug, for example "mailcom"
    string DisplayName { get; }
    ProviderCapabilities Capabilities { get; }
    ProviderConfigurationSchema ConfigurationSchema { get; }
}
```

`ProviderCapabilities` is an immutable set of flags plus an optional
description per capability. The registry validates at startup that the
descriptor's declared capabilities match the interfaces the concrete provider
actually implements, and fails fast on a mismatch.

### 2.2 Authentication

```csharp
public interface IProviderAuthentication
{
    Task<AuthenticationResult> AuthenticateAsync(
        AccountContext context, AuthenticationRequest request, CancellationToken ct);

    Task<SessionState> ValidateSessionAsync(
        AccountContext context, CancellationToken ct);

    Task<SessionState> RenewSessionAsync(
        AccountContext context, CancellationToken ct);
}

public sealed record SessionState(
    bool IsAuthenticated,
    bool RequiresInteractiveChallenge,   // MFA, CAPTCHA, device trust
    DateTimeOffset? ExpiresAtUtc,
    string? FailureReason);
```

`RequiresInteractiveChallenge` is a first class result. The core never tries
to defeat a challenge. It surfaces the account as "needs authentication" in
the dashboard, and the operator completes the challenge in a headed browser.

### 2.3 Folders

```csharp
public interface IFolderProvider
{
    Task<IReadOnlyList<Folder>> ListFoldersAsync(
        AccountContext context, CancellationToken ct);

    Task<Folder> CreateFolderAsync(
        AccountContext context, string parentPath, string name, CancellationToken ct);
}
```

Folders carry a stable provider identifier, a display path, a parent
identifier and a flag set. Whether a folder is provider backed or local only
is recorded in storage, not inferred from the provider.

### 2.4 Message listing

```csharp
public interface IMessageLister
{
    Task<MessagePage> ListMessagesAsync(
        AccountContext context,
        string folderId,
        MessageListQuery query,
        CancellationToken ct);
}

public sealed record MessageListQuery(
    int Limit,
    string? ContinuationToken,        // opaque to the core
    DateTimeOffset? Since,
    bool IncludeAttachmentsMetadata);

public sealed record MessagePage(
    IReadOnlyList<MessageSummary> Messages,
    string? ContinuationToken,
    bool HasMore);
```

`MessageSummary` carries the provider message id, size, dates, read state,
flag state and attachment metadata. It never carries the message body.

The continuation token is opaque to the core. A provider may use an offset, a
timestamp watermark, a cursor into its own index, or a page number. The core
stores it verbatim and hands it back. This is what allows an incremental
fetch to be provider agnostic without the core understanding the provider's
ordering semantics.

### 2.5 Message reading

```csharp
public interface IMessageReader
{
    Task<RawMessage> GetRawMessageAsync(
        AccountContext context, string folderId, string providerMessageId, CancellationToken ct);

    Task<AttachmentPayload> GetAttachmentAsync(
        AccountContext context, string providerMessageId, string attachmentId, CancellationToken ct);
}
```

`RawMessage` is a stream plus the byte length and the provider's content type
when known. The core streams it to the payload store and computes the hash as
it writes. No provider is required to expose a payload that fits in memory.

This is the interface where the fidelity question lives. A provider that can
return the original RFC 822 bytes returns them. A provider that can only
return rendered content returns a reconstructed document and says so, so the
loss is recorded rather than hidden. See
[ADR-0008 (provider message fidelity)](../decisions/) for the treatment once
the mail.com investigation result is known.

### 2.6 State changes

```csharp
public interface IMessageStateWriter
{
    Task SetReadStateAsync(
        AccountContext context, MessageReference[] messages, bool isRead, CancellationToken ct);

    Task SetFlagStateAsync(
        AccountContext context, MessageReference[] messages, bool isFlagged, CancellationToken ct);
}
```

Bulk operations, because a single message round trip per state change is
unusably slow against a web provider. The provider decides whether to batch.

### 2.7 Organisation

```csharp
public interface IMessageOrganiser
{
    Task MoveAsync(
        AccountContext context, MessageReference[] messages, string targetFolderId, CancellationToken ct);

    Task DeleteAsync(
        AccountContext context, MessageReference[] messages, CancellationToken ct);
}
```

`DeleteAsync` is never called by the synchronisation engine. It exists because
the dashboard offers an explicitly authorised remote delete, and the
authorisation is recorded in the audit log.

### 2.8 Drafts and sent messages

```csharp
public interface IDraftProvider
{
    Task<IReadOnlyList<MessageSummary>> ListDraftsAsync(AccountContext context, CancellationToken ct);
    Task SaveDraftAsync(AccountContext context, RawMessage message, CancellationToken ct);
    Task DeleteDraftAsync(AccountContext context, string providerMessageId, CancellationToken ct);
}

public interface ISentMessageProvider
{
    Task<IReadOnlyList<MessageSummary>> ListSentMessagesAsync(
        AccountContext context, DateTimeOffset? since, int limit, CancellationToken ct);
}
```

Sent message retrieval exists for reconciliation: after the core submits a
message through the provider, the provider's sent folder is the only reliable
evidence of what actually happened. The reconciliation step compares the
outgoing queue against the provider sent folder to resolve the
"submission uncertain" state.

### 2.9 Submission

```csharp
public interface IMessageSubmitter
{
    Task<SubmissionResult> SubmitAsync(
        AccountContext context, OutgoingMessage message, CancellationToken ct);
}

public enum SubmissionOutcome
{
    Accepted,              // provider confirmed
    Rejected,              // provider refused, permanently
    AuthenticationRequired,
    Uncertain,             // outcome unknown, must be reconciled
    TemporarilyFailed
}
```

`Uncertain` is a first class outcome. When the browser dies or the network
drops during submission, the provider may or may not have accepted the
message. Reporting `Accepted` would risk a duplicate, reporting `Rejected`
would risk a silent loss. The core marks the queue item uncertain and
reconciles.

### 2.10 Health

```csharp
public interface IProviderHealthProbe
{
    Task<ProviderHealth> ProbeAsync(AccountContext context, CancellationToken ct);
}
```

Returns reachability, rate limit state, session validity and the provider's
last observed error, if the provider exposes one.

## 3. Account context

```csharp
public sealed record AccountContext(
    Guid AccountId,
    string ProviderId,
    string DisplayName,
    IReadOnlyDictionary<string, string> Configuration,
    string ProfileDirectory,      // isolated browser profile
    ILogger Logger);
```

The context is the provider's entire view of the world. It has no reference
to the database, to the protocol servers, or to another account. The provider
returns domain objects; persistence happens in the core.

## 4. Error model

| Exception | Meaning | Core reaction |
| --- | --- | --- |
| `ProviderCapabilityException` | the provider does not support the operation | surface as unsupported, no retry |
| `ProviderAuthenticationException` | session is missing or expired | mark account as needing authentication, no retry until renewed |
| `ProviderTemporaryException` | transient failure, rate limit, network | retry with backoff |
| `ProviderPermanentException` | the operation will never succeed | mark the item failed, do not retry |
| `ProviderProtocolException` | the provider answered something unparseable | log, treat as temporary, count as an error |
| `ProviderChallengeException` | MFA or CAPTCHA is required | mark account as needing interactive authentication |

Every provider exception carries the provider id and the operation name, so
that errors are attributable without stack inspection.

## 5. Adding a provider

A new provider is added without touching the core, the storage layer, the
synchronisation engine or the protocol servers.

1. Create `MailBridge.Providers.<Name>` referencing `MailBridge.Core`.
2. Implement the capability interfaces the provider actually supports.
3. Implement `IProviderDescriptor` declaring exactly those capabilities.
4. Register the provider in the registry in `MailBridge.Service`.
5. Add a configuration section with the provider's own settings.
6. Write a provider test that drives the provider against sanitised fixtures
   or a recorded, redacted session.

The provider development guide in `docs/` describes the same steps with the
detail: how to write a fixture based test, how to record a sanitised session
for replay, how to handle pagination and rate limits, and how to declare
capabilities honestly.

## 6. Rules a provider must follow

- **No shared state.** A provider instance belongs to one account. No static
  mutable state, no shared caches across accounts.
- **No direct persistence.** The provider never touches the database.
- **No invented behaviour.** If a capability cannot be implemented reliably,
  it is not declared. An honest "not supported" beats a flaky implementation.
- **No challenge circumvention.** A provider never attempts to defeat a
  CAPTCHA or MFA. It reports the requirement and waits.
- **Bounded work.** Every call takes a cancellation token and honours it.
- **Bounded concurrency.** The provider respects the browser manager's
  concurrency limits and the account's rate limits.
- **Idempotency.** Read operations are safe to retry. Submission is not, which
  is why it has an explicit uncertain outcome.

## 7. Current status

| Provider | Capabilities confirmed | Evidence |
| --- | --- | --- |
| Mail.com | Under investigation | [research/mailcom.md](../research/mailcom.md) |
