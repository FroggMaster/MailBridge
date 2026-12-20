# Provider development

How to add a webmail provider to MailBridge without touching the core
application, the storage layer, the synchronisation engine or the protocol
servers.

The contracts are specified in
[architecture/provider-abstraction.md](architecture/provider-abstraction.md).
The decisions behind them are in
[ADR-0004](decisions/ADR-0004-provider-boundary.md),
[ADR-0007](decisions/ADR-0007-transport-fidelity.md) and
[ADR-0008](decisions/ADR-0008-compliance-posture.md).

## 1. What a provider is

A provider is one project, `MailBridge.Providers.<Name>`, that:

- implements a set of capability interfaces,
- exposes one or more transports, each declaring its own capabilities and
  fidelity,
- never touches the database,
- never shares state between accounts.

That is the whole contract. Everything else in this document is how to do it
well.

## 2. The shape of a provider

```text
MailBridge.Providers.<Name>/
  <Name>Provider.cs            implements IProviderDescriptor
  <Name>ProviderFactory.cs     creates one instance per account
  Transports/
    <Name>WebTransport.cs      a browser based transport
    <Name>ImapTransport.cs     an official protocol transport
  Parsing/
    <Name>MessageParser.cs     provider payloads to domain objects
  Reconstruction/              only if the transport cannot serve original MIME
    <Name>MimeBuilder.cs       uses the shared builder in MailBridge.Core
```

A provider that needs a browser references `MailBridge.Browser`. A provider
that uses an official protocol references `MailKit`. A provider that needs
neither references only `MailBridge.Core`.

## 3. Implement the capabilities, not the whole interface

Each capability is a separate interface:

| Interface | You implement it if the provider can |
| --- | --- |
| `IProviderAuthentication` | authenticate, validate a session, renew a session |
| `IProviderSessionHealth` | report whether the session is still usable |
| `IFolderProvider` | list folders, create a folder |
| `IMessageLister` | list messages with pagination and a cursor |
| `IMessageReader` | return message bytes and attachment bytes |
| `IMessageStateWriter` | change read state and flagged state |
| `IMessageOrganiser` | move messages, delete messages on the provider |
| `IDraftProvider` | list, save and delete drafts |
| `ISentMessageProvider` | list sent messages, for reconciliation |
| `IMessageSubmitter` | send a message |
| `IProviderHealthProbe` | report provider side health |

**The capability interfaces are implemented by the transport, not by the
provider.** A transport that cannot move a message does not implement
`IMessageOrganiser`, and does not list that capability. The transport
exposes them through a session:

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

A capability the transport does not implement is a `null` service, not a
method that throws. The core reports it as unsupported, by name and with
the transport that lacks it, so the dashboard and the CLI can say so
explicitly instead of failing at the call site.

This also means a provider with two transports does not have to implement the
union of every capability, and the two transports never share a session, a
cookie jar or a credential.

## 4. Transports and fidelity

A transport is the route to the mailbox. Most providers will have one. Some
have two: for mail.com, an official IMAP transport that serves original MIME
and a browser transport that serves reconstructed messages.

```csharp
public sealed class MailComWebTransport : IProviderTransport
{
    public string TransportId => "web";
    public TransportFidelity Fidelity => TransportFidelity.Reconstructed;
    public IReadOnlyList<ProviderCapability> Capabilities { get; } = ...;
    public Task<bool> IsAvailableAsync(AccountContext ctx, CancellationToken ct) => ...;
}
```

Declare the fidelity honestly. `OriginalMime` means the bytes are exactly
what the provider returned. `Reconstructed` means MailBridge assembled them,
and the message therefore carries the provenance headers described in
ADR-0007.

If the provider does not serve the original source, use the shared MIME
builder in `MailBridge.Core` to assemble the message. The builder is
provider agnostic. What goes into it is provider specific, and that decision
belongs in the provider.

