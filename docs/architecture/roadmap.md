# Development roadmap

Status: **Milestone 1 in progress.**

The specification defines ten milestones. This document restates them as
verifiable stages with entry and exit criteria, records the dependencies
between them, and marks the decisions that are still open.

Sizing is relative, not absolute: S is under a day of focused work, M is a
few days, L is a week or more, XL is multiple weeks. Absolute estimates are
deliberately omitted until the two open questions in
[decisions/README.md](../decisions/README.md) are resolved, because both of
them can change the size of a milestone by an order of magnitude.

## Milestone map

| # | Milestone | Depends on | Size | Status |
| --- | --- | --- | --- | --- |
| 1 | Research and feasibility | none | M | In progress, research complete |
| 2 | Provider proof of concept | 1 | L | Not started |
| 3 | Core storage and account management | 2 | L | Not started |
| 4 | Synchronisation | 3 | XL | Not started |
| 5 | Embedded mail protocols | 3 | XL, in house | Not started |
| 6 | Outgoing mail | 2, 3 | L | Not started |
| 7 | Automatic forwarding | 6 | L | Not started |
| 8 | Migration and export | 3, 5 | L | Not started |
| 9 | Management interfaces | 3, 4, 6, 7, 8 | XL | Not started |
| 10 | Hardening and deployment | 9 | L | Not started |

Milestones 5, 6, 7 and 8 are partially parallelisable. Milestone 9 is the
integration point and cannot start meaningfully before the services it
exposes exist.

### What the research changed

The milestone 1 research produced four decisions that reshape the plan.

| Finding | Decision | Effect on the plan |
| --- | --- | --- |
| Official IMAP, POP3 and SMTP are a **Premium-only** feature on mail.com, so free accounts have no protocol access at all | ADR-0007, ADR-0008 | The browser transport is not a convenience layer, it is the only local protocol path for the target account tier. Both transports are built. |
| No mature, permissively licensed embedded IMAP server exists for modern .NET | ADR-0005 | The IMAP, POP3 and SMTP servers are implemented in house. Milestone 5 is the schedule risk of the project and is not allowed to overlap with milestone 9. |
| The webmail surface is undocumented, and the older HTML surface it replaced no longer resolves | ADR-0007 | The provider adapter must discover and validate the live endpoints, fail loudly when the provider changes, and never guess. A live capture with an authorized account is a milestone 2 gate. |
| No raw RFC 822 source was found in any web or mobile surface | ADR-0007 | Messages from the web transport are reconstructed and labelled as such. Fidelity is recorded per message, so a transport that later serves the original upgrades the archive rather than duplicating it. |

---

## Milestone 1: Research and feasibility

**Goal.** Establish what is actually possible, with evidence, before writing
production code.

**Scope.**

- Evaluate every candidate dependency: licences, maintenance status, security
  advisories, cross platform support.
- Investigate Mail.com: official protocol access, web application
  architecture, authentication model, capability matrix, fidelity of message
  retrieval, terms of service boundaries.
- Build the provider probe harness that produces the live observations.
- Establish the project structure, the architecture documents, the decision
  records and the roadmap.
- Initialise the Git repository with a correct `.gitignore`.

**Acceptance criteria.**

1. Every dependency that will be referenced has a written evaluation with
   licence, maintenance evidence, platform support and a verdict.
2. The Mail.com capability matrix lists every capability in the specification
   with a status and a source, and anything unverified is labelled as such
   with a way to verify it.
3. The provider probe harness builds with zero warnings and its self test
   passes, demonstrating capture, redaction and inventory extraction without
   needing credentials.
4. An architecture document exists that a new contributor can follow.
5. Every architectural decision that was taken has a decision record, and
   every decision that was not taken is listed as an open question.
6. The repository builds and the Git history contains a meaningful first
   commit.

**Exit criteria.** The open questions that would change the shape of the
product are answered, or explicitly deferred with a plan.

**Risks.** The largest risk is that Mail.com offers official IMAP, POP3 and
SMTP access, in which case the browser transport has a narrower purpose than
the specification assumes. This is OQ-01 and it is investigated first.

