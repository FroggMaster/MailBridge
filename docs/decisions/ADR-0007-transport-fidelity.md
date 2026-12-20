# ADR-0007: Provider transport abstraction and message fidelity contract

- **Status:** Accepted. The identity model and the upgrade semantics were
  corrected after review and are now specified together with
  [ADR-0003](ADR-0003-storage-split.md).
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer

## Context

The mail.com investigation produced three findings that the original provider
abstraction in ADR-0004 did not account for.

1. **Official protocol access exists but is a paid feature.** mail.com states
   that "the use of POP, IMAP and SMTP are mail.com Premium features only"
   (VERIFIED: support.mail.com/pop-imap/imap/imap.html). Free accounts have
   no IMAP, POP3 or SMTP at all. For the primary target account type, there
   is no official protocol transport to fall back on.
2. **The webmail surface is undocumented.** The logged-in application is a
   single page application on `navigator-lxa.mail.com`. No public source
   documents its JSON endpoints. The two open-source projects that targeted
   the older `lightmailer.mail.com` HTML surface are built on a host that no
   longer resolves (VERIFIED NXDOMAIN on 2026-12-20, both system DNS and
   Cloudflare DNS over HTTPS).
3. **Message fidelity is not uniform.** No raw RFC 822 source field was found
   in any web or mobile surface (CROSS-REFERENCE). An IMAP transport returns
   the genuine original message. A web transport can only return rendered
   content plus separately fetched attachments, which has to be reassembled
   into a MIME document with a stated loss list.

A single provider therefore has to be able to reach the same mailbox through
two mechanisms with materially different capabilities and materially different
fidelity, and the rest of the application has to work with whichever one is in
use without caring which.

ADR-0004 modelled a provider as one set of capabilities. That model cannot
express "read folders and messages, but not move them, and the messages are
reconstructed" versus "read and move, with original MIME".

## Decision

**A provider exposes one or more transports. Each transport declares its own
capabilities and its own fidelity level. The core selects a transport and
records the fidelity of every stored message.**

### Transport contract

A transport is not only a label. It is the object that performs the
operations, and it carries the capability interfaces with it. A transport
that cannot move a message does not expose a move operation at all, so the
core cannot call a provider level method that the active transport does not
support.

```csharp
public interface IProviderTransport
{
    string TransportId { get; }                    // stable slug, for example "imap", "web"
    TransportFidelity Fidelity { get; }            // declared, see below
    IReadOnlyList<ProviderCapability> Capabilities { get; }
    Task<bool> IsAvailableAsync(AccountContext context, CancellationToken ct);
}

/// Every capability interface is implemented by the transport, not by the
/// provider. A transport that supports moving messages implements
/// IMessageOrganiser; a transport that does not, does not.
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

`IProviderDescriptor` exposes the transports a provider offers rather than a
single flat capability set:

```csharp
public interface IProviderDescriptor
{
    string ProviderId { get; }
    string DisplayName { get; }
    IReadOnlyList<IProviderTransport> Transports { get; }
    ProviderConfigurationSchema ConfigurationSchema { get; }
}
```

The core obtains the active transport and asks it for a session. Every
capability is then scoped to that transport, including authentication and
session state, because a browser session and a protocol session have nothing
in common beyond the mailbox they address. The provider object itself becomes
a factory and a descriptor, and holds no transport state, which also removes
the risk of a browser session and a protocol credential being mixed inside
one object.

### Fidelity levels

```csharp
public enum TransportFidelity
{
    /// The provider returns the genuine RFC 822 source bytes.
    OriginalMime,

    /// The provider returns a document reassembled from the provider surface.
    /// Original headers, authentication results and MIME structure are lost.
    Reconstructed
}
```

Fidelity is a property of the transport, and it is recorded per stored
message, not per account. A transport switch, or a mid-archive provider
change, produces a mixed archive and the record has to reflect that.

- For `OriginalMime`, the stored bytes are exactly what the provider returned.
  MailBridge does not add anything to them.
- For `Reconstructed`, the message is a valid MIME document that preserves
  the original body bytes, the attachments, the provider message identifier
  and a documented subset of headers, and it carries explicit provenance
  headers so that any downstream tool can tell it apart from an original.

### What the provider actually serves

The live capture settles the fidelity question for the web transport.

- **The body is HTML, fetched from a separate endpoint on a separate host.**
  `POST https://mailcom.mailbody-ui.de/Mail/{mailId}/Body/html` returns
  `text/html`. There is no original RFC 822 source.
