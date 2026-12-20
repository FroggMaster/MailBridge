# Architecture overview

Status: **Milestone 1, working design.** This document describes the intended
architecture. Nothing described here is implemented yet unless a milestone
document says otherwise.

Decisions that are binding live in [../decisions/](../decisions/). This
document explains how the pieces fit together; the decision records explain
why.

## 1. System context

```text
                     operator
                        |
        +---------------+---------------+
        |                               |
   dashboard (HTTP)              CLI (HTTP or in process)
   127.0.0.1:8080                 127.0.0.1:8080
        |                               |
        +---------------+---------------+
                        |
                  MailBridge.Service
             (single .NET Generic Host process)
                        |
     +--------+---------+---------+---------+---------+
     |                  |                   |         |
  IMAP :993         POP3 :995          SMTP :587   Workers
  (raw TCP+TLS)     (raw TCP+TLS)      (raw TCP+TLS)  |
     |                  |                   |         |
     +------------------+-------------------+         |
                        |                             |
                MailBridge.Application               |
                (application services)               |
                        |                             |
                        +-------> MailBridge.Core <---+
                                         ^
                   +---------+-----------+-----------+
                   |         |           |           |
                Storage   Sync       Protocols  Forwarding
             (SQLite+EML) (engine)   (IMAP/POP3/  (rules and
                   |         |        SMTP)       delivery)
                   |         |           |           |
                   |         |           +-----+-----+
                   |         |                 |
                   |         |           MailBridge.Migration
                   |         |                 |
                   +---------+---------+---------+
                             |
                      MailBridge.Browser
                             |
                      Providers.MailCom
                             |
                        mail.com webmail
```

Email clients (Thunderbird, Outlook, iOS Mail) speak IMAP, POP3 and SMTP to
the local protocol servers. The dashboard and CLI are administration surfaces.
Only the protocol servers and the dashboard open network sockets, and all of
them bind to loopback by default.

## 2. Projects

The specification proposed fifteen projects. They are consolidated to twelve,
because two of the proposed splits create dependency problems and one adds a
project that cannot exist standalone. The consolidation is recorded in
[ADR-0004](../decisions/ADR-0004-provider-boundary.md) and the authoritative
graph, which an independent review found had to be corrected before it could
compile, is in
[ADR-0012](../decisions/ADR-0012-layering-and-project-graph.md).

| Project | Responsibility | References |
| --- | --- | --- |
| `MailBridge.Core` | Domain model, provider contracts, storage contracts, configuration, logging format, security primitives, shared MIME builder | BCL, `Microsoft.Extensions.*`, MimeKit |
| `MailBridge.Application` | The application service layer: every business rule that is not provider specific or protocol specific | Core, Storage, Sync, Protocols, Forwarding, Migration |
| `MailBridge.Browser` | Browser assisted authentication and session renewal: Chromium lifecycle, isolated persistent profiles, crash detection and recovery, concurrency limiting, pluggable browser engine, diagnostics | Core, Playwright |
| `MailBridge.Providers.MailCom` | Mail.com adapter: HTTP JSON web transport against the provider's API with browser assisted login, official IMAP and SMTP transport, session validation, message reconstruction | Core, Browser, MailKit |
| `MailBridge.Storage` | SQLite metadata store, raw EML payload store, migrations, integrity verification, search index, blob housekeeping | Core, `Microsoft.Data.Sqlite` |
| `MailBridge.Sync` | Per account synchronisation engine, cursors, ingest states, conflict resolution, tombstones | Core |
| `MailBridge.Protocols` | IMAP, POP3 and SMTP servers, shared socket and TLS plumbing, local credential authentication, the per-folder change bus | Core, Storage |
| `MailBridge.Forwarding` | Rule engine, matching, format rendering, delivery to provider or external relay, loop detection | Core, Storage, MimeKit, MailKit |
| `MailBridge.Migration` | IMAP destination client, append based copy, resumable jobs, continuous mode | Core, Storage, MailKit |
| `MailBridge.Service` | Generic Host, worker services, dependency injection composition root, Kestrel hosting | all of the above |
| `MailBridge.Dashboard` | A Razor Class Library: the Blazor components and the management API endpoints, both thin adapters over the application services | Core, Application |
| `MailBridge.Cli` | Administration command line, and the read only offline query path | Core, Application, Storage |

