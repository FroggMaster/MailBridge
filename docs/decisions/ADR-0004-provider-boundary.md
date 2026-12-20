# ADR-0004: Provider abstraction boundary

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Partially superseded by:** [ADR-0007](ADR-0007-transport-fidelity.md)
  (capability discovery is now per transport) and
  [ADR-0012](ADR-0012-layering-and-project-graph.md) (the project graph and
  the `Core` dependency rule)

## Context

The specification requires that MailBridge support multiple webmail providers
without modifying the core application:

- "The core application must not depend directly on Mail.com-specific
  functionality."
- "Provider-specific selectors, response parsing and request handling must
  remain isolated from the core application."
- "Adding another provider should not require rewriting the synchronization
  engine, storage system or protocol servers."
- "Implement capability discovery so that the application can identify which
  operations are supported by each provider."
- "Unsupported operations must be clearly communicated rather than silently
  ignored."

The specification proposes a separate `MailBridge.Providers.Abstractions`
project. That proposal creates a dependency problem that has to be resolved
before the boundary can be drawn.

## The dependency problem

The synchronisation engine needs to call provider operations. The provider
contracts need domain types such as `Message`, `Folder` and
`MessageSubmission`. If the domain types live in `MailBridge.Core` and the
contracts live in a separate abstractions project, then:

- `Providers.Abstractions` depends on `Core` (it needs the domain types), and
- `Core` depends on `Providers.Abstractions` (the sync engine needs the
  contracts).

That is a cycle, and it is the usual reason a solution ends up with a
`Core.Abstractions` and a `Core` and a `Core.Implementations` trio, which is
more ceremony than this project needs.

## Decision

**The provider contracts live in `MailBridge.Core` together with the domain
model.** There is no separate abstractions project.

### Dependency direction

The project graph and every project reference rule are defined by
[ADR-0012](ADR-0012-layering-and-project-graph.md), which supersedes the sketch
previously drawn here. The invariant this record keeps is the one that
protects the boundary: `MailBridge.Core` references no other MailBridge
project.

`MailBridge.Core` references nothing provider specific. It references no
browser automation library and no database library. Its external dependencies
are only the .NET base class library, `Microsoft.Extensions.*` for logging,
options and dependency injection, and MimeKit. MimeKit is permitted in the
core because the shared MIME builder is a domain concern; ADR-0012 records
that decision and its reason.

Concrete providers reference `MailBridge.Core` and whatever else they need
(for example the browser automation library). Nothing references a concrete
provider except the composition root in `MailBridge.Service`.

### The contract set

`MailBridge.Core` defines a set of small interfaces, one per capability, plus
a descriptor. A provider implements only the capabilities it supports.

| Interface | Capability |
| --- | --- |
| `IProviderDescriptor` | Identity, display name, configuration schema, supported capabilities |
| `IProviderAuthentication` | Authenticate, validate session, renew session, report authentication state |
| `IProviderSessionHealth` | Probe whether the session is still usable |
| `IFolderProvider` | List folders, create folder |
| `IMessageLister` | List messages in a folder with pagination and a cursor |
| `IMessageReader` | Read the raw MIME bytes of a message, read attachments |
| `IMessageStateWriter` | Set read state, set flagged state |
| `IMessageOrganiser` | Move a message, delete a message on the provider |
| `IDraftProvider` | List, save and delete drafts |
| `ISentMessageProvider` | List sent messages for reconciliation |
| `IMessageSubmitter` | Submit a message to the provider |
| `IProviderHealthProbe` | Report provider side health and rate limit state |

### Capability discovery

`IProviderDescriptor.Capabilities` returns a `ProviderCapabilities` value that
lists every capability the provider supports. The core application queries it
and adapts:

- A capability that a provider does not implement is reported as
  unsupported. The synchronisation engine disables the corresponding action
  and the dashboard and CLI show it as unsupported, with the reason.
- No core code path assumes a capability exists. A caller that requires a
  capability checks for it and receives `ProviderCapabilityException` with the
  missing capability named, rather than a `NotImplementedException` from
  somewhere deep in the stack.
- Capabilities are declared, not discovered by trial. A provider that can
  create folders says so.

The flat capability set described in this section is superseded by
[ADR-0007](ADR-0007-transport-fidelity.md). Capabilities belong to a transport,
not to a provider, and the core asks the active transport for the capability it
needs. Unsupported operations are still reported by name; they now also name
the transport that lacks them.

### Provider instances

One provider instance per account. The provider receives an
`AccountContext` carrying the account identifier, the account's isolated
browser profile directory, the account's configuration and a logger, and
nothing else. It never reaches into global state, never shares a browser
profile with another account, and never writes to the database. Writing to the
database is the storage layer's job, and the provider returns domain objects
instead.

### Where browser automation sits

Browser automation is an implementation detail of the provider, not a
dependency of the core. `MailBridge.Browser` is a general purpose session
manager that knows about profiles, crash recovery, concurrency limits and
lifecycle. A provider that does not need a browser does not reference it. This
keeps the boundary honest: the contract is "this provider can list folders",
not "this provider drives Chromium".

## Alternatives considered

**A separate `MailBridge.Providers.Abstractions` project.** Rejected because of
the cycle described above, and because an abstractions project that must
reference the core for its types is not an abstraction boundary, it is a
folder. The equivalent separation is achieved with namespaces and folders
inside `MailBridge.Core`, which keeps the dependency direction acyclic with
fewer moving parts.

**One large `IMailProvider` interface with every member.** Rejected. A
provider that cannot send messages would still have to implement `Send`, and
the interface would grow a member for every new feature. The split into
capability interfaces means an unsupported operation is a missing interface,
which is exactly what capability discovery needs.

**Runtime probing of capabilities, for example calling send and catching an
error.** Rejected. Probing mutates state, which is unacceptable for send and
move. Capabilities are declared.

**A plugin loading mechanism, with providers discovered from assemblies at
runtime.** Deferred. It adds deployment complexity and a versioning surface.
A plain compile time reference plus a factory registry is sufficient for the
first set of providers. The contract shape is compatible with later moving to
dynamic loading.

## Consequences

- A second provider is a new project implementing the capability interfaces, a
  configuration section, and one line in the provider registry. Nothing in the
  synchronisation engine, the storage layer or the protocol servers changes.
- `MailBridge.Core` has a small dependency footprint, which keeps it fast to
  build and easy to test.
- The capability set is the vocabulary of the product. Adding a capability
  means adding an interface and deciding which providers implement it, which
  is a deliberate act rather than an accident.
- There is no compile time guarantee that a provider implements everything it
  declares. The provider registry validates the descriptor at startup and
  fails fast on a mismatch.
- Because a provider cannot write to the database, capabilities that need to
  record state do so by returning it to the core, which keeps all persistence
  decisions in one layer.

## Verification

- A test provider implementing only a subset of capabilities is registered and
  the core reports the unsupported operations rather than throwing at the call
  site.
- An architecture test asserts the ADR-0012 rule: `MailBridge.Core` references
  no other MailBridge project, and its external dependencies are only the base
  class library, `Microsoft.Extensions.*` and MimeKit.
- An architecture test asserts that no project except the composition root
  references `MailBridge.Providers.MailCom`.
