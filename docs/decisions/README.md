# Architecture decision records

One file per decision. Format and rules are defined in
[ADR-0001](ADR-0001-record-format.md).

| ID | Title | Status | Date |
| --- | --- | --- | --- |
| [ADR-0001](ADR-0001-record-format.md) | Record format for architecture decision records | Accepted | 2026-12-20 |
| [ADR-0002](ADR-0002-runtime-composition.md) | Runtime composition and process topology | Accepted | 2026-12-20 |
| [ADR-0003](ADR-0003-storage-split.md) | Metadata store and raw message storage split | Accepted | 2026-12-20 |
| [ADR-0004](ADR-0004-provider-boundary.md) | Provider abstraction boundary | Accepted | 2026-12-20 |
| [ADR-0005](ADR-0005-embedded-protocol-servers.md) | Implementation strategy for the embedded IMAP, POP3 and SMTP servers | Accepted | 2026-12-20 |
| [ADR-0006](ADR-0006-control-plane.md) | Control plane: dashboard and CLI over one service | Accepted | 2026-12-20 |
| [ADR-0007](ADR-0007-transport-fidelity.md) | Provider transport abstraction and message fidelity contract | Accepted | 2026-12-20 |
| [ADR-0008](ADR-0008-compliance-posture.md) | Compliance posture for automated webmail access | Accepted | 2026-12-20 |
| [ADR-0009](ADR-0009-credential-protection.md) | Protection of recoverable secrets at rest | Accepted | 2026-12-20 |
| [ADR-0010](ADR-0010-browser-posture.md) | Browser automation posture and request budget | Accepted | 2026-12-20 |
| [ADR-0011](ADR-0011-account-survival.md) | Account survival policy | Accepted | 2026-12-20 |
| [ADR-0012](ADR-0012-layering-and-project-graph.md) | Layering and project graph | Accepted | 2026-12-20 |
| [ADR-0013](ADR-0013-browser-role.md) | The browser's role in the mail.com transport | Accepted | 2026-12-20 |

## Resolved questions

| ID | Question | Resolution | Decided in |
| --- | --- | --- | --- |
| OQ-01 | Does Mail.com need the browser transport at all, given that it publishes official IMAP, POP3 and SMTP servers? | Yes, and decisively. Official protocol access is a **Premium-only** feature, so free accounts have no protocol access whatsoever. Both transports are built: the protocol transport where it exists, the web transport where it does not. | ADR-0007, ADR-0008 |
| OQ-02 | Is a permissively licensed, maintained embedded IMAP server available for modern .NET? | No. The only permissive candidate is `LumiSoft.Net.dll` 10.8.0, a single-maintainer, three-star project whose IMAP server was rewritten two months before the evaluation, with no published client interop. The protocol servers are implemented in house, with LumiSoft retained as the documented fallback behind an internal server abstraction. | ADR-0005 |
| OQ-03 | Are provider messages retrievable as original RFC 822 source, or only reconstructed? | Per transport, and recorded per message. The protocol transport returns original MIME. The web transport returns a reconstructed MIME document that preserves the body bytes, the attachments and a documented subset of headers, and declares itself with provenance headers. Fidelity is stored per message so a transport upgrade is visible. | ADR-0007 |
| OQ-04 | Which credential protection mechanism is the default on Linux, where a headless service usually has no unlocked keyring? | A file-based master key with restrictive permissions and AES-GCM, with the platform keyring and `systemd` `LoadCredential` used where they are actually available. DPAPI on Windows, scoped to the service account. | ADR-0009 |
| OQ-09 | What is the request budget for the web transport, in requests per minute and messages per hour, and what is the stop-after-N-failures threshold? | At most 6 requests per minute sustained with 1.5 to 4 s jitter, at most 1,000 requests per hour for a backfill, at most 10 sends per hour and 50 per day, a hard stop after 3 consecutive failures, and no automatic re-login after a session expiry. The budget is enforced in the provider adapter and covered by tests. | ADR-0010 |

## Open questions

These are deliberately unresolved. Each one changes the shape of the work
downstream, so they are surfaced rather than decided silently.

| ID | Question | Blocks | Owner |
| --- | --- | --- | --- |
| OQ-05 | Does the mail.com webmail expose original RFC 822 source anywhere (a "show original", "download .eml" or equivalent API field)? If it does, the web transport's fidelity becomes `OriginalMime` rather than `Reconstructed`. | ADR-0007 fidelity level for the web transport, milestone 2 | Maintainer, via the live capture |
| OQ-06 | Is the mail.com mobile "Trinity" JSON API usable by a free-tier account, and is it a viable third transport? | **Investigated, and not as a primary transport.** It needs the official Android app's client id and a static embedded secret, and spoofs the app's User-Agent and `X-Ui-App` header. It offers no fidelity gain over the browser transport, since both are `Reconstructed`, and it is a single maintainer SDK with one already dead host and a stale app version. Its real advantage is structural: structured JSON with identifiers and flags, token refresh instead of a browser session, no Chromium in the loop and no DOM fragility. It is recorded as an opt-in fallback only, and only after an explicit decision and a live probe. See [research/mailcom-mobile-api.md](../research/mailcom-mobile-api.md). |
| OQ-07 | Which Windows service account identity runs the service? It determines the DPAPI scope, the Credential Manager visibility and the filesystem permissions for the browser cache and the account profiles. | Milestone 10 deployment packaging | Maintainer |
| OQ-08 | Does headless Chromium run reliably under a Windows Service session 0 on x64? Publicly this is not documented as supported, and the only related issue was closed as not planned. A failure here changes the deployment model for the browser worker. | Milestone 3 browser layer, milestone 10 Windows deployment | Maintainer, via a spike |
| OQ-09 | What is the request budget for the web transport, in requests per minute and messages per hour, and what is the stop-after-N-failures threshold? | Resolved in ADR-0010. See the resolved questions table above. |
| OQ-10 | Does `navigator-lxa.mail.com/login/lightmailer_fallback` still serve a no-JavaScript webmail? The SPA login page carries a `<noscript>` fallback to that path, and the old `lightmailer.mail.com` host it resembles no longer resolves. | **No.** The fallback is alive but it is a browser support notice, not a webmail. The server rendered surface is gone, so the browser transport has to drive the single page application. A browser only requests it with JavaScript disabled, so the probe has a `--no-javascript` mode for that. See [research/mailcom-live-observations.md](../research/mailcom-live-observations.md). |
| OQ-11 | Does mail.com ever present a CAPTCHA on the password login form, and does the authenticated application load one for specific actions such as sending? No CAPTCHA was found on any login surface, and the content security policies of the login hosts do not currently allow the CaptchaFox or reCAPTCHA script hosts. | Challenge handling in the web transport | Maintainer, via the live capture |
| OQ-12 | How large is the mailbox in practice, and how much of it does the operator actually need in the first release? The initial synchronisation is date-limited by default, and the window is configurable, so this sets the default and the expected duration of the first archive. | Milestone 4 scope and duration | Maintainer |
| OQ-13 | Is the mailbox address itself being retired by the provider, or only the free tier features? If the address is going, the priority order changes: forward and migrate first, and treat the local archive as the fallback rather than the deliverable. | Product priority order | Maintainer |
| OQ-14 | Which Windows service account identity runs the service? It determines the DPAPI scope, and therefore whether the master key survives a change of account. | Milestone 10 deployment packaging | Maintainer |
