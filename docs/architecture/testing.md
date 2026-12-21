# Test strategy

Status: **Milestone 1, working design.**

## 1. Purpose

MailBridge holds a user's mail archive and acts as a mail server. A defect in
it can lose mail, send mail twice, or expose mail. The test suite is
therefore weighted towards failure behaviour and data integrity rather than
towards coverage of straightforward code paths.

## 2. Test projects

| Project | Scope | May use |
| --- | --- | --- |
| `MailBridge.UnitTests` | pure logic, no I/O | nothing external |
| `MailBridge.IntegrationTests` | components against real local infrastructure: SQLite files, real sockets, real TLS, real Chromium | local only, no network |
| `MailBridge.ProviderTests` | provider adapters against sanitised fixtures and recorded, redacted sessions | local only, no network |

### Rules

- No test reaches the internet. A test that needs provider behaviour uses a
  fixture or a recorded session.
- No test contains real credentials or real personal mail content. Fixtures
  are synthetic and generated.
- No test is timing dependent. Waits are event based with a bounded timeout.
- No test asserts on log text except where the log format itself is under
  test.

## 3. What is tested, by category

### Storage integrity

- Crash during a message write leaves no visible partial file.
- A truncated payload file is detected by the integrity check.
- Content hash mismatch is detected and reported with the account affected.
- The same content under two provider identifiers is stored once and
  referenced twice, and both references remain valid.
- A message without a `Message-ID` header is stored and retrievable.
- Two messages with the same `Message-ID` header do not overwrite each other.
- The same content in two accounts produces two payloads and no cross account
  visibility.
- Migration of the schema applies cleanly, is idempotent, and a changed
  checksum is refused.

### Synchronisation

- Interrupted synchronisation resumes without duplicates.
- A cursor is only committed after the data it describes is durable.
- Overlapping synchronisation passes for one account are prevented.
- A local tombstone survives subsequent passes and suppresses re-download.
- A remote move is detected without re-downloading the payload.
- Read and flag changes propagate in both directions where the provider
  supports it, and the direction is recorded.
- A provider outage produces backoff, not a hot loop.

### Identity and transport

- A message moved on the provider, where the provider identifier changes,
  results in one logical message with updated folder membership, not a
  duplicate.
- A transport switch does not duplicate a message.
- The same message in two folders is listed in both folders.
- A fidelity upgrade does not replace the bytes behind an existing local
  UID.

### Provider API fixtures

The web transport is an HTTP JSON client against the provider's own API, so
the provider adapter is tested against recorded JSON responses rather than
against rendered pages. This is a real gain: the adapter consumes typed data
and a provider change surfaces as a schema mismatch.

- Recorded provider API responses are replayed from JSON fixtures through a
  stub HTTP handler. Each fixture pairs a recorded response with the typed
  model it is expected to produce, and the test asserts that model field by
  field.
- A response with an unexpected shape, a missing required field or a changed
  media type produces a provider changed error rather than an empty folder or
  an empty message list. The test asserts the error, not an empty result.
- The transport issues its data requests as HTTP calls against the provider's
  endpoints. A test asserts that no data request is made through a browser
  context, and that no browser is launched for folder listing, message listing
  or message retrieval.
- A token expiry results in a request to the browser layer for a new session,
  not in an automatic credential replay.
- The request budget from ADR-0010 and the send caps from ADR-0011 are
  enforced on the HTTP path exactly as they would be on a browser driven one.

### Protocol behaviour

- IMAP, POP3 and SMTP are exercised over real TCP sockets with a real TLS
  handshake, not by calling internal methods.
- UID stability across a restart and across a synchronisation cycle.
- UIDVALIDITY persistence.
- Only implemented capabilities are advertised.
- A malformed command produces an error response and keeps the session alive
  where the protocol allows it.
- A client that exceeds the connection limit is refused.
- SMTP: sender not authorised for the account is rejected; unauthenticated
  submission is rejected; success is returned only after durable queue
  acceptance.
- POP3: transaction and update semantics; an interrupted session does not
  delete messages.

Thunderbird is the interoperability gate for the first release. The
following checklist is the acceptance suite for the Outlook desktop gate in
a later milestone, and covers the specific behaviours minimal IMAP servers
get wrong:

- `ID`: the `ID` command is accepted and answered with a valid untagged `ID`
  response.
- `CAPABILITY`: the advertised set changes correctly after TLS and after
  authentication, and `STARTTLS` is never advertised on an encrypted
  connection.
- `SELECT`: the response carries `UIDVALIDITY`, `UIDNEXT`, `FLAGS`,
  `PERMANENTFLAGS`, `EXISTS` and `RECENT`.
- `ENVELOPE` and `BODYSTRUCTURE`: strict grammar for multipart,
  `message/rfc822`, RFC 2047 encoded words, attachments and malformed MIME.
- `FETCH`: `BODY.PEEK[HEADER.FIELDS (...)]`, partial ranges such as
  `<0.2048>`, multiple items in one fetch, and exact literal lengths.
- `STORE`: `.SILENT` and flag lists are handled correctly.
- `EXPUNGE`: untagged `EXPUNGE` responses and sequence number renumbering
  are correct, and `CLOSE` emits no untagged `EXPUNGE`.
- `UID EXPUNGE`: supported as advertised.
- `MOVE`: returns `COPYUID` and untagged `EXPUNGE` responses in the correct
  order.
- `APPEND`: flags, internal date and `APPENDUID` are returned correctly.
- `SEARCH`: date-only comparisons, `OR`, `NOT`, `HEADER`, `TEXT` and `BODY`.
- `IDLE`: continuation, `DONE` and unsolicited updates.
- Mailbox names and listing: modified UTF-7 mailbox names, case insensitive
  `INBOX`, the hierarchy delimiter and `\Noselect`.
- `UIDPLUS`: the responses are present whenever the capability is
  advertised.

### Interoperability

Compatibility is checked with independent client implementations, not only
with our own code. The first release is validated against Thunderbird (cross
platform). The other clients are validated later: Outlook desktop is the
gate for the checklist above in a later milestone, mobile clients are checked
in a later milestone, and a Python IMAP client and a minimal hand written
client cover protocol edge cases. Where a commercial client cannot be
automated, the check is performed manually and recorded in the milestone 10
verification notes.

### Queue and submission

- The queue survives a restart with its states intact.
- A submission that fails mid flight is marked uncertain, not submitted and
  not failed.
- Reconciliation resolves an uncertain item by finding it in the provider sent
  folder.
- A retry after a crash does not submit twice.
- A crash before the provider accepts: on recovery the message is not sent
  twice and ends in a state the operator can resolve.
- A crash after the provider accepts but before the response is written: the
  message is not sent twice and ends in a state the operator can resolve.
- A crash during sent folder reconciliation: the message is not sent twice
  and ends in a state the operator can resolve.

### Forwarding

- Rule matching over the full match surface, including exclusion rules and
  priority ordering.
- Each of the three formats produces a valid MIME message with attachments
  preserved where the format allows.
- Per destination delivery state: one failing destination does not cause
  duplicates to another.
- A message is not forwarded twice across synchronisation cycles.
- Loop detection stops a forwarding loop through a configured account address.
- Forwarding does not delete the original message.

### Migration

- Dry run writes nothing to the destination.
- An interrupted migration resumes without duplicating messages in the
  destination.
- Dates, read state and flags are preserved where the destination supports
  them, and the loss is reported where it does not.
- The source is never modified.

### Security

- The management API rejects unauthenticated and incorrectly authenticated
  requests.
- Path traversal attempts against the payload store, export destinations and
  attachment identifiers are rejected.
- Message size, part count and MIME depth limits are enforced.
- The dashboard renders no message HTML at all in the first release, and
  never renders provider supplied HTML as markup.
- Logs and diagnostic exports contain no credential material.
- The SMTP server cannot be used as an open relay.
- Local protocol credentials are stored hashed and are not recoverable.

### Account survival

- An authentication failure produces exactly one login attempt, and the
  account then enters the state that needs an operator (`NeedsOperator`).
- An expired session never triggers a login.
- A refused automatic attempt keeps the reason that says what happened, so the
  operator is not told that an attempt started.
- A failure that repeats unchanged is reported once and then stays quiet until
  the repeat interval has passed; a failure that changed is reported again.
- An account with two-factor authentication never attempts a login without an
  operator present.