---

## Milestone 2: Provider proof of concept

**Goal.** A single program that performs the ten operations the specification
lists, against a real account, with a real browser.

**Scope.**

- Authentication, including the interactive challenge path.
- Persistent session reuse across restarts.
- Folder enumeration, message enumeration, message retrieval, attachment
  retrieval.
- Local save of a retrieved message.
- Submission of a test message.
- Expired authentication detection.
- Recovery from ordinary network and browser failures.
- The live capture that establishes the provider's real endpoints, using the
  provider probe harness, against a free tier account owned by the
  maintainer. The capture procedure is the twelve step checklist in
  [research/mailcom.md](../research/mailcom.md).
- Two transports for the mail.com provider: the browser transport against the
  webmail application, and the official IMAP and SMTP transport. The browser
  transport is proven against the free tier account first, because that is
  the case where it is the only option. The protocol transport is exercised
  against a Premium account if one is available, and its behaviour is
  otherwise taken from the published server settings.

**Acceptance criteria.**

1. A first run authenticates against a real account, using either
   credentials or a human completed interactive challenge.
2. A second run, after a process restart, reuses the persisted session and
   does not require re-authentication.
3. Folder enumeration returns the account's folders with stable identifiers.
4. Message retrieval returns at least one message with its complete content,
   and the fidelity of that content is documented (original source, or
   reconstruction with a stated loss list).
5. Attachment retrieval produces bytes whose hash matches the provider's
   stated size and content type.
6. A test message sent through the proof of concept appears in the provider's
   sent folder.
7. Invalidating the session (by signing out or by waiting it out) is detected
   within one polling cycle and reported, not silently retried.
8. Killing the browser process mid operation results in a clean restart of the
   browser and a bounded retry, with no orphaned processes.
9. The endpoint inventory produced by the live capture is recorded, with the
   confidence of each entry, and the provider adapter is written against the
   verified entries only.
10. The verdict on original RFC 822 source availability is recorded, and the
    fidelity contract in ADR-0007 is confirmed or amended.
11. The verdict on whether the provider's mobile JSON API is usable by a
    free tier account is recorded, and a decision is taken on whether it
    becomes a third transport.

**Exit criteria.** The capability matrix is confirmed against a live account
and the provider implementation for the confirmed capabilities is agreed.

**Dependencies.** Milestone 1. Requires an authorized test account from the
maintainer.

---

## Milestone 3: Core storage and account management

**Goal.** The durable substrate: metadata, payloads, accounts, configuration,
credential protection.

**Scope.**

- SQLite schema, migrations, indexes, WAL.
- Payload store with atomic writes, content addressing and integrity checks.
- Account CRUD, enable, disable, pause, resume.
- Configuration binding and startup validation.
- Credential protection: password hashing for local protocol credentials,
  encryption for recoverable secrets.
- Provider registry and capability validation.

**Acceptance criteria.**

1. Migrations apply to an empty database and to an existing one, and a
   repeated run is a no op.
2. A message is written atomically. A crash mid write leaves no file visible
   under its final path.
3. The integrity check verifies every payload file against its path and
   reports mismatches with the account and message affected.
4. Two accounts with identical message content produce two separate payloads
   and no cross account visibility.
5. Local protocol credentials are stored as a salted hash and cannot be
   recovered from the database.
6. A recoverable secret is encrypted at rest and is not readable from a plain
   text database dump.
7. Invalid configuration fails startup with a message naming the setting and
   the accepted values.
8. Disabling an account stops its worker without affecting other accounts.

---

## Milestone 4: Synchronisation

**Goal.** A reliable, restart safe, resumable synchronisation engine.

**Scope.**

- Initial full synchronisation, date limited initial synchronisation.
- Incremental synchronisation using provider continuation tokens.
- Folder discovery and folder scoped synchronisation.
- Attachment retrieval.
- Read and flag synchronisation, bidirectional where supported.
- Local tombstones, remote move detection.
- Conflict resolution.
- Rate limiting, backoff, cancellation, no overlap per account.

