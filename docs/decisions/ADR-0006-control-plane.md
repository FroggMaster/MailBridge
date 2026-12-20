# ADR-0006: Control plane, dashboard and CLI over one service

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer

## Context

The specification requires a Blazor dashboard and a command line interface,
and it requires that "the CLI and dashboard must use the same underlying
application services" and that the CLI must "avoid duplicating business
logic". It also requires the CLI to work in "headless environments" and for
"non-interactive administration".

That creates a question about where the management entry points sit relative
to the running service. There are three plausible arrangements.

There is also a related question about what happens when the service is not
running. Some administrative tasks are naturally offline: restoring a backup,
exporting an archive, validating a configuration file, checking a version.
If the CLI can only talk to a running service, those tasks need a separate
mechanism or they become impossible.

The constraints that matter:

- The mailbox archive and the outgoing queue must have a single writer, or
  two processes will race on queue state and on migration progress.
- The dashboard is a Blazor application. Whether it is Blazor Server or an
  interactive server component, its code runs in the service process.
- The CLI is a separate executable that may run at any time.
- A network control surface is an attack surface, even on loopback.

## Decision

**The service owns all mutations. The dashboard calls the application services
in process. The CLI calls a management API on the service over loopback.
Offline administrative commands are a small, explicitly enumerated set that
require the service to be stopped.**

### Application service layer

One layer of application services, for example `AccountService`,
`SynchronisationService`, `QueueService`, `ForwardingService`,
`MigrationService`, `ExportService`, `DiagnosticService`. These are ordinary
classes registered in the dependency injection container. They contain the
business logic and know nothing about HTTP, Blazor or command lines.

### Dashboard

The dashboard is a Blazor application hosted by the service's Kestrel
listener. Its components and the API endpoints behind them are thin adapters
that call the application service layer directly. There is no internal HTTP
hop for the dashboard.

### Management API

The same Kestrel listener also exposes `/api/*` endpoints. These are a thin
adapter over the same application service layer and exist for two consumers:
the CLI, and any automation the operator writes.

The API is authenticated with a bearer token that the service generates on
first start and writes to a file readable only by the service account. It is
accepted only from loopback. The listener binds to loopback by default; if an
operator explicitly binds it to a routable interface, the API endpoints
require TLS and the token.

The API is versioned under the path prefix (`/api/v1`), so that the CLI can
detect a version mismatch and refuse clearly rather than misbehave.

### CLI modes

The CLI determines the mode at startup.

| Mode | Condition | Behaviour |
| --- | --- | --- |
| Connected | the service answers its health endpoint on the configured loopback address | every command is dispatched through the management API |
| Offline | the service is not running | only commands on the offline allow list run, and they open the database read only |

**Offline allow list.** `version`, `help`, `config validate`, `accounts list`,
`accounts show`, `queue list`, `queue show`, `logs tail` (read only file
access), `export` (read only archive access), `diagnostics` (read only).

**Service must be stopped.** `restore`, `database migrate`, `database
integrity check --repair`, and any future destructive maintenance command.
These take an exclusive lock on the database and fail with an explicit
message if the service is running.

**Online only.** `accounts add`, `accounts remove`, `accounts enable`,
`accounts disable`, `accounts authenticate`, `accounts validate`, `sync`,
`forwarding test`, `queue retry`, `queue cancel`, `migration start`,
`migration pause`, `migration resume`, `migration cancel`, `backup`.

### Rules that keep business logic in one place

- Application services are the only place where a business rule is
  implemented.
- Both the dashboard and the API call application services. Neither
  implements a rule itself.
- The CLI contains argument parsing, output formatting and exit code mapping.
  It contains no rules.
- An architecture test asserts that the CLI project references only the
  shared contract assembly and the API client, not the storage, sync,
  forwarding or migration implementations.

## Alternatives considered

**The CLI always runs in process against the database, even while the service
is running.** Rejected. Two processes writing the same SQLite database is
safe at the file level thanks to WAL, but it is not safe at the semantic
level: two processes could both claim the same outgoing queue item, or both
start a migration for the same account. Solving that properly means building
a lease protocol, which is more complex than an API.

**The CLI writes command files into a spool directory for the service to
execute.** Rejected. It gives single writer semantics, but it is awkward to
report results, hard to cancel, and turns every command into an asynchronous
job. It also makes interactive commands such as `accounts authenticate` very
awkward.

**A separate management API on its own port.** Rejected. One loopback
listener is a smaller attack surface and one configuration item. The API is
distinguished by path, not by socket.

**No management API, dashboard and CLI both in process, CLI used only when
the service is stopped.** Rejected. It makes the CLI useless for the routine
operational tasks it exists for, such as triggering a synchronisation or
retrying a queued message, while the service is running.

**Remote access to the management API.** Not decided here. The specification
requires the dashboard to be reachable over a LAN or VPN when explicitly
configured. Whether the management API is exposed remotely alongside it is an
open question, and the default is that it is not: see the security
documentation. The recommendation is to expose only the dashboard remotely and
keep the API loopback only, with the dashboard acting as the privileged
proxy for the operator.

## Consequences

- One writer. The service is the only process that mutates state.
- The CLI is a thin client, which means it is easy to write, easy to test and
  impossible to get out of step with the service.
- Offline administration is possible for the safe subset, which matters for
  disaster recovery, when the service cannot start.
- A management API must be maintained, versioned, authenticated and hardened.
  That is a real cost, and it is the price of a safe single writer model.
- The CLI depends on the service for most of its value. If the service is
  down, the CLI is limited. This is stated in the CLI help text.
- The offline read only path duplicates a small amount of data access code
  outside the application services. It is constrained to read only queries
  and is explicitly enumerated, so the duplication is bounded and visible.

## Verification

- An architecture test asserts that the CLI project does not reference the
  storage, sync, forwarding or migration projects.
- A test asserts that a mutating CLI command against a stopped service fails
  with a clear message rather than corrupting state.
- A test asserts that a mutating CLI command against a running service is
  performed by the service, visible in the audit log with the operator
  identity.
- A test asserts that the management API rejects an unauthenticated request
  and a request with an invalid token.
