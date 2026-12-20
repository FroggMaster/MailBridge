# Development roadmap

Status: **Milestone 1 complete; the live capture gate is outstanding.
Milestone 2 not started.**

The specification defines ten milestones. This document restates them as
verifiable stages with entry and exit criteria, records the dependencies
between them, and marks the decisions that are still open.

Sizing is relative, not absolute: S is under a day of focused work, M is a
few days, L is a week or more, XL is multiple weeks. Absolute estimates are
deliberately omitted; the largest schedule risk is the in-house IMAP server,
which the dependency evaluation estimates at six to twelve weeks to credible
interop plus months of hardening.

## Milestone map

| # | Milestone | Depends on | Size | Status |
| --- | --- | --- | --- | --- |
| 1 | Research and feasibility | none | M | Complete, live capture gate outstanding |
| 2 | Provider proof of concept | 1 | L | Not started |
| 3 | Storage and account management | 2 | L | Not started |
| 4 | Synchronisation | 3 | XL | Not started |
| 5 | Embedded IMAP | 4 | XL, in house | Not started |
| 6 | Outgoing mail | 2, 3 | L | Not started |
| 7 | Automatic forwarding | 4, 6 | L | Not started |
| 8 | Migration and export | 4 | L | Not started |
| 9 | Management interfaces | 3, 4, 6, 7, 8 | XL | Not started |
| 10 | Hardening and deployment | 5, 9 | L | Not started |

Milestones 5, 6, 7 and 8 can run in parallel once their dependencies are met:
5 and 8 after milestone 4, 6 after milestones 2 and 3, and 7 after milestones
4 and 6. Milestone 9 is the integration point and cannot start meaningfully
before the services it exposes exist. Milestone 10 closes the deferred client
interoperability and, if it is delivered, POP3.

### What ships first

The first usable release is the operator goal, one account end to end: one
account, authenticated interactively, a date-limited archive, IMAP read and
write in Thunderbird, sending from the original address, and forwarding of
new mail only, on Windows and Linux. That is milestones 1 to 7; deployment
packaging and hardening follow in milestone 10. The rest of the feature set
(migration and export, the full management surfaces, hardening and the
remaining clients) follows. The ordering is deliberate: the
maintainer's account is a free tier account with two-factor authentication,
no external SMTP relay and Thunderbird as the only client, so one working
account matters more than breadth.

### What the research changed

The milestone 1 research and the decisions taken on it reshape the plan.

| Finding | Decision | Effect on the plan |
| --- | --- | --- |
| Official IMAP, POP3 and SMTP are a **Premium-only** feature on mail.com, so free accounts have no protocol access at all | ADR-0007, ADR-0008 | The browser transport is not a convenience layer, it is the only local protocol path for the target account tier. Both transports are built. |
| No mature, permissively licensed embedded IMAP server exists for modern .NET | ADR-0005 | The IMAP, POP3 and SMTP servers are implemented in house. IMAP is validated against Thunderbird before the rest of the command set; POP3 is deferred until the IMAP interop gate passes, and is not removed. Milestone 5 is the schedule risk of the project. |
| The webmail surface is undocumented, and the older HTML surface it replaced no longer resolves | ADR-0007 | The provider adapter must discover and validate the live endpoints, fail loudly when the provider changes, and never guess. A live capture with the maintainer's free tier, two-factor account is a milestone 2 gate. |
| No raw RFC 822 source was found in any web or mobile surface | ADR-0007 | Messages from the web transport are reconstructed and labelled as such. Fidelity is recorded per message, so a transport that later serves the original upgrades the archive rather than duplicating it. |
| The webmail turned out to be a thin client over the provider's own JSON API, and that API is the same "Trinity" family the official mobile application uses | ADR-0013 | The web transport is an HTTP JSON client with a bearer token, not a DOM scraper. The browser is used only to log in and renew the session, so a running service normally has no Chromium process at all, and the adapter becomes testable against recorded fixtures. |
| The account has to survive: free tier, two-factor authentication, no external relay, six-month inactivity termination, IP blocks, HTTP 429 and "irregular activity" blocks | ADR-0011, ADR-0010, ADR-0009 | The provider password is not stored by default, and a two-factor account never logs in unattended. Initial synchronisation is date-limited by default, metadata first, with a paced body fetch. Forwarding applies only to mail received after a rule is activated. Sending is capped at 10 per hour and 50 per day, shared by direct sends and forwards, and the excess is queued. The request budget is at most 6 per minute sustained, at most 1,000 per hour for a backfill, with a hard stop after 3 consecutive failures. |

