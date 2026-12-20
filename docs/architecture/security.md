# Security architecture

Status: **Milestone 1, working design.**

Security is treated as an architectural requirement rather than a feature. The
rules below are the ones that shape the design; the remainder of the
specification's security list is tracked in the milestone 10 security review.

## 1. Threat model

MailBridge holds live credentials for email accounts, stores a complete copy
of the mailbox on disk, and offers network services that deliver mail and
accept mail. The realistic adversaries are:

| Adversary | Objective | Primary defence |
| --- | --- | --- |
| Another process on the host | read the mailbox, read cookies, steal credentials | restrictive filesystem permissions, encrypted secrets, profile isolation |
| An unauthenticated network client | read mail, send mail as the user | loopback binding by default, mandatory authentication on every protocol server, relay prevention |
| A malicious email | attack the dashboard, the parser or the operator | no rendering of provider or message HTML in privileged contexts, hardened MIME parsing, size limits |
| A compromised dashboard session | take over the account | authenticated sessions with expiry, CSRF protection, rate limiting |
| An attacker with access to a backup | read the mailbox | secrets excluded from ordinary backups, documented procedure for secret backup |
| A hostile provider or a provider account takeover | abuse the bridge | no shared state between accounts, no cross account credential reuse |

## 2. Trust boundaries

```text
  untrusted network          untrusted content        trusted
  ------------------         ------------------       --------------
  IMAP/POP3/SMTP clients  ->  message MIME        ->  application services
  dashboard browser        ->  provider markup         SQLite metadata
  provider web responses   ->  file system paths       payload store
```

Every boundary has an explicit validation step:

- **Network:** every listener authenticates before serving anything except
  the greeting.
- **Content:** MIME parsing is bounded by size, depth and part count limits.
  Attachments are never written to a path derived from the message.
- **Paths:** every path derived from provider or user data is resolved and
  checked to be inside its permitted root before use.
- **Markup:** message HTML is never rendered inside the privileged dashboard
  context.

## 3. Credentials

### Provider credentials

- Stored encrypted at rest, never in plaintext, never in logs.
- The encryption key is protected by the operating system where a facility
  exists:
  - Windows: DPAPI, scoped to the service account, optionally to the machine.
  - Linux: the kernel keyring when a session keyring is available.
- Where no operating system facility exists (a headless Linux service with no
  keyring), the key is derived from a key file with restrictive permissions,
  and the deployment documentation states plainly that the protection is then
  equivalent to file permissions alone.

### Local protocol credentials

- Independent of the provider credentials, as required.
- Stored as a salted hash (Argon2id preferred, PBKDF2 as the portable
  fallback). The plaintext is never stored and never recoverable.
- Per account, so that one account's local password does not unlock another.

### SMTP relay credentials

- Treated exactly like provider credentials: encrypted at rest, redacted from
  logs and diagnostics.

### Browser authentication state

- The browser profile directory is the credential. It contains live session
  material.
- Excluded from backups, excluded from Git, restricted permissions, and never
  copied into a diagnostic export.

## 4. Network exposure

| Service | Default binding | Authentication | TLS |
| --- | --- | --- | --- |
| IMAP | `127.0.0.1:993` | local account credentials | implicit TLS, required |
| POP3 | `127.0.0.1:995` | local account credentials | implicit TLS, required |
| SMTP | `127.0.0.1:587` | local account credentials | STARTTLS offered, required before MAIL |
| SMTP (implicit TLS) | `127.0.0.1:465`, disabled by default | local account credentials | implicit TLS, required |
| Dashboard | `http://127.0.0.1:8080` | session cookie or token | optional, required if bound beyond loopback |
| Management API | same as dashboard | bearer token | optional, required if bound beyond loopback |

- Nothing binds to a routable interface unless the operator explicitly
  configures it. There is no "0.0.0.0" default anywhere.
- A configuration that binds a service beyond loopback without enabling TLS is
  rejected at startup, with a message naming the setting. The application
  never silently falls back to plaintext.
- The management API is loopback only even when the dashboard is exposed
  remotely. The dashboard acts as the operator's proxy.
