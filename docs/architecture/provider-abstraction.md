# Provider abstraction

Status: **Milestone 1, working design.** The contract set described here is
the design that will be implemented in milestone 3 and 4. See
[ADR-0004](../decisions/ADR-0004-provider-boundary.md) for the decision and
its rationale, and
[ADR-0007](../decisions/ADR-0007-transport-fidelity.md) for the transport
dimension and the fidelity contract that this document now includes.

## 1. Purpose

MailBridge must be able to talk to webmail providers that do not offer
IMAP, POP3 or SMTP. The mechanism differs per provider: one provider may
expose a JSON API with a bearer token and a browser assisted login, another
may be reachable only through official IMAP and SMTP, and a third may combine
both. The data path is always a provider API or a mail protocol; the browser
is used only where authentication requires it.

The abstraction hides that difference behind a small set of capabilities, so
that the synchronisation engine, the storage layer, the protocol servers, the
forwarding engine and the migration engine are written once.

## 2. The transport dimension

A provider may be able to reach the same mailbox through more than one
mechanism, and those mechanisms are not equivalent. For mail.com, the
official IMAP and SMTP servers exist only on a paid Premium tier, while the
webmail surface is available to every account but returns reconstructed
messages and a reduced command set. ADR-0007 therefore makes the transport a
first-class part of the contract:

```csharp
public interface IProviderTransport
{
    string TransportId { get; }                    // stable slug, for example "imap", "web"
    TransportFidelity Fidelity { get; }            // OriginalMime or Reconstructed
    IReadOnlyList<ProviderCapability> Capabilities { get; }
    Task<bool> IsAvailableAsync(AccountContext context, CancellationToken ct);
}
```

**The capability interfaces are implemented by the transport, not by the
provider.** A transport that cannot move a message does not expose a move
operation at all, so the core cannot call a provider level method that the
active transport does not support.

```csharp
public interface IProviderTransportSession
{
    IProviderAuthentication Authentication { get; }
    IFolderProvider? Folders { get; }
    IMessageLister? Messages { get; }
    IMessageReader? Reader { get; }
    IMessageStateWriter? State { get; }
    IMessageOrganiser? Organiser { get; }
    IDraftProvider? Drafts { get; }
    ISentMessageProvider? Sent { get; }
    IMessageSubmitter? Submitter { get; }
    IProviderHealthProbe? Health { get; }
}
```

The core obtains the active transport and asks it for a session. Every
capability is then scoped to that transport, including authentication and
session state, because a browser session and a protocol session have nothing
in common beyond the mailbox they address. The provider object itself is a
factory and a descriptor, and holds no transport state.

Fidelity is recorded per stored message, because a transport switch, or a
provider change partway through an archive, produces a mixed archive.

### HTTP data paths and browser assisted authentication

A transport retrieves provider data by one of two broad mechanisms: an HTTP
client talking to a provider API, or driving a browser. The distinction is
not part of the contract. The capability interfaces and the transport session
model are the same either way, and the core cannot tell which mechanism a
transport uses.

A single transport may combine the two. A browser assisted authentication
step establishes the session and produces a credential for the transport, and
the data path is then plain HTTP with that credential and no browser. The
browser is launched only when a session has to be established or renewed, and
is closed once it has produced the token. The mail.com `web` transport is the
first example: the browser performs the login, and the transport is an HTTP
JSON client against the provider's own API with a bearer token. The decision
is in [ADR-0013](../decisions/ADR-0013-browser-role.md).

For mail.com the transport set is expected to be:

| Transport | Availability | Fidelity | Mechanism | Used for |
| --- | --- | --- | --- | --- |
| `imap` | Premium accounts with POP3 and IMAP enabled | `OriginalMime` | Official IMAP and SMTP via MailKit | Preferred. Byte-exact messages, bidirectional flags and moves |
| `web` | Every account, when enabled | `Reconstructed` | HTTP JSON client with browser assisted login, bearer token | Free accounts, and accounts whose protocol access is switched off |

The provider's mobile JSON API is not in the first release. It was evaluated
as an opt-in fallback only, speaks the same API family as the web transport,
and is recorded in ADR-0013.

The provider identifiers returned by the API are folder scoped: the message
identifier is scoped by the folder, which matches the identity model in
ADR-0003 and ADR-0007, and the identifiers are the synchronisation key, not an
identity. The header set the mail.com API exposes is limited: it has no
`received`, `dkimSignature`, `authenticationResults`, `arcSeal`, `returnPath`,
`inReplyTo` or `references` field. The reconstruction's fidelity is therefore
stated exactly, as the fields the API returns and nothing more, rather than
approximately. Threading data is not available from the API, and its absence
is recorded rather than approximated.