---

## Milestone 1: Research and feasibility

Status: complete.

**Goal.** Establish what is actually possible, with evidence, before writing
production code.

**Scope.**

- Evaluate every candidate dependency: licences, maintenance status, security
  advisories, cross platform support.
- Investigate Mail.com: official protocol access, web application
  architecture, authentication model, capability matrix, fidelity of message
  retrieval, terms of service boundaries.
- Investigate browser detection and the operational request budget.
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

**Outstanding gate.** The live capture with the maintainer's own account has
not been run. The probe harness is built and its self test passes, but live
mode has not been exercised against mail.com. The live capture is the
remaining gate before milestone 2 closes.

**Risks.** The largest risk at the start was that Mail.com offers official
IMAP, POP3 and SMTP access, which would narrow the purpose of the browser
transport. That is answered: protocol access is Premium-only, so for the free
tier the browser transport is the only path. The remaining risk is that the
webmail endpoints are still unverified until the live capture is run.

---

## Milestone 2: Provider proof of concept

Status: not started.

**Goal.** A single program that performs the ten operations the specification
lists, against a real account, with a real browser, and settles the questions
the live capture is designed to answer.

**Scope.**

- Authentication, including the interactive challenge path and the second
  factor completed by the operator in a headed browser.
- Persistent session reuse across restarts.
- Folder enumeration, message enumeration, message retrieval, attachment
  retrieval.
- Local save of a retrieved message.
- Submission of a test message.
- Expired authentication detection.
- Recovery from ordinary network and browser failures.
- The live capture that establishes the provider's real endpoints, using the
  provider probe harness, against the free tier account owned by the
  maintainer, which has two-factor authentication enabled. The capture
  procedure is the twelve step checklist in
  [research/mailcom.md](../research/mailcom.md).
- Two transports for the mail.com provider: the browser transport against the
  webmail application, and the official IMAP and SMTP transport. The browser
  transport is proven against the free tier account first, because that is
  the case where it is the only option. The protocol transport is exercised
  against a Premium account if one is available, and its behaviour is
  otherwise taken from the published server settings.
- The capability matrix confirmed against the live account.
- The verdict on original RFC 822 source availability.
- The verdict on whether the `noscript` fallback path still serves a
  no-JavaScript webmail. **Answered: it is a browser support notice, not a
  webmail.**
- The verdict on whether the provider's mobile JSON API is usable by a free
  tier account. **Answered: it needs the official application's client
  identity and a static secret, so it is a documented opt-in fallback only.**
- The provider's JSON API mapped: the bearer token, the folder list, the
  message list and the shape of every field. **Done.**

**Acceptance criteria.**

1. A first run authenticates against a real account, using either credentials
   or a human completed interactive challenge, including the second factor.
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
10. The capability matrix is confirmed against the live free tier account,
    and every capability that remains unverified is labelled as such with a
    way to verify it.
11. The verdict on original RFC 822 source availability is recorded, and the
    fidelity contract in ADR-0007 is confirmed or amended. **Outstanding:
    whether `mailURI` returns the original source.**
12. The verdict on the `noscript` fallback path is recorded: whether it
    serves a no-JavaScript webmail, and whether it is a viable transport.
    **Answered: it is a browser support notice, so there is no server
    rendered surface to fall back on.**
13. The verdict on whether the provider's mobile JSON API is usable for a free
    tier account is recorded, and a decision is taken on whether it becomes a
    third transport. **Answered: an opt-in fallback only.**
