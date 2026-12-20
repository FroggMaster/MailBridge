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

### Interoperability

Compatibility is checked with independent client implementations, not only
with our own code. The planned clients are Thunderbird (cross platform), a
Python IMAP client, and a minimal hand written client for protocol edge
cases. Where a commercial client cannot be automated, the check is performed
manually and recorded in the milestone 10 verification notes.

### Queue and submission

- The queue survives a restart with its states intact.
- A submission that fails mid flight is marked uncertain, not submitted and
  not failed.
- Reconciliation resolves an uncertain item by finding it in the provider sent
  folder.
- A retry after a crash does not submit twice.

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
- The dashboard does not render unsanitised message or provider HTML.
- Logs and diagnostic exports contain no credential material.
- The SMTP server cannot be used as an open relay.
- Local protocol credentials are stored hashed and are not recoverable.

### Recovery

- Browser crash during an operation.
- Network disconnection during an operation.
- Application crash during a synchronisation or a submission.
- Expired provider authentication is detected and reported.
- Interrupted message download is retried rather than duplicated.
- Insufficient disk space during a write is handled as a temporary failure,
  not a corrupt archive.

### Cross platform

The same test suite runs on Windows and Linux. Platform specific behaviour
(file permissions, service installation, path handling) has its own tests
guarded by an operating system check.

## 4. Architecture tests

Automated checks that the layering holds, because layering is easy to break
accidentally:

- `MailBridge.Core` references no project and no package outside the base
  class library and `Microsoft.Extensions.*`.
- No project except `MailBridge.Service` references `MailBridge.Providers.MailCom`.
- `MailBridge.Cli` references the shared contracts and the API client only.
- The storage layer is the only project that references `Microsoft.Data.Sqlite`.
- The browser layer is the only project that references Playwright.

## 5. Fixtures

- Synthetic mail corpus generated by a fixture builder: plain text, HTML,
  multipart alternative, multipart mixed with attachments, inline images,
  non ASCII subjects and display names, internationalised addresses, very
  large attachments, malformed MIME, messages without `Message-ID`,
  messages with duplicate `Message-ID`, and messages with unusual encodings.
- Recorded provider sessions, sanitised by the same redaction rules as the
  probe harness, used for provider adapter tests. These are treated as
  confidential review artefacts and are not committed with real content.
- A fake webmail server, shared by the integration tests, providing
  deterministic folders, messages, attachments, pagination and failure
  injection.

## 6. Failure injection

Failure scenarios are not simulated by mocking the code under test. They are
produced by breaking the environment:

- Kill the browser process.
- Drop the network (a local proxy that refuses connections).
- Terminate the process during a write.
- Fill the disk (a bounded volume or a quota).
- Serve an expired session.
- Serve a truncated response.
- Serve a duplicate page.
- Exceed the connection limit.

## 7. Coverage

Coverage percentage is not a target. The measure of test quality is the
acceptance criteria list in the roadmap, which is checked item by item before
a milestone is closed.