- **The headers are structured and complete.** The message resource returns a
  `mailHeader` object with `messageId`, `from`, `to`, `cc`, `bcc`, `replyTo`,
  `subject`, `date`, `priority`, `sensitivity`, `messageType` and
  `dispositionNotificationTo`.
- **Reading a body does not mark the message read.** The read state is driven
  by a separate call, `POST https://mailcollector.mail.com/mailcollectors/trigger`,
  which the application makes when a message is opened. The body endpoint
  takes a token and returns the body on its own.

That last point is the one that decides how the synchronisation engine is
built. A backfill can fetch bodies without touching the read state on the
provider, which is the difference between archiving a mailbox and marking the
whole mailbox read. The engine must use the body endpoint directly for
backfill, and must not open messages through the application when it
synchronises.

The reconstruction is therefore complete rather than lossy in the ways that
matter: the headers are exact and the body is the provider's own rendering.
What is lost is the original MIME structure, the authentication results and
the original headers that the provider does not keep.

### Where reconstruction lives

**MIME assembly helpers live in the core, because building a valid MIME
document is not provider specific. The decision of what to put in it is
provider specific, so the reconstruction policy lives in the provider.**

- `MailBridge.Core` provides a MIME builder on top of MimeKit that assembles
  a multipart document from an abstract description (body alternatives,
  attachments, headers). It is provider agnostic and has its own tests.
- `MailBridge.Providers.MailCom` decides what goes into that description from
  the mail.com surface, and which headers are safe to carry across.

The core never synthesises a `Received`, `DKIM-Signature`, `ARC-Seal` or
`Authentication-Results` header. Those describe the original transport path
and fabricating them would create a false provenance claim. The same applies
to `Return-Path` and to any header the provider did not actually supply.

### Provenance headers

A reconstructed message carries:

| Header | Purpose |
| --- | --- |
| `X-MailBridge-Fidelity` | `reconstructed`, so the origin is visible to the reader and to downstream tooling |
| `X-MailBridge-Provider` | the provider id |
| `X-MailBridge-Provider-Message-Id` | the provider's own identifier, for reconciliation |
| `X-MailBridge-Captured-At` | when the content was captured, in UTC |
| `X-MailBridge-Source` | the transport id that produced the content |

These headers are added only to reconstructed messages. An original message is
stored and served byte for byte.

### Message identity across transports

There is no provider-wide message identifier, so there is no single key that
works in both transports. IMAP exposes a UID that is scoped to a folder and
changes when the message is moved or copied. The web surface's identifier is
unknown and may change with the provider. The earlier version of this record
assumed the identifier was stable across transports, which is not supportable
and would have produced duplicate archives the first time a message moved.

The identity model is therefore local first, with provider identifiers as
lookup keys only. It is specified in
[ADR-0003](ADR-0003-storage-split.md); the parts that matter here are:

- `messages.id` is the permanent local identity of a message.
- `provider_message_keys` maps a transport scoped key, such as a folder UID
  pair for a protocol transport or whatever the web surface exposes for the
  browser transport, to the local message id.
- The transport that produced a message is recorded on the message, so a
  transport switch is visible and does not cause the archive to be
  re-downloaded.

### Transport selection

Selection is the provider's business, because only the provider knows what it
can reach. The core provides the account configuration and asks the provider
for its active transport.

The default policy, which the core does not enforce but the provider
implements:

1. If the account configuration names a transport, use it.
2. Otherwise use the provider's preferred transport that is currently
   available.
3. If the preferred transport becomes unavailable, fall back to the next
   transport, and record the change so the dashboard shows it.

For mail.com this means official IMAP and SMTP are preferred when the account
is Premium with POP3/IMAP enabled, and the web transport is used otherwise.
See ADR-0008 for the compliance posture that governs the web transport.

### Capability discovery is now per transport

A capability is answered relative to a transport. "Can this provider move a
message?" becomes "can the active transport move a message?". The core asks
the active transport for a session, and the session exposes the capability
services that the transport actually implements. An operation the transport
does not implement is not a method that throws `NotImplementedException`; it
is absent, and the core reports it as unsupported, by name and with the
transport that lacks it, so the operator can see why an action is disabled.

The registry validates at startup that each declared transport's capability
list matches the services its session actually exposes, and fails fast on a
mismatch.

### Consequence for the protocol servers

The protocol servers serve the archive, not the provider. A message stored as
reconstructed is served as reconstructed. The IMAP server does not attempt to
upgrade fidelity on demand, because that would mean an implicit provider
request on every fetch. Fidelity is visible to the client through the
provenance headers of a reconstructed message.