14. The provider's JSON API is mapped: the token endpoint, the folder list,
    the message list, and the field names of a message, its headers and its
    attachments. **Done.**
15. The body resource, the attachment resource and the send flow are mapped,
    including whether a body fetch marks the message read on the provider.
    **Outstanding, and the most important remaining question in this
    milestone: if a body fetch marks the message read, then archiving a
    mailbox marks all of it read.**

**Exit criteria.** The live capture against the maintainer's free tier,
two-factor account is complete, the sanitized observations are recorded, the
capability matrix is confirmed against the live account, and the provider
implementation for the confirmed capabilities is agreed.

**Dependencies.** Milestone 1. Requires the maintainer's free tier account
with two-factor authentication for the live capture, and a Premium account if
the protocol transport is to be exercised live.

**Risks.** The webmail SPA endpoints are unverified until the capture is run,
and a challenge during the capture can stop the flow and require the operator.
A Premium account may not be available to exercise the protocol transport
live.

---

## Milestone 3: Storage and account management

Status: not started.

**Goal.** The durable substrate, plus the minimum operator path needed to add
an account and authenticate it interactively.

**Scope.**

- SQLite schema, migrations, indexes, WAL.
- Payload store with atomic writes, content addressing and integrity checks.
- Account CRUD, enable, disable, pause, resume.
- Configuration binding and startup validation.
- Credential protection: password hashing for local protocol credentials,
  encryption for recoverable secrets, and master key protection per ADR-0009.
- The authentication state machine from ADR-0011: `Unauthenticated`,
  `Authenticating`, `NeedsOperator`, `Authenticated`, `SessionExpired`. The
  provider password is not stored by default, and an account with two-factor
  authentication never logs in unattended.
- Provider registry and capability validation.
- The minimum operator path: a small set of CLI commands or a very small
  dashboard page that can add an account and start an interactive login. This
  is built here, not at milestone 9, because interactive authentication is
  needed by milestone 4 and cannot wait.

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
9. The minimum operator path adds an account and starts an interactive login,
   and the headed browser opens for the operator to complete the second
   factor.
10. The authentication state of an account is visible from the minimum
    operator path.
11. A failed login produces one attempt and then the `NeedsOperator` state;
    an expired session never triggers an automatic login; and an account with
    two-factor authentication never attempts a login without the operator
    present.
12. The provider password is not stored unless the operator explicitly
    enables unattended re-authentication, and that setting is refused for an
    account with two-factor authentication.

---

## Milestone 4: Synchronisation

Status: not started.

**Goal.** A reliable, restart safe, resumable synchronisation engine that
keeps the archive current within the account's request budget.

**Scope.**

- Date-limited initial synchronisation by default, to a configurable window
  with a default of 12 months. A full backfill is an explicit, separately
  confirmed operation that can be paused and cancelled.
- Metadata first: the folder structure and message headers are fetched first,
  so the operator can see what is there and choose what to fetch. Bodies are
  fetched by a paced background job, newest messages first.
- Paced body fetch, at the backfill rate.
- Incremental synchronisation using provider continuation tokens.
- Folder discovery and folder scoped synchronisation.
- Attachment retrieval.
- Duplicate detection by account, provider message id and folder membership;
  the `Message-ID` header is never used as a deduplication key.
- Read and flag synchronisation with a pending-change model, bidirectional
  where supported.
- Local tombstones, remote move detection.
- Conflict resolution.
- Incomplete-message ingest states, for a message whose body has not been
  fetched or whose fetch was interrupted.
- Rate limiting, backoff, cancellation, no overlap per account: at most 6
  requests per minute sustained, at most 1,000 requests per hour for a
  backfill, and a hard stop after 3 consecutive failures.

**Acceptance criteria.**

1. A first synchronisation stores all messages of the configured scope, and
   the archive is readable through the storage query API. Protocol server
   readability is verified in milestone 5.