Never fabricate `Received`, `DKIM-Signature`, `ARC-Seal` or
`Authentication-Results`. Those describe a transport path that did not happen,
and a client that trusts them is being misled.

### Identity is local, provider identifiers are only lookup keys

There is no provider-wide message identifier, so a provider must not present
one as if there were. The permanent identity of a message is local.

- The provider exposes a key, and the core stores it in a transport scoped
  lookup table that maps it to the local message id.
- A protocol transport's key is the folder UID pair, scoped by the folder's
  UID validity.
- A web transport's key is whatever the surface exposes, and the shape is
  recorded once the live capture establishes it.
- When a message moves and the provider issues a new key, the provider
  reports the move in a way the core can link to the existing message. Where
  the provider offers `COPYUID` or `UIDPLUS`, use it. Where it does not, the
  core reconciles, and the reconciliation must never rely on the
  `Message-ID` header alone.

### A fidelity upgrade is a new version, not a replacement

If the provider later serves the original MIME for a message that was
reconstructed, the bytes behind the existing local UID do not change.
IMAP UIDs identify immutable data, and a client caches by UID. The original
is stored as a new version, and applying it means a new local UID or a
UID validity change, whichever the operator selects.

## 5. Working out what the provider actually does

Do not assume endpoints. The webmail surfaces of consumer providers are
undocumented, they change without notice, and the open-source projects that
targeted them are frequently built on a host that has since been retired.

Use the probe harness. It is described in
[research/probe-harness.md](research/probe-harness.md).

```powershell
# against your own authorized test account
dotnet run --project src/MailBridge.ProviderProbe -- capture `
    --url https://provider.example/login `
    --profile-dir C:\temp\provider-profile `
    --headed `
    --user someone@example.com `
    --out C:\temp\provider-capture
```

It records the requests and responses, redacts the secrets, and writes an
endpoint inventory. Then work through the checklist in
[research/mailcom.md](research/mailcom.md), which is written to be adapted to
any provider:

1. Login form, fields, hidden parameters, success and failure URLs.
2. The redirect chain after login, and what an authenticated session looks
   like.
3. Cookies: names, domains, expiry, flags. Values stay out of the report.
4. The authenticated application's own data requests: list, detail, flags,
   move, search, folder management, drafts, send.
5. Whether the provider serves the original RFC 822 source anywhere.
6. Attachment download patterns and inline image handling.
7. Session lifetime: idle timeout, and what happens after a restart.
8. Whether a second factor or a challenge appears, and how it is completed
   by a human.

### Sanitisation rules for captured material

Captured sessions contain live session material and personal mail. Treat a
capture directory as a credential.

- Keep captures outside the repository, in a directory that is not committed.
- Never commit a raw HAR.
- Redact cookie values, authorisation headers, tokens, and any query or body
  field that carries a session identifier.
- Redact addresses that are not the test account's own synthetic aliases.
- Record only the sanitised summary in the documentation, plus the SHA-256
  of the raw capture so that the two can be tied together later.

The probe harness applies these rules itself. The rules exist in the harness
so that a human following the checklist manually does not have to remember
them.

## 6. Pagination and cursors

The core treats the continuation token as opaque. A provider may use an
offset, a timestamp watermark, a cursor into its own index, a page number,
or a link to the next page.

What the provider must guarantee:

- The token is stable for the query that produced it.
- The token can be replayed to resume the same traversal.
- The traversal does not skip or duplicate a message when it is resumed.
- A message that arrives during a traversal does not shift the window in a
  way that loses an older message.
- **An invalid or expired token is reported as such**, not silently treated
  as the end of the folder. The core then restarts the folder from the
  beginning and relies on the storage layer's duplicate detection.

The last point in the previous list is the one that goes wrong in practice.
If the provider orders by arrival time and the clock is the server's, a
message that arrives late can be missed by a timestamp cursor. Where that is
a risk, the provider compensates by overlapping the window and relying on
the storage layer's duplicate detection. A page that comes back empty, or
with a shape the provider does not recognise, must be an error rather than
an empty page, because an empty page that advances the cursor loses mail
silently.

