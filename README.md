# MailBridge

MailBridge is a self-hosted, cross-platform webmail bridge. It connects to
webmail providers through headless browser automation, keeps a local archive of
the mailbox, and republishes that archive through embedded IMAP, POP3 and SMTP
servers so ordinary email clients continue to work. It also provides automatic
forwarding and mailbox migration to other providers.

The first supported provider is Mail.com. The architecture is provider
agnostic: a second provider is added by implementing one adapter, without
changing the storage layer, the synchronization engine or the protocol servers.

## Current status

**Milestone 1: Research and Feasibility is in progress. Nothing is implemented
yet.**

| Area | Status |
| --- | --- |
| Dependency evaluation | In progress, see [docs/research/dependency-evaluation.md](docs/research/dependency-evaluation.md) |
| Mail.com investigation | In progress, see [docs/research/mailcom.md](docs/research/mailcom.md) |
| Provider probe harness | In progress, see [docs/research/probe-harness.md](docs/research/probe-harness.md) |
| Architecture and roadmap | In progress, see [docs/architecture/](docs/architecture/) |
| Application code | Not started |

Milestone 1 deliberately produces no shipping features. The specification for
this project is unusually long, and several of its assumptions are testable
claims about a provider. Those claims are being checked before any of the
downstream work is committed to, because a wrong assumption here invalidates
the storage design, the protocol servers and the forwarding model at once.

## Requirements

- .NET SDK 10.0.401 or later in the 10.0.4xx feature band (pinned in
  `global.json`).
- Chromium for the browser automation layer. The Playwright CLI installs it:
  `dotnet run --project src/MailBridge.ProviderProbe -- playwright install chromium`.
- Windows x64 or Linux x64 for deployment. ARM64 is not an initial target.

## Layout

```text
MailBridge/
  MailBridge.sln
  src/                  Application projects (see docs/architecture/overview.md)
    MailBridge.ProviderProbe/  Live provider observation tool (milestone 1 and 2)
  tests/                Unit, integration and provider test projects
  deployment/           Windows service and Linux systemd packaging
  docs/                 Architecture, research, decisions and operations
  scripts/              Developer helper scripts
  Directory.Build.props Shared build settings
  Directory.Packages.props Central package versions
  global.json           SDK pin
```

## Building

```powershell
dotnet restore
dotnet build -c Release
dotnet test
```

## Documentation

Start at [docs/README.md](docs/README.md).

## The provider probe

`src/MailBridge.ProviderProbe` is a standalone tool that drives Chromium
against a webmail provider and records what it actually does, so that the
provider adapter is written against observed behaviour rather than guesses.
It has a self test that runs against a local fake webmail and needs no
account:

```powershell
dotnet run --project src/MailBridge.ProviderProbe -- selftest --out "$env:TEMP\probe-selftest"
```

The live capture procedure against a real account is documented in
[docs/research/probe-harness.md](docs/research/probe-harness.md).

## Licence

To be decided. See the project specification: no licence has been chosen yet,
and no third party code has been committed.
