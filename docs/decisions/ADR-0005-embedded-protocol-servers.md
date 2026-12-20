# ADR-0005: Implementation strategy for the embedded IMAP, POP3 and SMTP servers

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Amended:** the `CAPABILITY` contract was corrected after review, and the
  interoperability gate is now Thunderbird first

## Context

MailBridge must embed three mail protocol servers in one process and expose
them to ordinary clients: IMAP for Thunderbird, Outlook and mobile clients,
POP3 for clients that want it, and an SMTP submission server for sending.

The specification says: "Prioritize established, maintained libraries over
implementing entire mail protocols from scratch. If a suitable library does
not exist, document the limitations and proposed implementation strategy."
The dependency evaluation in
[research/dependency-evaluation.md](../research/dependency-evaluation.md)
was carried out to answer exactly that question.

### The evaluation result

**No mature, widely adopted, permissively licensed embedded IMAP server
exists for modern .NET.**

- `LumiSoft.Net.dll` 10.8.0 is the only candidate that clears the licence,
  target framework and activity bars. MIT, `net10.0`, published 2026-12-17,
  owned by the original LumiSoft author, 110 commits in twelve months.
  Against that: one maintainer, three GitHub stars, zero forks, no test
  project in the repository, and its IMAP server was rewritten from scratch
  for async and await in version 10.4.0 on 2026-10-28, roughly two months
  before the evaluation. It announces `IMAP4rev2`, has no `SORT`, `THREAD` or
  `ID` handler, and no interop results against any real client are published.
- `SmtpServer` 11.1.0 is MIT with 830 stars and 2.7M downloads, but has had
  zero commits in twelve months. `Nager.SmtpServerCore` 12.2.0 is a
  maintained fork of it.
- For POP3 there is nothing usable. `Lakerfield.Pop3Server` is labelled by
  its author as a proof of concept and is not recommended for
  internet-facing use, and has no resolvable stable package.
  `Hermex` 2.3.0 is Apache-2.0 and does contain an IMAP server, but it is a
  development mail capture tool with no `IDLE`, no IMAP TLS and no UIDPLUS,
  built to hold captured test mail. `Frimerki` has no licence at all.
- MailKit is a client library only. This was verified by reading the package
  contents: `MailKit/Net` contains only `Imap`, `Pop3`, `Smtp` and `Proxy`
  client implementations.

Several named candidates in the original specification do not exist:
`GreenSocks.IMAP`, `jstedfast/ImapServer`, `Venego/MailServer` and
`SharpCredentialManager` are all absent from NuGet and GitHub.

### What the specification requires of these servers

These requirements decide the question, because they are the ones a
general-purpose library does not give you for free:

1. **Stable message UIDs across application restarts and synchronisation
   cycles.**
2. **Persisted UIDVALIDITY** that does not change unless a folder is
   recreated.
3. **"Only advertise protocol capabilities that are correctly implemented."**
4. **Concurrent client connections**, with connection limits.
5. **Messages served from the local content addressed store**, streamed from
   disk, never loaded whole.
6. **A successful SMTP response only after the message is durably accepted
   into the local queue**, and no relay behaviour.
7. Compatibility with Thunderbird, Outlook desktop, iOS Mail and Outlook
   mobile.

Requirement 1 and 2 are the decisive ones. They mean the protocol server
must own the message identity mapping, and that mapping is the same one the
synchronisation engine, the storage layer and the migration engine use.
Requirement 3 means the server must control its own `CAPABILITY` string.
Requirement 6 means the SMTP server's transaction boundary is inside our
queue writer.

Each of those requirements is an integration point with the storage layer. A
library that owns its own mailbox storage model has to be wrapped in an
adapter that re-implements the identity mapping anyway, at which point the
expensive half of the work has already been done.

## Decision

**Implement the IMAP, POP3 and SMTP servers in house, in one project, over a
shared socket, TLS, authentication and session plumbing layer. Retain a thin
internal server abstraction so that a library can be substituted later.**

### In scope