**Acceptance criteria.**

1. A first synchronisation stores all messages of the configured scope and
   the archive is readable in the protocol servers.
2. A second synchronisation with no provider side change downloads nothing.
3. A new message on the provider appears locally within one interval.
4. Killing the process mid synchronisation and restarting resumes without
   duplicate message rows and without re downloading messages already stored.
5. A local delete survives subsequent synchronisation passes and the message
   is not downloaded again.
6. A remote move by the provider updates the folder membership without
   re downloading the payload.
7. A read state change in a client propagates to the provider where the
   provider supports it, and the direction of the change is recorded.
8. Two synchronisation passes for the same account cannot run concurrently.
9. A provider outage produces backoff and a clear error, not a hot loop.

---

## Milestone 5: Embedded mail protocols

**Goal.** Local IMAP, POP3 and SMTP that ordinary clients accept.

**Scope.** The protocol servers are implemented in house, per
[ADR-0005](../decisions/ADR-0005-embedded-protocol-servers.md), because the
dependency evaluation found no mature, permissively licensed embedded IMAP
server for modern .NET and no usable POP3 server at all.

- IMAP4rev1 baseline: authentication, TLS, select, list, search, fetch
  (envelope, body, body structure, flags), store, copy, move, expunge, append,
  UID commands, UIDVALIDITY, IDLE, noop, logout. Only capabilities that are
  implemented and tested are advertised.
- POP3: user, pass, APOP optional, stat, list, uidl, retr, dele, rset, top,
  quit, transaction and update semantics.
- SMTP: EHLO, STARTTLS, AUTH PLAIN and LOGIN, MAIL FROM with AUTH
  parameter, RCPT TO, DATA, SIZE, 8BITMIME, UTF8, message submission.
- Local credential authentication, independent of provider credentials.
- Connection limits, timeouts, graceful drain.
- A protocol conformance suite that drives every command over a real socket.

**Acceptance criteria.**

1. Thunderbird connects over IMAP with implicit TLS and lists folders and
   messages.
2. Outlook desktop connects over IMAP and over POP3.
3. A mobile client connects and can read, mark read and move a message.
4. UIDs are stable across a service restart and across a synchronisation
   cycle.
5. UIDVALIDITY is persisted and does not change unless the folder is
   recreated.
6. Messages remain readable when the provider is unreachable and the browser
   is not running.
7. Only capabilities that are implemented are advertised in the IMAP CAPABILITY
   response.
8. An SMTP client submits a message with attachments and it reaches the
   provider's sent folder.
9. An SMTP client that tries to send as an address that does not belong to
   the authenticated account is rejected.
10. An unauthenticated SMTP client is rejected, and a client exceeding the
    connection limit is refused rather than queued without bound.

**Dependencies.** Milestone 3. Interoperability is verified with independent
client implementations, not only with internal tests.

---

## Milestone 6: Outgoing mail

**Goal.** A durable, honest submission pipeline.

**Scope.**

- Persistent outgoing queue with the specified state machine.
- Provider submission through the provider contract.
- Sent message reconciliation to resolve uncertain submissions.
- Retry policy, backoff, retry limit, manual retry, cancellation.
- Failure reporting.

**Acceptance criteria.**

1. An SMTP submission returns success only after the message is durably in
   the queue.
2. The queue survives a restart with its states intact.
3. A provider that refuses a message moves it to permanently failed with a
   visible reason.
4. A network failure during submission moves it to uncertain, not to
   submitted and not to failed.
5. Reconciliation resolves an uncertain item by finding the message in the
   provider sent folder, and leaves it for operator attention when it cannot.
6. No message is submitted twice as a result of a retry after a crash.
7. Queue depth is visible in the dashboard and the CLI.

---

## Milestone 7: Automatic forwarding

**Goal.** Forwarding as a first class, reliable, non destructive feature.

**Scope.**

- Rule engine with the full match surface and inclusion and exclusion.
- Priority and stopping behaviour.
- Three forwarding formats.
- Delivery through the provider or through external SMTP relays.
- Per destination delivery state, duplicate prevention, loop detection.
- Manual forwarding, previews, history.