2. A second synchronisation with no provider side change downloads nothing.
3. A new message on the provider appears locally within one interval.
4. Killing the process mid synchronisation and restarting resumes without
   duplicate message rows and without re downloading messages already stored.
5. A local delete survives subsequent synchronisation passes and the message
   is not downloaded again.
6. A remote move by the provider updates the folder membership without
   re downloading the payload.
7. A local read or flag state change propagates to the provider where the
   provider supports it, and the direction of the change is recorded.
8. Two synchronisation passes for the same account cannot run concurrently.
9. A provider outage produces backoff and a clear error, not a hot loop.
10. The default initial scope is date-limited, and the first pass stores
    metadata (folders and headers) before any body is fetched; bodies are then
    fetched by a paced background job, newest first.
11. A message whose body has not been fetched, or whose fetch was interrupted,
    is stored in a documented incomplete state and is not reported as
    complete.
12. The provider adapter never exceeds the configured request budget (at most
    6 requests per minute sustained, at most 1,000 requests per hour for a
    backfill), and pauses the account after 3 consecutive failures.
13. A full backfill is refused unless the operator explicitly confirms it, and
    it can be paused and cancelled.

---

## Milestone 5: Embedded IMAP

Status: not started.

**Goal.** Local IMAP that Thunderbird accepts, implemented in house, with the
POP3 server deferred.

**Scope.** The protocol servers are implemented in house, per
[ADR-0005](../decisions/ADR-0005-embedded-protocol-servers.md), because the
dependency evaluation found no mature, permissively licensed embedded IMAP
server for modern .NET and no usable POP3 server at all. The servers sit over
a shared socket, TLS, authentication and session plumbing layer and behind
the internal `IMailServerHost` abstraction, so a library can be substituted
later.

- Gate 1: a minimal read and write IMAP subset, validated against Thunderbird.
- Gate 2: the full IMAP command set from ADR-0005.
- POP3 is a deferred item, moved from this milestone to milestone 10 or a
  dedicated later milestone. It is deferred, not removed.
- SMTP submission is milestone 6.
- Local credential authentication, independent of provider credentials.
- Connection limits, timeouts, graceful drain.
- A protocol conformance suite that drives every command over a real socket.
- UIDs and UIDVALIDITY persisted in the metadata database next to the
  synchronisation state, so they survive restarts and are shared with the
  synchronisation engine.

The **IMAP interop gate** is explicit: Thunderbird must connect over implicit
TLS, list folders and messages, fetch a body, set and read a flag, and move or
copy a message, with UIDs stable across a service restart.

**Acceptance criteria.**

1. Thunderbird connects over IMAP with implicit TLS and lists folders and
   messages.
2. Thunderbird fetches a message body, and the bytes served match the stored
   message bytes.
3. Thunderbird sets and reads a flag, and the change is recorded as a pending
   change for propagation to the provider where supported.
4. Thunderbird moves or copies a message between folders, and the archive
   membership is updated.
5. UIDs are stable across a service restart and across a synchronisation
   cycle, and UIDVALIDITY is persisted and does not change unless the folder
   is recreated.
6. Messages remain readable when the provider is unreachable and the browser
   is not running.
7. Only capabilities that are implemented are advertised in the IMAP
   CAPABILITY response, and the advertised set matches the implemented command
   registry.
8. The full IMAP command set in ADR-0005 is implemented and passes the
   conformance suite over a real socket.
9. A message larger than the configured buffer is served without loading it
   entirely into memory.
10. The archive stored in milestone 4 is readable through the protocol
    servers, which completes the readability criterion deferred from milestone
    4.

**Exit criteria.** The IMAP interop gate passes against Thunderbird before the
full command set is started, and the full command set passes the conformance
suite.

**Dependencies.** Milestone 4, because the server serves the archive.
Interoperability is verified with independent client implementations, not only
with internal tests.