| Protocol | Standard | Required command set |
| --- | --- | --- |
| IMAP | RFC 3501 (4rev1) baseline, RFC 9051 compatibility | `CAPABILITY`, `NOOP`, `LOGOUT`, `LOGIN`, `AUTHENTICATE` (PLAIN, LOGIN), `STARTTLS`, `LIST`, `LSUB`, `STATUS`, `SELECT`, `EXAMINE`, `CREATE`, `DELETE`, `RENAME`, `SUBSCRIBE`, `UNSUBSCRIBE`, `APPEND`, `FETCH`, `STORE`, `SEARCH`, `COPY`, `MOVE`, `EXPUNGE`, `CLOSE`, `CHECK`, `IDLE`, `NAMESPACE`, `ID`, `UID` variants of the state changing commands |
| POP3 | RFC 1939, RFC 2595 (`STLS`), RFC 2449 (`CAPA`) | `USER`, `PASS`, `STAT`, `LIST`, `UIDL`, `RETR`, `TOP`, `DELE`, `RSET`, `NOOP`, `QUIT`, `STLS` (plaintext listeners only; `APOP` is not implemented, see POP3 scope) |
| SMTP | RFC 5321, RFC 6409 (submission), RFC 4954 (AUTH), RFC 1870 (`SIZE`), RFC 6531 (`SMTPUTF8`) | `EHLO`, `HELO`, `STARTTLS`, `AUTH` (PLAIN, LOGIN), `MAIL FROM`, `RCPT TO`, `DATA`, `RSET`, `NOOP`, `VRFY` (rejected), `QUIT` |

### The `CAPABILITY` contract

The server advertises only what it implements, and the advertised set is
defined by code, not by configuration:

- Advertised: `IMAP4rev1`, `ID` (RFC 2971), `UIDPLUS` (RFC 4315), `LITERAL+`
  (RFC 2088), `IDLE` (RFC 2177), `NAMESPACE` (RFC 2342), `SPECIAL-USE`
  (RFC 6154), `SASL-IR` (RFC 4959), `MOVE` (RFC 6851), `UNSELECT` (RFC 3691),
  `AUTH=PLAIN`, `AUTH=LOGIN`.
- `STARTTLS` is advertised only when a plaintext listener is configured. The
  default listeners are implicit TLS, so `STARTTLS` is not advertised by
  default. A connection that is already encrypted does not advertise it
  either.
- `ENABLE` is not advertised. Nothing in the advertised set is an extension
  that `ENABLE` could enable.
- `UTF8=ACCEPT` is not advertised, so mailbox names are encoded in modified
  UTF-7 as defined by RFC 3501. The folder mapping rejects or normalises names
  that cannot be represented in modified UTF-7.
- Not advertised, and therefore not implemented: `SORT`, `THREAD`,
  `CONDSTORE`, `QRESYNC`, `QUOTA`, `ACL`, `OBJECTID`.

Capabilities are a function of the listener and the connection state, not one
global string. A plaintext listener that offers `STARTTLS` advertises it until
the upgrade; a connection that is already encrypted does not.

A capability is advertised only when its implementation and its test exist.
The `CAPABILITY` string is produced from the same registry that drives the
conformance tests, so the two cannot drift.

### POP3 scope

POP3 is deferred until the IMAP interoperability gate in this record has
passed. It is not removed from the product: the in-house POP3 server is built
to the same storage and locking rules as IMAP when it is built.

- POP3 exposes the account inbox only in the first release.
- `UIDL` is derived from the local UID. It is stable for the lifetime of the
  message and fits within the 70 character limit of RFC 1939.
- `DELE` creates a local tombstone and never deletes anything on the provider.
- Concurrent POP3 sessions take an exclusive maildrop lock during a
  transaction and see a snapshot, so one session's deletions cannot silently
  remove messages from another session's view.
- `APOP` is not implemented, because the local credential is stored as a
  salted hash and cannot produce the password-equivalent digest that `APOP`
  requires.
- `STLS` is offered only on a plaintext listener, by the same rule as IMAP
  `STARTTLS`. The default POP3 listener is implicit TLS.

### Storage integration

The protocol servers read from the archive, not from the provider.

- A `folder_uid_state` table holds, per account and folder, the folder's
  `uidvalidity` and `uidnext`.
- The folder membership row, `message_folder_state` in
  [ADR-0003](ADR-0003-storage-split.md), carries a `local_uid` column, with a
  unique constraint on `(folder_id, local_uid)`.
- Local UIDs are assigned through one storage transaction that increments
  `uidnext` monotonically. A UID is never reused and never reassigned.