### Fidelity upgrade semantics

A message first stored as reconstructed and later obtainable as original is
one message, not two. But the upgrade must not corrupt a client's cache.

An IMAP UID identifies immutable message data. A client caches by UID, and a
client that has already fetched a message whose bytes then change may serve
the old body, show a wrong attachment size, or hold a cached copy that no
longer matches what `FETCH BODY[]` returns. Replacing bytes behind a stable
UID is therefore not allowed.

The rule is:

- **The stored bytes behind an existing local UID never change.** The
  reconstructed version stays as the content of that UID.
- The original, when it becomes available, is stored as a **new version** of
  the message, with a new blob reference and a recorded fidelity of
  `OriginalMime`.
- The message's fidelity record is a set of known versions, and the current
  served version is explicit.
- Which version is served is a decision with a stated default: the first
  version, which is the one the client already has cached, unless the
  operator asks for the upgrade to be applied. Applying the upgrade means
  issuing a **new local UID** for the upgraded content, or bumping the
  folder's `uidvalidity` and accepting the client resynchronisation.
- Every upgrade is logged, and the dashboard shows both versions.

This is deliberately conservative. The cost is that an archive upgraded from
reconstructed to original holds two copies of the body until the operator
chooses what to do with the old one. The benefit is that no mail client is
ever served a message that contradicts what it already cached.

## Alternatives considered

**Keep one flat capability set per provider and treat the transport as an
implementation detail.** Rejected. The two mail.com transports differ in
ways the core has to reason about: one can move and flag messages and the
other cannot, one returns original MIME and the other does not, one is
subject to a paid feature gate and the other is not. Hiding that behind one
capability list would make the core guess, and the guesses would be wrong in
exactly the cases that matter.

**Make the transport a core concept rather than a provider concept.** Rejected
for now. If a second provider needs the same split, the shared abstraction
can be promoted later. Keeping it inside the provider avoids putting
transport knowledge into the core before two providers need it.

**Reconstruct MIME in the core so every provider benefits.** Rejected.
Reconstruction policy depends entirely on what the provider surface exposes.
A shared MIME builder in the core is reused; the policy is not.

**Offer only the web transport for mail.com, on the grounds that it works for
free accounts.** Rejected. It would discard full fidelity, bidirectional flag
and move support, and the more robust transport, for every account that has
access to it. The web transport remains necessary; it does not need to be the
only one.

**Fabricate authentication headers to preserve the look of an original
message.** Refused outright. A forged `DKIM-Signature` or `Received` chain
is a false statement about the provenance of a message, and a mail client that
sees it may make trust decisions on it. Reconstructed messages declare
themselves instead.

## Consequences

- The provider abstraction has one more dimension. The core asks a provider
  for its active transport, and then asks that transport for capabilities.
- Fidelity is a first class, recorded property of every stored message. It
  surfaces in the dashboard, in exports, and in the provenance headers.
- The mail.com provider contains two substantial transports, which makes it
  the largest adapter in the system.
- A transport switch is a supported event, not an error. It does not
  duplicate messages and it does not lose fidelity silently.
- The MIME builder in the core is a real component with real tests. A message
  that MailBridge synthesises must be indistinguishable in structure from one
  that arrived whole.
- Clients that rely on DKIM, ARC or S/MIME signatures will not verify
  reconstructed messages. This is stated in the user documentation, not
  hidden.

## Verification

- A test asserts that a message stored through a reconstructing transport is
  marked reconstructed and carries the provenance headers, and that a message
  stored through an original transport is byte identical to what the
  provider returned and carries no MailBridge headers.
- A test asserts that switching a provider from one transport to another does
  not create a second copy of a message already in the archive.
- A test asserts that a reconstructed message parses as a valid MIME
  document, that its attachments are byte identical to the fetched attachment
  bytes, and that it contains no `DKIM-Signature`, `Received`,
  `Authentication-Results` or `ARC-Seal` header.
- A test asserts that an operation a transport does not support reports the
  capability and the transport by name.
- A test asserts that a message moved on the provider, where the provider
  identifier changed, results in one logical message and an updated folder
  membership, and not in a duplicate.
- A test asserts that a transport switch does not create a second copy of a
  message already in the archive.
- A test asserts that a fidelity upgrade does not change the bytes behind an
  existing local UID, and that the upgrade is served under a new UID or
  after a `uidvalidity` change, whichever the operator selected.