- The documentation for exposing the service on a LAN or VPN states the
  consequences plainly: the dashboard becomes an internet facing control
  surface for a mail archive, and the recommendation is a VPN or an SSH
  tunnel rather than direct exposure.

## 5. SMTP relay abuse prevention

The SMTP server is a submission server for the authenticated account, not a
relay.

- Authentication is required before `MAIL FROM` is accepted.
- The envelope sender must be one of the authenticated account's authorised
  sender addresses. Any other value is rejected with `550`.
- Recipients are limited to the account's own addresses for local delivery
  tests. Sending to arbitrary external recipients is the intended behaviour of
  a submission server, but it is only available to an authenticated account of
  this installation, and the account's own addresses are the authorised
  identity.
- Rate limits apply per connection and per account.
- Connection limits apply per listener.
- A successful `250` response is returned only after the message is durably
  accepted into the outgoing queue, so a client that receives success knows
  the message will be attempted, not that it was delivered.

## 6. Message handling

- Maximum message size is configurable and enforced at every layer, including
  before the body is fully read.
- MIME parsing is bounded: maximum part count, maximum nesting depth,
  maximum header count and size.
- Attachments are never extracted to the filesystem. They stay inside the
  stored message and are addressed through the MIME tree.
- Content type and file name in a message never influence a filesystem path.
- A message whose content type would be rendered by a client is stored as
  received. MailBridge does not render it.
- Quarantine of suspicious content is out of scope for the first release, and
  is recorded as a known limitation rather than a feature.

## 7. Dashboard

- Authentication is required. There is no anonymous mode.
- Sessions expire and are renewed explicitly.
- Authentication attempts are rate limited per source address and per account.
- CSRF protection on every state changing request.
- Security headers: a strict content security policy, `frame-ancestors none`,
  `nosniff`, a strict referrer policy, and a restrictive permissions policy.
- The dashboard never renders provider supplied markup or message bodies as
  HTML. Message previews are shown as sanitised plain text or through a
  sandboxed, sanitising renderer. This is the single most important web
  security rule in the project.
- Diagnostic exports are sanitised and are generated on demand, never served
  automatically.

## 8. Logging and redaction

- The logging pipeline redacts by pattern, not by convention at the call site.
  A value that looks like a token, a password, a cookie or an authorisation
  header value is replaced before it reaches any sink.
- Message bodies, attachment names and full headers are not logged by
  default. A log entry carries identifiers and counts.
- Log files are written with restrictive permissions and are rotated with a
  bounded retention.

## 9. Filesystem

- The installation directories are created with restrictive permissions on
  Unix, owned by the service account.
- The payload store, the profile directory and the database live under
  configurable roots, and each is created with permissions appropriate to its
  contents.
- The service refuses to start if a configured root is world readable on
  Unix, unless the operator explicitly overrides it with a logged warning.

## 10. Path traversal protection

Every path that originates from provider data, a configuration value or a
message header is:

1. Interpreted relative to its designated root.
2. Normalised with `Path.GetFullPath`.
3. Checked to be inside the root after normalisation.
4. Rejected with an error if it escapes, including via symlink traversal
   where the platform permits it.

This applies to attachment identifiers, folder names, account identifiers,
message identifiers and export destination names.

## 11. Explicitly out of scope

These are deliberate refusals, not omissions:

- No CAPTCHA solving or bypassing.
- No MFA automation that avoids the intended human step.
- No fingerprint spoofing. The browser presents an honest user agent and
  client hints, because a mismatched identity is a stronger signal than an
  honest one, and no forged client hints are sent.
- No proxy rotation, VPN hopping or egress address rotation. The provider
  blocks VPN use and address ranges, and a changed egress address reads as
  account takeover.
- No circumvention of provider quotas, rate limits or account protections.
- No unauthenticated SMTP relay.
- No disabling of certificate validation. A certificate problem is reported,
  not bypassed.
- No exposure of a browser debugging port.
- No automatic deletion of provider messages.

The browser layer does support a per-account engine that reduces the
automation signals a fingerprint based check could look for, and a per
account request budget that keeps the session below human browsing pace.
Both are documented in
[ADR-0010](../decisions/ADR-0010-browser-posture.md). They are availability
controls for the account owner, not a way of accessing anything that is not
already theirs.