The dashboard is a class library that the service hosts, not a project that
references the service, because that would be a cycle. The CLI may reference
the storage layer for its read only offline path, because a restore, an
export and a configuration check have to work when the service is down.

Test projects: `MailBridge.UnitTests`, `MailBridge.IntegrationTests`,
`MailBridge.ProviderTests`.

### Why `MailBridge.Security` was not kept as a project

Credential protection, redaction, path validation, MIME hardening and header
generation are small, cohesive concerns that are used by nearly every other
project. As a separate project they would need to be referenced everywhere
and would form a hub. As a namespace inside `MailBridge.Core` they stay
visible and testable without becoming a dependency magnet.

### Why the three protocol projects were merged

`Protocols.IMAP`, `Protocols.POP3` and `Protocols.SMTP` share accept loops, TLS
negotiation, connection limits, local credential validation, session timeouts
and graceful drain. Splitting them means either duplicating that plumbing
three times or inventing a shared project that they all depend on, which
returns to the same consolidation problem. They are now one project with three
namespaced areas plus a shared plumbing area. The protocol specific code is
still isolated by folder and by namespace.

### The protocol servers are implemented in house

The dependency evaluation found no mature, permissively licensed embedded
IMAP server for modern .NET and no usable POP3 server at all, so the three
protocol servers are implemented in this project rather than taken from a
library. The reasoning, the alternatives and the retained fallback are in
[ADR-0005](../decisions/ADR-0005-embedded-protocol-servers.md).

### Dependency set

The evaluated and recommended package set, with licences, versions,
maintenance evidence and verdicts, is in
[research/dependency-evaluation.md](../research/dependency-evaluation.md).
The short version:

| Purpose | Package | Version | Licence |
| --- | --- | --- | --- |
| MIME parsing and the IMAP and SMTP clients | MailKit, MimeKit | 5.1.1 | MIT |
| Browser automation | Microsoft.Playwright | 1.66.1 | MIT |
| Metadata store | Microsoft.Data.Sqlite | 10.0.16 | MIT |
| Host and service lifetimes | Microsoft.Extensions.Hosting, .WindowsServices, .Systemd | 10.0.16 | MIT |
| Secret protection | System.Security.Cryptography.ProtectedData, Microsoft.AspNetCore.DataProtection | 10.0.16 | MIT |
| CLI parsing | System.CommandLine | 2.0.16 | MIT |
| Structured logging | Serilog and its hosting, configuration, console and file sinks | 4.4.2 / 10.x | Apache-2.0 |
| Tests | xunit.v3, Microsoft.NET.Test.Sdk, Microsoft.Playwright.Xunit.v3 | 4.0.4 / 18.13.0 / 1.66.1 | Apache-2.0 / MIT |

No embedded mail protocol server is in that list, for the reason above.

## 3. Core concepts

### Account

An account is the unit of isolation. It owns an identifier, provider
configuration, an isolated browser profile directory, local protocol
credentials, synchronisation settings, folder mappings, forwarding rules,
migration settings, its own slice of the payload store, and its own queues.
Everything keyed by account. No shared mutable state between accounts.

### Provider

A provider adapter implements a set of capability interfaces (see
[ADR-0004](../decisions/ADR-0004-provider-boundary.md)). One instance per
account. The core never knows which provider it is talking to, only which
capabilities it declares.

### Transport

A provider may reach the same mailbox through more than one route. For
mail.com, the official IMAP and SMTP servers serve original MIME but exist
only on a paid tier, while the web route works for every account and serves
reconstructed messages.

The web route was originally designed as a DOM scraper driving a browser
through the webmail application. The authenticated live capture showed that
the webmail is a thin single page application over the provider's own JSON
API. The web transport is therefore an HTTP JSON client with a bearer token,
and the browser is used only for authentication and session renewal. The
decision is in [ADR-0013](../decisions/ADR-0013-browser-role.md).