## 3. Contract set

All contracts live in `MailBridge.Core`, in the namespace
`MailBridge.Core.Providers`. The capability interfaces below are implemented
by a **transport**, and exposed through the transport session.

### 3.1 Descriptor

```csharp
public interface IProviderDescriptor
{
    string ProviderId { get; }            // stable slug, for example "mailcom"
    string DisplayName { get; }
    IReadOnlyList<IProviderTransport> Transports { get; }
    ProviderConfigurationSchema ConfigurationSchema { get; }
}
```

`ProviderCapabilities` is an immutable set of flags plus an optional
description per capability, and it is owned by a transport rather than by the
provider. The registry validates at startup that the transports a provider
declares match the interfaces it actually implements, and fails fast on a
mismatch.

### 3.2 Authentication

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

### 3.3 Folders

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

### 3.4 Message listing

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

### 3.5 Message reading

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
[ADR-0007 (transport and fidelity contract)](../decisions/ADR-0007-transport-fidelity.md) for the fidelity contract
that governs the treatment.

### 3.6 State changes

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

### 3.7 Organisation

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

### 3.8 Drafts and sent messages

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

### 3.9 Submission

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

`Uncertain` is a first class outcome. When the connection drops during
submission, the provider may or may not have accepted the message. Reporting
`Accepted` would risk a duplicate, reporting `Rejected` would risk a silent
loss. The core marks the queue item uncertain and reconciles.

### 3.10 Health

```csharp
public interface IProviderHealthProbe
{
    Task<ProviderHealth> ProbeAsync(AccountContext context, CancellationToken ct);
}
```

Returns reachability, rate limit state, session validity and the provider's
last observed error, if the provider exposes one.

## 4. Account context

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

## 5. Error model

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

## 6. Adding a provider

A new provider is added without touching the core, the storage layer, the
synchronisation engine or the protocol servers.

1. Create `MailBridge.Providers.<Name>` referencing `MailBridge.Core`.
2. Implement the capability interfaces the provider actually supports, on
   the transport that supports them. A transport that cannot move a message
   does not implement `IMessageOrganiser`.
3. Implement one or more `IProviderTransport` objects, each declaring its
   capabilities and its fidelity, and each able to produce an
   `IProviderTransportSession` that exposes only the services it implements.
   A provider with a single way of reaching the mailbox still declares one
   transport, so that capability discovery has a uniform shape.
4. Implement `IProviderDescriptor` declaring exactly those transports.
5. Register the provider in the registry in `MailBridge.Service`.
6. Add a configuration section with the provider's own settings, including
   the transport preference and per transport options.
7. Write a provider test that drives the provider against sanitised JSON
   fixtures or a recorded, redacted session.

The provider development guide in `docs/` describes the same steps with the
detail: how to write a fixture based test, how to record a sanitised session
for replay, how to handle pagination and rate limits, how to declare
capabilities honestly, and how to reconstruct MIME when the provider does not
serve the original source.

## 7. Rules a provider must follow

- **No shared state.** A provider instance belongs to one account. No static
  mutable state, no shared caches across accounts.
- **No direct persistence.** The provider never touches the database.
- **No invented behaviour.** If a capability cannot be implemented reliably,
  it is not declared. An honest "not supported" beats a flaky implementation.
- **No challenge circumvention.** A provider never attempts to defeat a
  CAPTCHA or MFA. It reports the requirement and waits for the operator.
- **Bounded work.** Every call takes a cancellation token and honours it.
- **Bounded concurrency.** The provider respects the browser manager's
  concurrency limits and the account's rate limits.
- **Idempotency.** Read operations are safe to retry. Submission is not, which
  is why it has an explicit uncertain outcome.
- **Honest fidelity.** A transport declares whether it serves the original
  message or a reconstruction, and never claims more fidelity than it has.

## 8. Current status

| Provider | Transports | Capabilities confirmed | Evidence |
| --- | --- | --- | --- |
| Mail.com | `web` (HTTP JSON client with browser assisted login, `Reconstructed`), `imap` (`OriginalMime`, Premium only), mobile JSON API not in the first release | API endpoints, folder list and message list response shapes observed; body resource, attachments and send flow pending | [research/mailcom-live-observations.md](../research/mailcom-live-observations.md), [ADR-0013](../decisions/ADR-0013-browser-role.md) |
