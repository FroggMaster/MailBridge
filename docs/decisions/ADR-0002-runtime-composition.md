# ADR-0002: Runtime composition and process topology

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer

## Context

The specification requires MailBridge to run as a continuous background service
on Windows and Linux, expose a local web dashboard, expose IMAP, POP3 and SMTP
servers, and run a synchronization worker per account, plus background workers
for the outgoing queue, forwarding and migration.

The specification also asks that the CLI and the dashboard use the same
underlying application services, that accounts operate independently of one
another, and that a browser or network failure affecting one account does not
affect the others.

Two questions follow from this. First, how many OS processes exist. Second,
how the non HTTP listeners (IMAP, POP3, SMTP) are hosted, since they are not
HTTP and therefore cannot live on a Kestrel endpoint.

The relevant facts:

- The application is a self hosted service for a single administrator, on a
  single machine. There is no horizontal scaling requirement and no cluster.
- The protocol servers must present TLS with a certificate the administrator
  supplies. That is a socket level concern, not an HTTP concern.
- Crash isolation is a requirement, but it is specified per account, not per
  protocol: "an authentication failure, synchronization failure or browser
  crash affecting one account must not prevent other accounts from functioning".
  It is not required that a failure in the IMAP server takes down the SMTP
  server.
- Windows Service and systemd both supervise exactly one process and expose
  one restart policy. Multiple processes multiply the deployment surface.

## Decision

**One OS process hosts everything.** The process is a single .NET Generic Host
that composes the following.

| Component | Hosting mechanism | Listener |
| --- | --- | --- |
| Management dashboard and internal management API | ASP.NET Core Kestrel | Configurable, default `http://127.0.0.1:8080` |
| IMAP server | Own TCP listener hosted as a `BackgroundService` | Default `127.0.0.1:993` (implicit TLS) |
| POP3 server | Own TCP listener hosted as a `BackgroundService` | Default `127.0.0.1:995` (implicit TLS) |
| SMTP submission server | Own TCP listener hosted as a `BackgroundService` | Default `127.0.0.1:587` (STARTTLS), optional `127.0.0.1:465` (implicit TLS) |
| Per account synchronization | One `BackgroundService` per account, registered at runtime | none |
| Outgoing queue, forwarding, migration workers | `BackgroundService` instances with independent `Channel` based queues | none |

The three mail protocol listeners share a common, hand written socket
plumbing layer: accept loop, TLS negotiation via `SslStream`, per connection
session state, read and write timeouts, connection limits and graceful
shutdown. They do not use Kestrel and they do not use HTTP framing.

Each account's synchronization runs in its own `BackgroundService` instance
with its own `CancellationTokenSource`, its own `Channel` for work items and its
own `SemaphoreSlim` guard that prevents overlapping synchronisation passes for
the same account. A failure in one account's worker is caught at that worker's
boundary, logged with the account identifier, and does not fault the host.

The dashboard, the CLI and the internal management API all call the same
application service interfaces. See ADR-0006 for how the CLI reaches a running
service.

### Browser isolation

Browser processes are the one place where a child process is expected. Each
account owns a separate Playwright persistent context with its own user data
directory on disk. Browser processes are children of the service, are tracked,
and are terminated by the host during graceful shutdown and by a watchdog
during crash recovery. The browser layer is the only component that creates
child processes.

## Alternatives considered

**One process per protocol server plus one for the dashboard.** Rejected. It
gives stronger crash isolation, but it triples the deployment artifacts
(service definitions, systemd units, process supervision, upgrade ordering),
requires the protocol servers to reach shared state over an IPC boundary, and
makes "stop the service" mean "stop six things". The specification's isolation
requirements are per account, which the in process design satisfies directly.

**Kestrel for everything, with the mail protocols proxied behind an HTTP
gateway.** Rejected. The mail protocols are not HTTP. A gateway adds a hop,
a TLS termination decision and a protocol smuggling surface for no benefit.

**A sidecar mail server such as Dovecot or Postfix.** Rejected for the
protocol servers. It is a legitimate option for a Unix only deployment and it
is noted in the research documents, but the specification requires a native
Windows Service deployment of the same product with the same configuration
model, and it requires the mail servers to read from the same store and
respect the same per account credentials and flags. A sidecar would make
Windows and Linux two different products.

**Windows Service and systemd supervising the process directly.** Accepted as
the deployment model, which is what this decision implies. Deployment specifics
are covered in milestone 10.

## Consequences

- Crash isolation is provided by worker level error boundaries, not by process
  boundaries. A defect in the IMAP parser can take down the process. This is
  accepted and mitigated by treating protocol input parsing as hostile input
  handling, with fuzz and malformed input tests.
- The mailbox archive, the metadata database and the protocol servers cannot be
  served by separate deployments with independent lifecycles. Any future need
  for that requires a new decision record.
- A single process means a single version of the configuration and a single
  SQLite writer. This simplifies consistency considerably and is the main
  reason a single process was chosen over several.
- The protocol servers must be implemented without an HTTP framework, which is
  a real amount of work. It also means the protocol implementation is
  independent of any third party HTTP dependency.
- Graceful shutdown must be ordered. Incoming connections drain first, then
  in flight work is cancelled, then the browser layer releases its processes.
  The host's `IHostApplicationLifetime` handles the ordering.

## Verification

- `dotnet run` starts the host and binds the dashboard, IMAP, POP3 and SMTP
  listeners; a test asserts each listener accepts a TCP connection.
- Killing a browser process during a synchronisation pass leaves the account
  worker alive and the other accounts untouched. This is covered by the
  recovery test suite.
- `SIGTERM` on Linux and service stop on Windows shut the process down within
  a bounded time with no orphaned `chrome` processes.