A transport therefore declares its own capabilities and its own fidelity, and
the core asks the provider for its active transport before asking it what it
can do. Fidelity is recorded per stored message, so an archive that contains
both original and reconstructed messages stays honest. See
[ADR-0007](../decisions/ADR-0007-transport-fidelity.md).

| Provider | Transports | Fidelity |
| --- | --- | --- |
| Mail.com | web transport: HTTP JSON client with browser assisted login | `Reconstructed` |
| Mail.com | official IMAP and SMTP, where the account has them | `OriginalMime` |

### Message identity

The identity is local. Provider identifiers are lookup keys, not identity.

| Identifier | Origin | Stability | Used for |
| --- | --- | --- | --- |
| Local message id | MailBridge | permanent | storage path, cross references, the logical message |
| Local UID | MailBridge | permanent per folder | IMAP and POP3 identifiers, assigned in one transaction that advances `uidnext` |
| Provider key | provider | transport scoped, may change on a move | synchronisation lookup only |

The `Message-ID` MIME header is stored and indexed but is never an identity
key, because it can be absent and can collide. A provider identifier is
never an identity key either, because IMAP UIDs are per folder and change on
a move, and the web transport's message identifier is folder scoped. The full
model is in [ADR-0003](../decisions/ADR-0003-storage-split.md) and
[ADR-0007](../decisions/ADR-0007-transport-fidelity.md).

### Local deletion and remote deletion

Separate concepts with separate representations:

| Concept | Representation | Default |
| --- | --- | --- |
| Local deletion | tombstone in `message_folder_state` | user action, hides from protocol servers |
| Remote deletion | explicit provider call | never automatic, requires authorisation |
| Remote move | membership row update | normal provider capability |
| Move to provider trash | provider move to the trash folder | never automatic |
| Local only folder | folder row with no provider binding | supported |

## 4. Runtime composition

One process. See [ADR-0002](../decisions/ADR-0002-runtime-composition.md) for
the decision and its alternatives.

The host starts in this order:

1. Configuration load and validation. Invalid configuration is a startup
   failure with an actionable message, never a silent fallback.
2. Logging initialisation, so that configuration errors are logged.
3. SQLite open, migrations applied, integrity check on startup.
4. Provider registry built, provider descriptors validated.
5. Browser manager started, but no browser launched. A browser is launched
   only when a session has to be established or renewed, and is closed once
   it has produced a token.
6. Protocol listeners bound.
7. Dashboard bound.
8. Per account workers started for enabled accounts.
9. Global workers started: outgoing queue, forwarding, migration.

Shutdown reverses this: drain protocol connections, stop accepting new work,
cancel workers with a bounded grace period, release browsers, close the
database.

## 5. Data flows

### Synchronisation

```text
timer or manual trigger
  -> per account semaphore (no overlap)
  -> provider.validateSession()
      -> no token, or token expired and not refreshable:
           browser layer establishes a session and produces a bearer token
             -> if the second factor is required, account waits for the operator
             -> browser closes once the token is in hand
      -> if the session is gone: provider.authentication.required event, worker idles
  -> for each folder in sync scope:
       provider.listFolders / listMessages(cursor)   HTTP GET/POST with bearer token
         -> new messages:  provider.getMessage() -> raw bytes   HTTP with bearer token
              -> storage.writeBlob(hash) -> atomic
              -> storage.upsertMessage() -> transaction
         -> existing messages: compare provider flags and read state
              -> storage.updateFolderState()
  -> storage.commitCursor()
```

Folder listing, message listing and message retrieval on the web transport are
HTTP requests against the provider's API with the bearer token. No browser is
involved in those calls, and none is kept running between them; the browser
is launched only to establish or renew the session.

A cursor never advances past a message that is not complete. Each message
carries an ingest state, so an interrupted download resumes at the attachment
that failed rather than restarting the message, and an incomplete message is
never mistaken for a synchronised one. Blob writes are idempotent and message
rows are keyed on the local identity, so a partial pass is safe to repeat.

### Submission