- A forwarding rule activated at a given time forwards a message received
  after that time and does not forward one received before it.
- The send cap queues the excess rather than dropping it.

### Recovery

- Browser crash during a session establishment.
- Network disconnection during an operation.
- Application crash during a synchronisation or a submission.
- Expired provider authentication is detected and reported.
- Interrupted message download is retried rather than duplicated.
- Insufficient disk space during a write is handled as a temporary failure,
  not a corrupt archive.

### Scale

- With at least 100,000 metadata rows and a payload store of several thousand
  messages, folder listing, a message fetch, a search and a synchronisation
  pass stay within a stated time budget and do not load message bodies into
  memory.

### Cross platform

The same test suite runs on Windows and Linux. Platform specific behaviour
(file permissions, service installation, path handling) has its own tests
guarded by an operating system check.

## 4. Fuzzing and hostile input

The IMAP, POP3 and SMTP parsers accept untrusted input in the same process as
the dashboard and the synchronisation engine, so a parser defect is a
whole-process defect.

- The IMAP, POP3 and SMTP command parsers are fuzzed with malformed,
  truncated and hostile input, in addition to the deterministic corpus that
  runs in the ordinary test suite.
- The parsers enforce strict limits on command line length, literal length
  and the number of literals per command.
- An idle timeout and a maximum transaction lifetime are enforced per
  connection.
- A per connection memory bound is enforced.
- A test runs the parser fuzz corpus in a separate process and asserts that
  the service survives it, so a parser defect cannot take down the host.

## 5. Architecture tests

Automated checks that the layering holds, because layering is easy to break
accidentally. The project graph and the rules are in
[ADR-0012](../decisions/ADR-0012-layering-and-project-graph.md):

- `MailBridge.Core` references no other MailBridge project. Its package
  references are the base class library, `Microsoft.Extensions.*` and
  MimeKit.
- `MailBridge.Application`, `MailBridge.Protocols`, `MailBridge.Forwarding`
  and `MailBridge.Migration` reference no provider implementation.
- Only `MailBridge.Service` references `MailBridge.Providers.MailCom`.
- `MailBridge.Dashboard` references `MailBridge.Core` and
  `MailBridge.Application`, not `MailBridge.Service`.
- `MailBridge.Cli` references `MailBridge.Core`, `MailBridge.Application` and
  `MailBridge.Storage` for the offline read-only path, and none of
  `MailBridge.Sync`, `MailBridge.Forwarding`, `MailBridge.Migration`,
  `MailBridge.Browser`, `MailBridge.Providers.MailCom` or
  `MailBridge.Service`.
- Only `MailBridge.Storage` references `Microsoft.Data.Sqlite`.
- Only `MailBridge.Browser` references Playwright.
- The solution builds with these references and no reference cycle.
- A test asserts that the CLI's offline read-only queries produce the same
  archive results as the equivalent online command.

## 6. Fixtures

- Synthetic mail corpus generated by a fixture builder: plain text, HTML,
  multipart alternative, multipart mixed with attachments, inline images,
  non ASCII subjects and display names, internationalised addresses, very
  large attachments, malformed MIME, messages without `Message-ID`,
  messages with duplicate `Message-ID`, and messages with unusual encodings.
- Recorded provider API responses as JSON fixtures, sanitised by the same
  redaction rules as the probe harness, used for provider adapter tests. A
  fixture is the provider's own response shape (folders, quota, account
  settings, message list), not a rendered page, and it is paired with the
  typed model the adapter must produce from it. These are treated as
  confidential review artefacts and are not committed with real content.
- A fake provider API server, shared by the integration tests, providing
  deterministic folders, messages, attachments, pagination and failure
  injection, including responses with an unexpected shape.

## 7. Failure injection

Failure scenarios are not simulated by mocking the code under test. They are
produced by breaking the environment:

- Kill the browser process.
- Drop the network (a local proxy that refuses connections).
- Terminate the process during a write.
- Fill the disk (a bounded volume or a quota).
- Serve an expired session.
- Serve a truncated response.
- Serve a duplicate page of the message list.
- Exceed the connection limit.

## 8. Coverage

Coverage percentage is not a target. The measure of test quality is the
acceptance criteria list in the roadmap, which is checked item by item before
a milestone is closed.