**Risks.** This is the schedule risk of the project. The dependency evaluation
estimates six to twelve weeks to credible IMAP interop and a further three to
six months of client quirk and security fixes. `LumiSoft.Net.dll` 10.8.0 is
retained as the documented fallback behind `IMailServerHost` if the in-house
server fails to reach interop within its milestone.

---

## Milestone 6: Outgoing mail

Status: not started.

**Goal.** A durable, honest submission pipeline, bounded by the account's send
caps.

**Scope.**

- Persistent outgoing queue with the specified state machine.
- Provider submission through the provider contract.
- Sent message reconciliation to resolve uncertain submissions.
- Retry policy, backoff, retry limit, manual retry, cancellation.
- Failure reporting.
- The SMTP submission server, implemented in house per ADR-0005: EHLO,
  STARTTLS, AUTH PLAIN and LOGIN, MAIL FROM with AUTH parameter, RCPT TO, DATA,
  SIZE, 8BITMIME, UTF8. It accepts a message into the queue and returns `250`
  only after the queue transaction commits.
- Send caps: at most 10 messages per hour and 50 per day per account, shared
  between direct sends and forwards. The excess is queued rather than dropped.
  Burst at most 1 message per 10 seconds.

**Acceptance criteria.**

1. An SMTP submission returns success only after the message is durably in
   the queue.
2. The queue survives a restart with its states intact.
3. A provider that refuses a message moves it to permanently failed with a
   visible reason.
4. A network failure during submission moves it to uncertain, not to submitted
   and not to failed.
5. Reconciliation resolves an uncertain item by finding the message in the
   provider sent folder, and leaves it for operator attention when it cannot.
6. No message is submitted twice as a result of a retry after a crash.
7. Queue depth is visible to the operator through the minimum operator path
   built in milestone 3.
8. An SMTP client submits a message with attachments and it reaches the
   provider's sent folder.
9. An SMTP client that tries to send as an address that does not belong to the
   authenticated account is rejected.
10. An unauthenticated SMTP client is rejected, and a client exceeding the
    connection limit is refused rather than queued without bound.
11. The SMTP server returns `250` only after the queue transaction commits,
    including when the commit is forced to fail.
12. Direct sends are capped at 10 messages per hour and 50 per day per
    account, and the excess is queued rather than dropped.
13. A provider authentication failure moves the item to a state that waits for
    the operator, and no login is attempted.

**Dependencies.** Milestones 2 and 3.

---

## Milestone 7: Automatic forwarding

Status: not started.

**Goal.** Forwarding as a first class, reliable, non destructive feature that
applies to new mail only.

**Scope.**

- Rule engine with the full match surface and inclusion and exclusion.
- Priority and stopping behaviour.
- Activation watermark: each rule records its activation timestamp, and a
  message is a forwarding candidate only if the provider's receive timestamp
  is after the activation timestamp. A rule that is disabled and re-enabled
  keeps its original activation timestamp.
- Three forwarding formats.
- Delivery through the provider, which is the only route for the maintainer's
  account because there is no external SMTP relay; external SMTP relay support
  remains available where an operator configures one.
- Historical forwarding as a separate, capped, previewed operation: its own
  preview, a hard message count cap, the backfill rate and a stop control. It
  is never a side effect of enabling a rule.
- Per destination delivery state, duplicate prevention, loop detection.
- Manual forwarding, previews, history.
- Send caps shared with direct sends: at most 10 per hour and 50 per day per
  account, excess queued rather than dropped, burst at most 1 per 10 seconds,
  and the per message limits from ADR-0011 (20 recipients, 10 attachments, 20
  MB total attachment size, never above the free tier limit of 30 MB).

**Acceptance criteria.**

1. A rule matching on sender domain forwards only matching messages.
2. An exclusion rule wins over an inclusion rule of lower priority, and the
   documented priority rules hold.
3. A rule activated at time T forwards a message received after T and does not
   forward a message received before T, including a message downloaded during
   a backfill.
4. A rule that is disabled and re-enabled keeps its original activation
   timestamp and does not forward the archive.
5. Three formats are produced and each is verified to be a valid MIME message
   that opens correctly in a mail client, with attachments preserved where the
   format allows.
