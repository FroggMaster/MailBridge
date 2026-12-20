# MailBridge documentation

MailBridge is a self-hosted webmail bridge. It exposes webmail accounts that
lack usable IMAP/POP3/SMTP access through a local, standards-compliant mail
server so that ordinary email clients keep working, and it adds forwarding and
migration on top of that.

This directory is the single source of truth for design decisions, research
findings and operational procedures.

## Status

**Milestone 1: Research and Feasibility is complete apart from the live
capture gate.** The live capture against the maintainer's own account has not
been run; it is the remaining gate before milestone 2 closes. Application code
has not started except for the provider probe tool. Nothing else described in
the specification is implemented yet unless the corresponding document below
says so explicitly. Documents are labelled with their status:

| Label | Meaning |
| --- | --- |
| `VERIFIED` | Observed directly, reproduced, or confirmed by a test that was actually run |
| `CROSS-REFERENCE` | Found in third-party source material, not confirmed first hand |
| `INFERRED` | Reasoned from evidence, not directly observed |
| `PLANNED` | Designed and specified, not yet implemented |
| `OPEN` | Deliberately unresolved, awaiting evidence or a decision |

## Index

### Research

| Document | Contents |
| --- | --- |
| [research/dependency-evaluation.md](research/dependency-evaluation.md) | Evaluation of every candidate library, licence, maintenance status, the recommended dependency set, and the blocking risks |
| [research/mailcom.md](research/mailcom.md) | Mail.com investigation: official protocol access and its Premium-only restriction, web application architecture, capability matrix, fidelity limits, terms of service boundaries, live observation checklist |
| [research/browser-detection.md](research/browser-detection.md) | Browser engine options for .NET, what Patchright is and whether it is usable from C#, the recommended browser configuration, and the operational request budget |
| [research/probe-harness.md](research/probe-harness.md) | The Playwright based probe used to observe a live provider session and record the real endpoints |
| [research/mailcom-live-observations.md](research/mailcom-live-observations.md) | What was observed directly in a live browser: the login form, the hidden layer, the consent flow, the provider's real web API, and the verdict on the no-script fallback |
| [research/mailcom-mobile-api.md](research/mailcom-mobile-api.md) | The provider's mobile JSON API as a possible transport: the OAuth flow, the API surface, fidelity, account risk and a verdict |

### Architecture

| Document | Contents |
| --- | --- |
| [architecture/overview.md](architecture/overview.md) | Component architecture, project layout, runtime composition, data flow |
| [architecture/roadmap.md](architecture/roadmap.md) | Milestones, acceptance criteria, dependencies between milestones |
| [architecture/provider-abstraction.md](architecture/provider-abstraction.md) | The provider contract, transports and capability discovery, and how a new provider is added |
| [architecture/browser-management.md](architecture/browser-management.md) | Browser lifecycle, profile isolation, engine choice, crash recovery, administrator assisted authentication |
| [architecture/security.md](architecture/security.md) | Threat model, trust boundaries, credential handling, network exposure, the deliberate refusals |
| [architecture/testing.md](architecture/testing.md) | Test projects, what is tested by category, fixtures, failure injection, architecture tests |
| [provider-development.md](provider-development.md) | How to add a webmail provider: contracts, transports, capturing the provider's real behaviour, testing |
| [known-limitations.md](known-limitations.md) | The consolidated list of what MailBridge cannot do or cannot do well, with the reason and what would change it |

### Decisions

Architecture decision records live in [decisions/](decisions/). Each record is
immutable once accepted; a later record supersedes it rather than editing it.
The ADR index, including resolved and open questions, is
[decisions/README.md](decisions/README.md).

| ID | Title |
| --- | --- |
| ADR-0001 | Record format for architecture decision records |
| ADR-0002 | Runtime composition and process topology |
| ADR-0003 | Metadata store and raw message storage split |
| ADR-0004 | Provider abstraction boundary |
| ADR-0005 | Implementation strategy for the embedded IMAP, POP3 and SMTP servers |
| ADR-0006 | Control plane: dashboard and CLI over one service |
| ADR-0007 | Provider transport abstraction and message fidelity contract |
| ADR-0008 | Compliance posture for automated webmail access |
| ADR-0009 | Protection of recoverable secrets at rest |
| ADR-0010 | Browser automation posture and request budget |
| ADR-0011 | Account survival policy |
| ADR-0012 | Layering and project graph |

### Operations

Operational procedures (deployment, backup, troubleshooting) are written during
the milestone that delivers them, to avoid documenting behaviour that does not
exist yet.

## Contributing to this documentation

- Facts about the provider come from the probe harness or from official
  documentation, never from memory. Cite the artifact or the URL.
- Anything unverified is labelled `UNVERIFIED` or `CROSS-REFERENCE` with an
  explicit way to verify it.
- The specification's own wording is not evidence. If the specification and the
  provider disagree, the provider wins and the difference is documented.
