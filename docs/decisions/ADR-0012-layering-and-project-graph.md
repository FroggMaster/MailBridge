# ADR-0012: Layering and project graph

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Supersedes:** the project graph in
  [ADR-0004](ADR-0004-provider-boundary.md) and the project reference rules in
  [ADR-0006](ADR-0006-control-plane.md)
- **Reason:** the graph described in those records could not compile, and the
  architecture tests contradicted the offline CLI path

## Context

An independent review of the milestone 1 architecture found that the
documented project graph cannot be built, and that two architecture tests
contradict a documented feature. The specific defects:

1. `MailBridge.Dashboard` was documented as referencing
   `MailBridge.Service`, while `MailBridge.Service` references all runtime
   projects in order to host the dashboard. That is a reference cycle.
2. `MailBridge.Core` was required to reference only the base class library
   and `Microsoft.Extensions.*`, while ADR-0007 places a MimeKit based MIME
   builder inside it.
3. `MailBridge.Protocols` was documented as referencing only `Core` and
   `Storage`, but generating `ENVELOPE` and `BODYSTRUCTURE` requires MIME
   parsing.
4. ADR-0006 allows offline CLI commands to read the database, while the
   architecture test asserted that the CLI references only the shared
   contracts and the API client, and that the storage layer is the only
   project permitted to reference `Microsoft.Data.Sqlite`.
5. ADR-0006 says the dashboard calls the application services in process,
   while the architecture overview says the dashboard calls a management
   API.

None of these is a cosmetic problem. A graph with a cycle cannot be built,
and an architecture test that contradicts a required feature either fails
the build or gets deleted, and then the invariant it was protecting is gone.

## Decision

**The application services live in their own project above the engines. The
dashboard is a class library that the service hosts. The project graph is
acyclic and every edge is stated.**

### The graph

```text
MailBridge.Core
    domain model, provider contracts, storage contracts, configuration,
    security primitives, shared MIME builder
    references: BCL, Microsoft.Extensions.*, MimeKit
    ^
    |       |       |       |       |       |       |       |
    |       |       |       |       |       |       |       |
Browser  Storage  Sync  Protocols  Forwarding  Migration
    ^       ^       ^       ^          ^           ^
    |       |       |       |          |           |
    +-------+-------+-------+----------+-----------+
                            |
                   Providers.MailCom  (also -> Browser)
                            ^
                            |
                     MailBridge.Application
              application services, orchestration
                            ^
                            |                    ^
                            |                    |
                     MailBridge.Dashboard   MailBridge.Cli
                   (Razor Class Library)   (also -> Storage, read only)
                            ^                    ^
                            |                    |
                            +-------- MailBridge.Service ------+
                              composition root, workers, hosting
```

### The projects

| Project | References | Responsibility |
| --- | --- | --- |
| `MailBridge.Core` | BCL, `Microsoft.Extensions.*`, MimeKit | Domain model, provider contracts, storage contracts, configuration, security primitives, the shared MIME builder |
| `MailBridge.Application` | Core, Storage, Sync, Protocols, Forwarding, Migration | The application service layer. Every business rule that is not provider specific or protocol specific lives here |
| `MailBridge.Browser` | Core | Chromium lifecycle, isolated persistent profiles, crash recovery, engine abstraction, diagnostics |
| `MailBridge.Providers.MailCom` | Core, Browser, MailKit | The mail.com adapter: browser transport and official IMAP and SMTP transport |
| `MailBridge.Storage` | Core | SQLite metadata store, raw message payload store, migrations, integrity verification |
| `MailBridge.Sync` | Core | The synchronisation engine: cursors, ingest states, conflict resolution, tombstones |
| `MailBridge.Protocols` | Core, Storage | The IMAP, POP3 and SMTP servers, the shared socket and TLS plumbing, the mailbox change bus |
| `MailBridge.Forwarding` | Core, Storage, MimeKit, MailKit | Rule evaluation, format rendering, delivery to the provider or an external relay, loop detection |
| `MailBridge.Migration` | Core, Storage, MailKit | The IMAP destination client, append based copy, resumable jobs, continuous mode |
| `MailBridge.Dashboard` | Core, Application | A Razor Class Library. The Blazor components and the management API endpoints, as thin adapters over the application services |
| `MailBridge.Cli` | Core, Application, Storage | Argument parsing, output formatting, exit codes, and the read only offline query path |
| `MailBridge.Service` | everything above | The Generic Host, the worker services, dependency injection composition root, Kestrel hosting |