```text
SMTP session -> authenticate local account -> parse MIME
  -> validate sender is an authorised identity of that account
  -> validate the message against the transport's feature set, and reject an
     unsupported feature at DATA time rather than accepting and failing later
  -> apply the send caps; a message over a cap is queued, not dropped
  -> persist to outgoing_queue (state: Pending) -> commit
  -> respond 250 to the client      (acceptance, not delivery)
  -> queue worker picks up
       -> provider.submit(message)
            -> success: state Submitted, reconcile against provider sent folder
            -> auth error: state AuthenticationRequired
            -> uncertain (network died mid submit): state SubmissionUncertain
            -> permanent failure: state PermanentlyFailed, notify
```

On the web transport, submission is an HTTP call against the provider's API
with the bearer token, on the same transport as retrieval and with no browser
involved. The send flow's request shape is one of the items the next live
capture has to answer.

The SMTP client receives a success response only once the message is durably
in the queue. Provider acceptance is recorded separately and is never reported
as delivery to the recipient.

An uncertain submission is never retried automatically. Where the transport
cannot preserve an identifier that survives the round trip, the guarantee is
at most once, with the message left for the operator to resolve, because
sending it twice is worse than asking.

### Forwarding

```text
after a message is stored, and only if it was received after the rule's
activation watermark
  -> for each enabled rule, in priority order:
       match against sender, domain, recipient, subject, headers, folder,
       attachments, size, date
       -> if matched, and not already delivered for (message, rule, destination):
            -> render in the configured format
            -> persist to forwarding_deliveries (state Pending)
  -> delivery worker:
       -> apply the shared send caps with direct sends
       -> provider submit, or external SMTP relay
       -> record outcome per destination independently
```

Forwarding applies to messages received after a rule was activated, never to
the historical archive. Forwarding the archive is a separate operation with a
preview, a hard cap and a stop control.

Loop detection does not rely on a single header surviving the transport. It
combines the configured account addresses, the recipient set, the
`Message-ID` where the transport preserves it, and a token that is placed in
a part the transport is known to keep.

### Migration

```text
migration job (account, destination, scope)
  -> source: read from local storage (not from the provider)
  -> destination: MailKit IMAP client, APPEND with INTERNALDATE
  -> record per message progress so the job is resumable
  -> verification pass compares counts and content hashes
```

Migration reads from the local archive, so it can migrate messages that the
provider has already discarded, and it never deletes from the source.

## 6. Cross cutting concerns

### Configuration

JSON file plus a SQLite backed runtime store for values that change while
running. Sections: `Application`, `Storage`, `Database`, `Browser`,
`Synchronization`, `IMAP`, `POP3`, `SMTP`, `Dashboard`, `Forwarding`,
`Migration`, `Security`, `Logging`. Configuration is bound to strongly typed
options objects and validated at startup.

### Logging

Single structured pipeline, `Microsoft.Extensions.Logging`, with a custom
console formatter producing the specified line format:

```text
yyyy-MM-dd HH:mm:ss.fff [PID:TID] [LEVEL] [Category] Message
```

File sink with rotation and retention. Sensitive values are redacted by the
logging pipeline itself, not by each call site.

### Security

See the security section of the specification. The architectural points are:
local protocol credentials are independent of provider credentials and are
stored as a salted hash; recoverable provider secrets and SMTP relay secrets
are encrypted at rest with a key that is itself protected by the operating
system where possible; browser profiles are treated as credentials; all
listeners bind to loopback unless explicitly configured otherwise.

### Metrics

An in process metrics collector exposed through the management API and the CLI:
synchronisation duration, messages retrieved, bytes downloaded, queue depth,
forwarding throughput, migration throughput, browser resource usage, error and
retry counts, last successful operation per account.

## 7. What the architecture deliberately does not do

- It does not implement a general purpose mail server. Only the subset of
  IMAP, POP3 and SMTP that ordinary clients need is in scope, and only
  capabilities that are implemented are advertised.
- It does not delete provider messages automatically.
- It does not solve CAPTCHA or MFA. Those are completed by a human in a headed
  browser, or the account waits.
- It does not share browser profiles or cookies between accounts.
- It does not attempt to circumvent provider quotas, rate limits or account
  protections.
