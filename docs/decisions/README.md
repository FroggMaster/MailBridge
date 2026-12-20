# Architecture decision records

One file per decision. Format and rules are defined in
[ADR-0001](ADR-0001-record-format.md).

| ID | Title | Status | Date |
| --- | --- | --- | --- |
| [ADR-0001](ADR-0001-record-format.md) | Record format for architecture decision records | Accepted | 2026-12-20 |
| [ADR-0002](ADR-0002-runtime-composition.md) | Runtime composition and process topology | Accepted | 2026-12-20 |
| [ADR-0003](ADR-0003-storage-split.md) | Metadata store and raw message storage split | Accepted | 2026-12-20 |
| [ADR-0004](ADR-0004-provider-boundary.md) | Provider abstraction boundary | Accepted | 2026-12-20 |
| [ADR-0005](ADR-0005-embedded-protocol-servers.md) | Implementation strategy for the embedded IMAP, POP3 and SMTP servers | Proposed | 2026-12-20 |
| [ADR-0006](ADR-0006-control-plane.md) | Control plane: dashboard and CLI over one service | Accepted | 2026-12-20 |

## Open questions

These are deliberately unresolved. Each one changes the shape of the work
downstream, so they are surfaced rather than decided silently.

| ID | Question | Blocks | Owner |
| --- | --- | --- | --- |
| OQ-01 | Does Mail.com need the browser transport at all, given that it publishes official IMAP, POP3 and SMTP servers? If the browser transport is only needed for archival beyond quota or for provider outages, that is a materially different product. | ADR-0005 scope, milestone 4 scope | Maintainer |
| OQ-02 | Is a permissively licensed, maintained embedded IMAP server available for modern .NET? If not, the protocol servers are implemented in house and milestone 5 grows accordingly. | ADR-0005 | Maintainer |
| OQ-03 | Are provider messages retrievable as original RFC 822 source, or only as rendered content plus separate attachments? The answer determines whether the archive is byte faithful or reconstructed. | Storage fidelity, forwarding formats, migration | Maintainer |
| OQ-04 | Which credential protection mechanism is the default on Linux, given that a headless service has no session keyring in most deployments? | ADR-0007 (not yet written) | Maintainer |