- `uidvalidity` changes only when the folder is recreated, and that rule is
  persisted with the folder state rather than left to the caller.
- IMAP sequence numbers are computed per session from local UID order. They
  are not stored.
- POP3 `UIDL` is derived from the local UID.
- Message bodies are streamed from the content addressed payload store.
  A `FETCH BODY[]` of a large message does not hold the message in memory
  beyond the write buffer.
- The SMTP server writes the accepted message into the outgoing queue inside
  the same transaction that decides the response, and returns `250` only
  after that transaction commits.

### The mailbox change bus

IDLE sessions, the synchronisation engine, IMAP `STORE`, `APPEND` and
`EXPUNGE`, POP3 sessions and the forwarding engine all mutate or observe the
same folder, so a per-folder change bus is required. It lives in
`MailBridge.Protocols` (see
[ADR-0012](ADR-0012-layering-and-project-graph.md)) and is the single
notification path for a folder:

- It delivers unsolicited `EXISTS`, `FETCH` and `EXPUNGE` responses to idle
  clients.
- It renumbers sequence numbers consistently for every session on that
  folder, so all sessions on the folder observe the same order after a change.

Without the bus, an idle client never sees new mail, and a concurrent
`EXPUNGE` renumbers sequence numbers under another session.

### Hardening

The protocol servers share a process with the dashboard and the synchronisation
engine, so a parser defect is not contained to one listener. These rules are
part of the decision, not an implementation detail:

- Strict limits on command line length, literal length, and the number of
  literals in one command.
- An idle timeout and a maximum transaction lifetime per connection.
- A per-connection memory bound.
- Fuzzing of the command parser with malformed and hostile input.
- The protocol servers bind to loopback only unless the operator explicitly
  configures otherwise, because a parser defect in this single process takes
  down the dashboard and the synchronisation engine as well as the protocol
  listener.

### The server abstraction

The protocol servers sit behind a small internal interface so that the
implementation can be replaced:

```csharp
internal interface IMailServerHost
{
    string ProtocolId { get; }        // "imap", "pop3", "smtp"
    Task StartAsync(ServerOptions options, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
}
```

This is not speculative abstraction for its own sake. It exists because the
evaluation found one plausible library and because the decision may be
revisited if the in-house server misses a client requirement.

### The fallback, retained

`LumiSoft.Net.dll` 10.8.0 is MIT, so it can be dropped in, or forked and
maintained, without a licensing obstacle. If the in-house IMAP server fails
to reach interop with a required client within the interop time-box, the
fallback sequence is:

1. Extend the in-house implementation with the missing command or extension.
2. Wrap `LumiSoft.Net.dll` behind `IMailServerHost`, adapting its storage
   model onto the archive.
3. Evaluate a commercial component (`CleverComponents.InetSuite`,
   `nsoftware IPWorks`), whose feature coverage and pricing were not
   verified in the evaluation.

The `Rnwood.LumiSoft.Net` fork and the 4.x and 7.x packages are excluded:
they carry a non-standard licence that conflicts with the MIT terms of the
current package.

### Interop gate

The first release is validated against Thunderbird, which the maintainer
uses. Outlook desktop, iOS Mail and Outlook mobile are validated later, in a
later milestone: they are not required in the first release, but they remain
on the roadmap.

If the in-house IMAP server cannot reach Thunderbird interop within a bounded
time-box, the fallback sequence in this record applies: extend the in-house
implementation with the missing command, then wrap `LumiSoft.Net.dll` behind
`IMailServerHost`, then evaluate a commercial component. The time-box is a
scheduling decision the maintainer sets, not a fixed number of weeks.

### Fidelity upgrades

A fidelity upgrade never replaces message bytes behind an existing local UID.
IMAP UIDs identify immutable message data, and a client caches by UID. An
upgrade is therefore delivered as a new local UID, not as changed bytes under
an existing UID. See [ADR-0007](ADR-0007-transport-fidelity.md) for the
upgrade semantics.

## Alternatives considered

**Use `LumiSoft.Net.dll` 10.8.0 for IMAP and POP3.** Rejected for the first
release, retained as the fallback. It is the best available option and it is
MIT, which is why it stays on the shortlist. It was rejected because its
IMAP server is eight weeks old, it has one maintainer and no tests, and its
storage model would have to be adapted to the archive anyway, at which point
the identity mapping work is done twice. The specific requirement it
conflicts with most directly is capability advertisement: a library server
advertises what it implements, and MailBridge must advertise what MailBridge
implements.

