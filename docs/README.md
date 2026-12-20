# MailBridge documentation

MailBridge is a self-hosted webmail bridge. It exposes webmail accounts that lack
usable IMAP/POP3/SMTP access through a local, standards-compliant mail server so
that ordinary email clients keep working, and it adds forwarding and migration
on top of that.

This directory is the single source of truth for design decisions, research
findings and operational procedures.

## Status

The project is in **Milestone 1: Research and Feasibility**. Nothing described
in the specification is implemented yet unless the corresponding document below
says so explicitly. Documents are labelled with their status:

| Label | Meaning |
| --- | --- |
| `VERIFIED` | Observed directly, reproduced, or confirmed by a test that was actually run |
| `PLANNED` | Designed and specified, not yet implemented |
| `OPEN` | Deliberately unresolved, awaiting evidence or a decision |

## Index

### Research

| Document | Contents |
| --- | --- |
| [research/dependency-evaluation.md](research/dependency-evaluation.md) | Evaluation of every candidate library, licence, maintenance status and the recommended dependency set |
| [research/mailcom.md](research/mailcom.md) | Mail.com investigation: official protocol access, web application architecture, capability matrix, fidelity limits, terms of service boundaries |
| [research/probe-harness.md](research/probe-harness.md) | The Playwright based probe used to observe a live provider session and record the real endpoints |

### Architecture

| Document | Contents |
| --- | --- |
| [architecture/overview.md](architecture/overview.md) | Component architecture, project layout, runtime composition, data flow |
| [architecture/roadmap.md](architecture/roadmap.md) | Milestones, acceptance criteria, dependencies between milestones |
| [architecture/provider-abstraction.md](architecture/provider-abstraction.md) | The provider contract, capability discovery and how a new provider is added |

### Decisions

Architecture decision records live in [decisions/](decisions/). Each record is
immutable once accepted; a later record supersedes it rather than editing it.

| ID | Title |
| --- | --- |
| ADR-0001 | Record format for architecture decision records |
| ADR-0002 | Runtime composition and process topology |
| ADR-0003 | Metadata store and raw message storage split |
| ADR-0004 | Provider abstraction boundary |

### Operations

Operational procedures (deployment, backup, troubleshooting) are written during
the milestone that delivers them, to avoid documenting behaviour that does not
exist yet.

## Contributing to this documentation

- Facts about the provider come from the probe harness or from official
  documentation, never from memory. Cite the artifact or the URL.
- Anything unverified is labelled `UNVERIFIED` with an explicit way to verify it.
- The specification's own wording is not evidence. If the specification and the
  provider disagree, the provider wins and the difference is documented.