6. A message forwarded to two destinations is delivered to both, and a failure
   on one does not cause the other to be delivered twice.
7. A message is not forwarded again on the next synchronisation pass.
8. A forwarding loop through a configured account address is detected and
   stopped.
9. The original message is still present in the archive after forwarding.
10. Historical forwarding is refused unless the operator confirms a preview,
    and the operation is capped, paced at the backfill rate, and can be
    stopped.
11. Forwarding shares the send counter with direct sends: the eleventh message
    in an hour, or the fifty-first in a day, is queued rather than sent,
    whether it is a direct send or a forward.
12. A forwarded message is delivered through the provider, and no external
    relay is required.

**Dependencies.** Milestones 4 and 6.

---

## Milestone 8: Migration and export

Status: not started.

**Goal.** Moving a mailbox elsewhere, and getting the data out entirely.

**Scope.**

- IMAP destination migration with APPEND.
- Folder mapping, date limits, resumability, dry run, verification.
- Continuous migration mode.
- EML and MBOX export, full and partial.
- Backup and restore of metadata, payloads, configuration and queues.

This milestone no longer depends on the protocol servers. Migration reads from
local storage and writes through the MailKit destination client, so it can
start after milestone 4.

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
9. Migration works from the local archive when the protocol servers are not
   running.

**Dependencies.** Milestone 4.

---

## Milestone 9: Management interfaces

Status: not started.

**Goal.** Operate the whole product from a dashboard and from a command line,
over the same services.

**Scope.**

- Blazor dashboard covering overview, accounts, forwarding, migration, logs
  and diagnostics.
- CLI covering the specified command set.
- Shared management API.
- Dashboard authentication, session expiry, rate limiting.
- Sanitised diagnostic export.
- The minimum operator path from milestone 3 is extended here rather than
  introduced.
- The authentication state of every account, the last human login date, the
  inactivity warnings at 150 and 180 days, and the queue depth are visible in
  both surfaces.
- Provider account-protection notices that the bridge cannot see itself are
  surfaced: a login that returns an unexpected page, protection wording or a
  redirect to an account-status page puts the account into `NeedsOperator`
  immediately, before any retry.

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
9. The authentication state of every account is visible in the dashboard and
   the CLI at all times, and the last human login date and the inactivity
   warnings at 150 and 180 days are shown.
10. A login that returns an unexpected page, protection wording or a redirect
    to an account-status page puts the account into `NeedsOperator`
    immediately, before any retry, and the state is visible to the operator.

**Dependencies.** Milestones 3, 4, 6, 7 and 8.

---

## Milestone 10: Hardening and deployment

Status: not started.

**Goal.** Fit to run unattended for years, and close the deferred work.

**Scope.**

- Security review against the specification's list.
- Reliability, soak and performance testing.
- Cross platform validation on Windows x64 and Linux x64.
- Windows Service and systemd packaging, install and uninstall scripts,
  startup, recovery, graceful stop.
- Documentation completion.
- Deferred client interoperability: Outlook desktop, iOS Mail and Outlook
  mobile. Thunderbird is the interop gate in milestone 5; the remaining
  clients are verified here.
- POP3, deferred from milestone 5 to here or to a dedicated later milestone,
  and marked as deferred rather than removed. Its command set is the one in
  ADR-0005: USER, PASS, APOP, STAT, LIST, UIDL, RETR, TOP, DELE, RSET, NOOP,
  QUIT, STLS and CAPA.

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
8. Outlook desktop connects over IMAP and can read, mark read and move a
   message.
9. iOS Mail connects over IMAP and can read, mark read and move a message.
10. Outlook mobile connects over IMAP and can read, mark read and move a
    message.
11. If POP3 is delivered in this milestone, a POP3 client can connect and
    retrieve a message, and the deferred status is cleared in the roadmap and
    the known limitations. Until then it is documented as deferred, not
    removed.

**Dependencies.** Milestones 5 and 9.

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