**Acceptance criteria.**

1. A rule matching on sender domain forwards only matching messages.
2. An exclusion rule wins over an inclusion rule of lower priority, and the
   documented priority rules hold.
3. Three formats are produced and each is verified to be a valid MIME
   message that opens correctly in a mail client, with attachments preserved
   where the format allows.
4. A message forwarded to two destinations is delivered to both, and a
   failure on one does not cause the other to be delivered twice.
5. A message is not forwarded again on the next synchronisation pass.
6. A forwarding loop through a configured account address is detected and
   stopped.
7. The original message is still present in the archive after forwarding.
8. An external SMTP relay is used for one destination while the provider is
   used for another, on the same account.

---

## Milestone 8: Migration and export

**Goal.** Moving a mailbox elsewhere, and getting the data out entirely.

**Scope.**

- IMAP destination migration with APPEND.
- Folder mapping, date limits, resumability, dry run, verification.
- Continuous migration mode.
- EML and MBOX export, full and partial.
- Backup and restore of metadata, payloads, configuration and queues.

**Acceptance criteria.**

1. A dry run reports what would be migrated without writing to the
   destination.
2. A migration interrupted halfway resumes and does not duplicate messages in
   the destination.
3. Message dates, read state and flags are preserved in the destination where
   the destination supports them, and the loss is reported where it does not.
4. The source is not modified by a migration.
5. Continuous migration copies newly synchronised messages within one
   interval.
6. An EML export reproduces the stored bytes exactly.
7. An MBOX export is parseable by standard tools and contains the expected
   message count.
8. A restore reproduces a working installation from a backup, and secrets are
   excluded from ordinary backups.

---

## Milestone 9: Management interfaces

**Goal.** Operate the whole product from a dashboard and from a command line,
over the same services.

**Scope.**

- Blazor dashboard covering overview, accounts, forwarding, migration, logs
  and diagnostics.
- CLI covering the specified command set.
- Shared management API.
- Dashboard authentication, session expiry, rate limiting.
- Sanitised diagnostic export.

**Acceptance criteria.**

1. Every CLI command and every dashboard action goes through the same
   application service layer. An architecture test proves it.
2. The dashboard shows the specified overview data and updates without a
   manual page reload.
3. The dashboard never renders provider supplied HTML directly.
4. The CLI produces meaningful exit codes and supports JSON output.
5. An account can be added, authenticated, synchronised and removed from
   either surface.
6. Removing an account does not delete its archive.
7. Log viewing supports level, category and account filters, and search.
8. Diagnostic exports contain no credentials, cookies or tokens.

---

## Milestone 10: Hardening and deployment

**Goal.** Fit to run unattended for years.

**Scope.**

- Security review against the specification's list.
- Reliability, soak and performance testing.
- Cross platform validation on Windows x64 and Linux x64.
- Windows Service and systemd packaging, install and uninstall scripts,
  startup, recovery, graceful stop.
- Documentation completion.

**Acceptance criteria.**

1. A security review finds no unfixed high severity issue, and every
   specification security requirement is either implemented or explicitly
   documented as not applicable.
2. A seven day soak run shows no unbounded memory growth, no orphan browser
   processes and no error accumulation.
3. Idle CPU usage is negligible when there is nothing to do.
4. The service starts automatically after a reboot on both platforms and
   recovers from an unexpected termination.
5. A graceful stop completes within the documented time bound.
6. The documented installation procedure works from a clean machine on both
   platforms, performed by someone who did not build it.
7. All documentation listed in the specification exists and matches the
   implementation.

---

## Definition of done for every milestone

- The code builds with zero warnings and zero errors under
  `TreatWarningsAsErrors`.
- The tests for the milestone's acceptance criteria exist and pass.
- A failure scenario test exists for the milestone's most dangerous path.
- The relevant documentation is updated in the same commit range.
- The Git history contains logically scoped commits, each of which builds and
  passes its tests.
- Nothing that is not implemented is described as implemented.
