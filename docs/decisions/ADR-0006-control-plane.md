# ADR-0006: Control plane, dashboard and CLI over one service

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Partially superseded by:** [ADR-0012](ADR-0012-layering-and-project-graph.md)
  (the project graph and the project reference rules)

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
listener. The dashboard components call the application services in process.
The `/api/v1` endpoints are a thin adapter over the same services and exist
for the CLI and for operator automation. There is no internal HTTP hop between
a page and the data it shows.

### Management API

The same Kestrel listener also exposes the `/api/v1` endpoints. These are a
thin adapter over the same application service layer and exist for two
consumers: the CLI, and any automation the operator writes.

The API is authenticated with a bearer token that the service generates on
first start. The management API binds to loopback only, in every
configuration. The dashboard listener may be exposed to a LAN or VPN, and the
dashboard acts as the operator's proxy. If a future version wants a remote
management API, that is a new decision record with its own threat analysis.

The API is versioned under the path prefix (`/api/v1`), so that the CLI can
detect a version mismatch and refuse clearly rather than misbehave.

### Management token

The CLI obtains the management token in this order of preference:

1. from a file that only the service account can read,
2. from an environment variable,
3. from an operator prompt.

The operator rotates the token, and the old value is invalidated. The token is
never written to a log.

### Dashboard authentication

- A single administrator password per installation. It is stored with the same
  hash as the local protocol credentials: PBKDF2-HMAC-SHA256 with the
  parameters in
  [ADR-0009](ADR-0009-credential-protection.md).
- The session cookie is `HttpOnly`, `Secure` and `SameSite=Strict`.
- CSRF protection on every state changing request.
- Idle expiry and absolute expiry on every session.
- Rate limiting on the authentication endpoint.
- Re-authentication for destructive actions such as removing an account or
  authorising a remote delete.
- No bearer token is ever placed in browser JavaScript, and the management
  token is not the dashboard credential.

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
- An architecture test asserts the ADR-0012 rule: the CLI references `Core`,
  `Application` and `Storage`, the last only for the read only offline path,
  and does not reference `Sync`, `Forwarding`, `Migration`, `Browser`,
  `Providers` or `Service`.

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

**Remote access to the management API.** Rejected. The management API binds
to loopback only. The specification requires the dashboard to be reachable
over a LAN or VPN when explicitly configured, and the dashboard acts as the
operator's proxy. A remote management API would be a second network surface
with its own token handling, and it would have to be decided in a new decision
record with its own threat analysis.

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
- The management API is not reachable from another host. Remote
  administration goes through the dashboard, which is the single remote
  surface to harden.

## Verification

- An architecture test asserts that the CLI project references `Core`,
  `Application` and `Storage`, the last only for the read only offline path,
  and does not reference `Sync`, `Forwarding`, `Migration`, `Browser`,
  `Providers` or `Service`.
- A test asserts that the management API refuses a connection from a
  non-loopback address in every configuration, including when the dashboard
  listener is exposed to a LAN or VPN.
- A test asserts that a mutating CLI command against a stopped service fails
  with a clear message rather than corrupting state.
- A test asserts that a mutating CLI command against a running service is
  performed by the service, visible in the audit log with the operator
  identity.
- A test asserts that the management API rejects an unauthenticated request
  and a request with an invalid token, and that a rotated token invalidates
  the old value.
- A test asserts that the dashboard session cookie is `HttpOnly`, `Secure` and
  `SameSite=Strict`, that a state changing request without a CSRF token is
  rejected, that an expired session is rejected, and that the authentication
  endpoint is rate limited.
- A test asserts that a destructive dashboard action requires
  re-authentication, and that no bearer token appears in the served page
  source.