**Use `SmtpServer` 11.1.0 for the SMTP submission server.** Rejected. It is
the most mature option and its ESMTP coverage is good, but it has had no
commits in twelve months, and the submission server's hardest requirement is
the transaction boundary: a `250` may only follow a durable queue write.
That boundary belongs inside the application's own store. Implementing SMTP
submission is also the smallest of the three protocols, at one to three weeks
by the evaluation's estimate, and reusing the shared in-house TLS and
authentication plumbing removes a second set of dependencies.

**Implement IMAP in house and use libraries for POP3 and SMTP.** Rejected as
incoherent. It produces three different session, TLS and credential models in
one process, which contradicts the single shared plumbing layer already
decided in ADR-0002.

**Vendor and extend `Hermex` (Apache-2.0) for IMAP.** Rejected. It is a
development capture tool: no `IDLE`, no IMAP TLS, no UIDPLUS, and a storage
model built for captured test mail. It is a useful reference for command
shapes and nothing more.

**Use a sidecar mail server such as Dovecot or Postfix.** Rejected for the
protocol servers, for the reasons in ADR-0002: it makes Windows and Linux
two different products, requires a second deployment artefact, and cannot
share the per account identity mapping.

**Buy a commercial component.** Deferred, not rejected. It is the fastest
route to broad protocol coverage if the schedule becomes the binding
constraint. Pricing and feature coverage were not verified in the evaluation.
It is the third fallback, after extending the in-house implementation and
after wrapping LumiSoft.

## Consequences

- Milestone 5 is the schedule risk of the project. The evaluation estimates
  six to twelve weeks to credible IMAP interop and a further three to six
  months of client quirk and security fixes. That estimate is the reason
  milestone 5 is sized XL and why the roadmap does not allow milestone 9 to
  start before it.
- The project owns its own protocol correctness. The specification's
  requirement to advertise only implemented capabilities is satisfiable
  exactly.
- UID and UIDVALIDITY live in the metadata database next to the
  synchronisation state, so they are consistent by construction.
- There is no external dependency risk in the protocol layer. There is
  instead a schedule risk and a correctness risk, both of which are ours to
  manage and both of which are testable.
- MailBridge must write its own conformance tests, because no library would
  have provided them. That is a cost the project would have carried anyway.
- The fallback path stays open because `IMailServerHost` exists and because
  the one viable candidate is MIT.
- POP3 is deferred until the IMAP interoperability gate has passed, so the
  first release ships IMAP and SMTP only. POP3 remains in the product.
- The protocol servers share one process with the dashboard and the
  synchronisation engine, so hardening and the loopback default are
  correctness requirements rather than optional posture.

## Verification

- A conformance test suite drives each protocol over a real TCP socket and
  asserts the `CAPABILITY` string matches the implemented command registry.
- A test asserts that `STARTTLS` is absent from the capability list on an
  implicit TLS listener and after the TLS upgrade, and present on a plaintext
  listener before the upgrade.
- A test asserts that `ENABLE`, `APOP` and `UTF8=ACCEPT` are never advertised,
  and that a folder name that cannot be represented in modified UTF-7 is
  rejected or normalised.
- A test asserts that the change bus delivers `EXISTS`, `FETCH` and `EXPUNGE`
  to an idle session on the affected folder, and that sequence numbers stay
  consistent across two sessions on the same folder after a concurrent
  `EXPUNGE`.
- A test asserts that a command over the configured line, literal or literal
  count limit is rejected without terminating the process.
- Interoperability is verified with independent clients: Thunderbird, a
  Python IMAP client, and a minimal hand written client for edge cases.
  Thunderbird is the first release gate; Outlook desktop, iOS Mail and Outlook
  mobile are tested in a later milestone.
- A test asserts that UIDs and UIDVALIDITY survive a full process restart.
- A test asserts that a fidelity upgrade assigns a new local UID and never
  changes the bytes behind an existing UID.
- A test asserts that the IMAP server serves a message larger than the
  configured buffer without loading it entirely into memory.
- A test asserts that the SMTP server returns `250` only after the queue
  transaction commits, including when the commit is forced to fail.