### The rules that were contradictory, resolved

**MimeKit is permitted in `MailBridge.Core`.** The MIME builder is a domain
concern: a message is a MIME document, and three projects need MIME
behaviour that must agree exactly, namely the provider that reconstructs
messages, the storage layer that stores them, and the protocol servers that
serve them. One implementation in one place is the point. The constraint in
ADR-0004 becomes "Core references no other MailBridge project", which is the
constraint that actually protects the boundary.

**The dashboard is a class library, and the service hosts it.**
`MailBridge.Dashboard` references `Core` and `Application`. `MailBridge.Service`
references `MailBridge.Dashboard` and adds it to the host. There is no cycle.

**The dashboard calls the application services in process.** The management
API endpoints in the dashboard project are a thin adapter over the same
services, and they exist for the CLI and for operator automation. The
dashboard's own components call the services directly. There is no internal
HTTP hop between a page and the data it shows.

**The CLI may reference `Storage`, for the offline read only path.** The
architecture invariant is not "the CLI touches no project". It is:

> The CLI contains no business rules. It references `Core` for contracts,
> `Application` for the online path, and `Storage` only to open the database
> in read only mode for the offline allow list. It must not reference
> `Sync`, `Forwarding`, `Migration`, `Browser`, `Providers` or `Service`.

The read only path is a genuine requirement: a restore, a configuration
check and an archive export must work when the service is not running, and
reimplementing the queries in the CLI would duplicate the SQL and the
mapping, which is exactly what the single-writer design forbids.

**Only `Storage` references `Microsoft.Data.Sqlite`.** The CLI reaches the
database through `Storage`, so the invariant holds.

### The application service layer

| Service | Responsibility |
| --- | --- |
| `AccountService` | Accounts, enable, disable, pause, resume, authentication state |
| `SynchronisationService` | Trigger and observe a synchronisation pass |
| `ArchiveService` | Queries over the stored archive, exports, integrity checks |
| `QueueService` | The outgoing queue, retry, cancellation, inspection |
| `ForwardingService` | Rules, destinations, delivery state, history |
| `MigrationService` | Migration jobs, progress, verification |
| `DiagnosticService` | Metrics, health, sanitised exports, log access |

The dashboard and the management API are the only consumers of these
services other than the workers, and the workers use the same instances.

## Alternatives considered

**Keep the dashboard inside the service project.** Rejected. It puts UI code
in the composition root, and the UI is the part most likely to change.

**Let the dashboard reference the service project.** Rejected. That is the
cycle.

**Put the application services in `MailBridge.Core`.** Rejected. The
application services orchestrate the storage, synchronisation, forwarding and
migration engines. If they lived in Core, Core would reference those
engines, and those engines reference Core. The cycle comes back.

**Put the application services in `MailBridge.Service`.** Rejected. The
dashboard would then have to reference the service project to reach them,
which is the cycle again.

**Drop the offline CLI path so the CLI never references the database.**
Rejected. A restore, an export and a configuration validation have to work
when the service is down. That is the moment an operator most needs the
tool.

**Give the CLI its own copy of the read only SQL.** Rejected. Two copies of
the same queries drift, and the offline view would eventually disagree with
the online one.

## Consequences

- The solution builds. Every edge in the graph points one way.
- The architecture tests are now expressible and meaningful:
  - `Core` references no other MailBridge project.
  - `Application` references no provider implementation.
  - `Protocols`, `Forwarding` and `Migration` reference no provider
    implementation.
  - Only `Service` references `Providers.MailCom`.
  - Only `Storage` references `Microsoft.Data.Sqlite`.
  - `Cli` references none of `Sync`, `Forwarding`, `Migration`, `Browser`,
    `Providers` or `Service`.
- There is one more project than before, and it holds the layer that was
  previously implicit. That layer is where the business rules were going to
  end up anyway.
- MimeKit is in the core dependency set. That is a deliberate widening of
  the boundary, made because three projects need identical MIME behaviour.
- The offline CLI path is a documented, bounded exception rather than a
  contradiction between a decision and a test.

## Verification

- The solution builds with the documented references and no cycle.
- The architecture tests assert every rule listed above, as a project
  reference check at build time.
- A test asserts that the CLI's offline commands produce the same archive
  query results as the equivalent online command.
