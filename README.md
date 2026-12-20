# MailBridge

MailBridge is a self-hosted, cross-platform webmail bridge. It connects to
webmail providers through headless browser automation, keeps a local archive of
the mailbox, and republishes that archive through embedded IMAP, POP3 and SMTP
servers so ordinary email clients continue to work. It also provides automatic
forwarding and mailbox migration to other providers.

The first supported provider is Mail.com. The architecture is provider
agnostic: a second provider is added by implementing one adapter, without
changing the storage layer, the synchronization engine or the protocol servers.

## Terms of service note

mail.com restricts automated access to its webmail service, and its official
IMAP, POP3 and SMTP access is a paid Premium feature that free accounts do not
have. MailBridge's web transport is used for the operator's own account, and
the operator accepts the provider's terms risk for that account. A provider's
terms can change at any time, so this position is re-reviewed at each release.
The full posture is in
[docs/decisions/ADR-0008-compliance-posture.md](docs/decisions/ADR-0008-compliance-posture.md).

## Current status

**Milestone 1: Research and Feasibility is complete, with the live capture
gate outstanding. Application code has not started except for the provider
probe tool.**

| Area | Status |
| --- | --- |
| Dependency evaluation | Complete, see [docs/research/dependency-evaluation.md](docs/research/dependency-evaluation.md) |
| Mail.com investigation | Complete, see [docs/research/mailcom.md](docs/research/mailcom.md) |
| Browser detection research | Complete, see [docs/research/browser-detection.md](docs/research/browser-detection.md) |
| Provider probe harness | Complete, see [docs/research/probe-harness.md](docs/research/probe-harness.md) |
| Architecture and roadmap | Complete for milestone 1, see [docs/architecture/](docs/architecture/) |
| Application code | Not started, except the probe tool (`src/MailBridge.ProviderProbe`) |

Milestone 1 deliberately produced no shipping features. The specification for
this project is unusually long, and several of its assumptions were testable
claims about a provider. Those claims were checked before any of the
downstream work was committed to, because a wrong assumption there would
invalidate the storage design, the protocol servers and the forwarding model
at once. The live capture against the maintainer's own account is the
remaining gate before milestone 2 closes.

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
and no third party source code has been vendored into the repository. The
only third party dependency so far is `Microsoft.Playwright`, used by the
provider probe tool.