## 7. Read state and flags

The core asks for state changes in bulk, because one round trip per message
against a web provider is unusably slow.

- Implement batching where the provider supports it, and a documented
  fallback where it does not.
- Distinguish a provider that cannot set a flag from one that can set it but
  reports it late. The first is an unsupported capability. The second is a
  consistency problem and belongs in the reconciliation logic.
- Some providers mark a message read as a side effect of fetching its body.
  That is a provider behaviour the core has to know about, because it means
  the read state is changed by a read operation and not only by an explicit
  request.

## 8. Submission

```csharp
public enum SubmissionOutcome
{
    Accepted,
    Rejected,
    AuthenticationRequired,
    Uncertain,
    TemporarilyFailed
}
```

`Uncertain` is the outcome that matters. If the browser dies or the network
drops while the provider is deciding, the provider may or may not have
accepted the message. Reporting `Accepted` risks a duplicate. Reporting
`Rejected` risks a silent loss. Report `Uncertain` and let the
reconciliation step resolve it against the provider's sent folder.

### The reconciliation key

Reconciliation needs something that survives the round trip. There are three
cases, and the provider should say which one it is:

1. **The transport preserves an explicit identifier.** The transport accepts
   an `X-MailBridge-Submission-Id` header or an explicit `Message-ID`, and
   echoes it into the sent folder. Reconciliation is an exact match.
2. **The transport preserves a composite.** The recipient set, the subject,
   the body hash and the attachment hashes come back. Reconciliation is a
   bounded match on those, within a time window.
3. **The transport preserves nothing identifiable.** Then the guarantee is
   at most once: an uncertain submission is never retried automatically and
   is left for the operator to resolve, because sending it twice is worse
   than asking.

Say which case applies. The core does not guess.

### Feature support is checked before acceptance

A transport that cannot represent a feature must reject the message before
the SMTP client is told it was accepted, with a clear permanent failure
reason. A submission that is accepted and then silently loses a Bcc, an
inline image, a calendar part or a custom header is worse than a refusal,
because the sender believes it was sent.

The provider declares what it cannot represent, and the submission path
validates against that declaration.

## 9. Rules

- **One account, one instance.** No static mutable state. No shared caches.
- **No direct persistence.** Return domain objects; the core stores them.
- **No invented behaviour.** If a capability cannot be implemented
  reliably, do not declare it.
- **No challenge circumvention.** Report the challenge; the operator
  completes it in a headed browser.
- **Bounded work.** Every call takes a cancellation token and honours it.
- **Bounded concurrency.** Respect the browser manager's limits and the
  account's rate budget.
- **Idempotent reads.** Reads are safe to retry. Submission is not.
- **Honest fidelity.** Declare what you actually have.

## 10. Testing a provider

A provider test does not touch the network. It runs against one of:

- **Sanitised fixtures.** Recorded response payloads with the identifiers and
  addresses replaced. The normal case.
- **A recorded session.** A redacted capture that the adapter replays
  through an interface, which exercises the parsing and the state machine
  without a browser.
- **The fake webmail.** The harness in `MailBridge.ProviderProbe` serves a
  deterministic fake webmail with folders, messages, attachments, pagination
  and failure injection. It is shared by the integration tests.

Every provider test suite should cover:

- Authentication success, and the expired session case.
- Folder enumeration, including an empty mailbox.
- Message listing across a page boundary, and the resumed traversal.
- Message retrieval, asserting the attachment bytes match.
- The unsupported capability path, asserting the capability is reported by
  name rather than throwing.
- The provider error paths, asserting the right outcome is mapped to the
  right exception.

## 11. Registering the provider

1. Add the configuration section with the provider's own settings.
2. Register the provider in the registry in `MailBridge.Service`.
3. The registry validates at startup that the declared transports match the
   implemented interfaces, and fails fast on a mismatch.
4. Add the provider to the architecture documentation's capability table.
