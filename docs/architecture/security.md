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
| Another process on the host | read the mailbox, read cookies, steal credentials | limited: filesystem permissions and DPAPI protect against other operating system users, not against a process running as the service account; see below |
| An unauthenticated network client | read mail, send mail as the user | loopback binding by default, mandatory authentication on every protocol server, relay prevention |
| A malicious email | attack the dashboard, the parser or the operator | no HTML rendering of message bodies in the dashboard, hardened MIME parsing, size limits |
| A compromised dashboard session | take over the account | single administrator password, session with idle and absolute expiry, CSRF protection, rate limiting, re-authentication for destructive actions |
| An attacker with access to a backup | read the mailbox | credentials are excluded from ordinary backups, but the mail content is plain text in an ordinary backup; archive encryption is not in the first release (see Archive confidentiality at rest) |
| A hostile provider or a provider account takeover | abuse the bridge | no shared state between accounts, no cross account credential reuse |

The permissions, the encrypted secrets and the separate browser profile all
sit inside one operating system user account. A process running as the same
user as the service can read the payload store, the browser profile, the
metadata database and the key file. DPAPI with the `CurrentUser` scope
protects the key against other users, not against malware or another process
running as the service account. Same-user compromise is therefore out of
scope for MailBridge. Covering it would require operating system level
isolation (a separate account or machine for the untrusted process), a
hardware-backed key such as a TPM, and full-disk encryption against offline
theft; none of these is provided by this application.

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
  - Windows: DPAPI, `CurrentUser` scope, so the key is readable only by the
    service account. `LocalMachine` scope is the fallback, chosen at
    installation time when the service runs as a local system account, and
    the chosen scope is recorded so a later run cannot silently change it.
    Windows Credential Manager is an optional hardening step when the
    package is present.
  - Linux: a `systemd` `LoadCredential` or `LoadCredentialEncrypted`
    supplied credential, from a file the administrator controls.
  - Linux without a `systemd` credential: a key file with `0600`
    permissions in the data directory, owned by the service account. The
    service logs a warning at startup that the key protection is then
    equivalent to file permissions alone.
- The Linux kernel keyring is not relied on. A headless `systemd` service
  normally has no unlocked keyring, which is exactly the primary deployment,
  so the key file fallback is documented behaviour rather than an accident.
  The deployment guide states its protection plainly.

### Local protocol credentials

- Independent of the provider credentials, as required.
- Stored as a salted hash, never plaintext, never recoverable:
  PBKDF2-HMAC-SHA256 with at least 600,000 iterations, a 32 byte
  cryptographically random salt per credential, a 32 byte derived key and a
  constant time comparison. The algorithm, iteration count, salt and hash
  are stored together, so the format can be upgraded without a migration of
  every credential.
- Argon2id is the intended later upgrade once a vetted package has been
  evaluated; it is not used in the first release.
- Per account, so that one account's local password does not unlock another.

### Dashboard administrator password

- A single administrator password per installation, separate from the local
  protocol credentials and from the management API token.
- Stored as a salted hash with the same algorithm and parameters as the
  local protocol credentials. It is never recoverable and its plaintext is
  never written anywhere.

### SMTP relay credentials

- Treated exactly like provider credentials: encrypted at rest, redacted from
  logs and diagnostics.

### Management API token

- A separate credential from the dashboard administrator password.
- Encrypted at rest with the provider and SMTP relay secrets, redacted from
  logs and diagnostics, and never placed in browser JavaScript.

### Browser authentication state

- The browser profile is consulted only when a session has to be established
  or renewed, but it is still a credential, and it is still a credential at
  rest. The browser is closed as soon as it has produced a token.
- The browser profile directory is the credential. It contains live session
  material, including the provider's own session state.
- That provider session material is the reason a stored token can be renewed
  without a password: the browser reuses the provider's session instead of
  replaying the login. The profile is therefore as sensitive as the token
  itself.
- A persistent Chromium profile also holds cache, service workers, local
  storage, downloaded content and crash dumps, any of which may contain
  message bodies and attachments. The whole directory is treated as
  credential and content material, not as a cookie jar.
- Excluded from backups, excluded from Git, excluded from diagnostics,
  restricted permissions, and never copied into a diagnostic export.
- Cache and download directories have configurable size limits, and the
  cache directories are removed when an account is removed.
- MailBridge does not encrypt the profile directory. Its protection is the
  operating system account boundary and filesystem permissions.

### Provider session token

- The bearer token returned by the provider's API is a recoverable secret. It
  is stored under the envelope encryption in
  [ADR-0009](../decisions/ADR-0009-credential-protection.md), like a provider
  credential, never in plaintext.
- It must never appear in logs, diagnostic exports or the metadata database.
  The logging pipeline's pattern based redaction and the diagnostic capture
  redaction cover it, and storage keeps it only in the encrypted secret store.
- An expired token is not a licence to log in again. Renewal goes through the
  browser layer, and a failed renewal returns the account to the state that
  needs an operator, as in
  [ADR-0011](../decisions/ADR-0011-account-survival.md).

## 4. Network exposure

| Service | Default binding | Authentication | TLS |
| --- | --- | --- | --- |
| IMAP | `127.0.0.1:993` | local account credentials | implicit TLS, required |
| POP3 | `127.0.0.1:995` | local account credentials | implicit TLS, required |
| SMTP | `127.0.0.1:587` | local account credentials | STARTTLS offered, required before MAIL |
| SMTP (implicit TLS) | `127.0.0.1:465`, disabled by default | local account credentials | implicit TLS, required |
| Dashboard | `http://127.0.0.1:8080` | administrator session cookie | optional on loopback, required if bound beyond loopback |
| Management API | loopback only | bearer token | not exposed beyond loopback |

- Nothing binds to a routable interface unless the operator explicitly
  configures it, except the management API, which is loopback only and never
  bound beyond loopback. There is no "0.0.0.0" default anywhere.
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
- An authenticated account may submit to arbitrary external recipients:
  that is what a submission server is for. There is no recipient allow list.
  The controls that bound abuse are the caps below and the account controls
  in [ADR-0011](../decisions/ADR-0011-account-survival.md).
- The caps are per account and are enforced by the submission path:
  - at most 10 messages per hour and 50 messages per day;
  - at most 20 recipients per message;
  - at most 10 attachments per message;
  - a total attachment size of at most 20 MB, below the provider's free-tier
    limit of 30 MB.
- Direct sends and forwarded messages share the same counters, so forwarding
  cannot be used to exceed the send budget.
- A message that exceeds a cap is queued, not dropped. The operator sees the
  queue depth, and the message is sent when the window opens or the cap is
  raised.
- A successful `250` response is returned only after the message is durably
  accepted into the outgoing queue, so a client that receives success knows
  the message will be attempted, not that it was delivered.

## 6. Protocol authentication throttling

The IMAP, POP3 and SMTP listeners accept connections from local processes,
not only from the operator's mail client. Even on loopback, a compromised
local process can attack these listeners, so throttling is not optional.

- A maximum number of failed authentication attempts is allowed per
  connection. When it is reached, the listener closes the connection without
  saying whether the account exists.
- A failed authentication is followed by a delay keyed to the account and
  enforced across connections, so opening parallel connections does not
  multiply guesses.
- Connection limits apply per listener and per account.
- Every failed authentication writes an audit log entry with the listener,
  the source address and the account name. The attempted secret is never
  logged.

## 7. TLS certificate lifecycle

The administrator supplies the certificate and private key used by the
dashboard and the protocol listeners. MailBridge does not obtain
certificates from a certificate authority.

- **No certificate configured.** A TLS listener with no certificate does not
  start, and the service never falls back to plaintext. The startup log and
  the dashboard report which listeners are stopped for that reason. The
  dashboard itself may serve loopback HTTP on `127.0.0.1:8080`, and it
  refuses any binding beyond loopback without TLS.
- **Self signed certificates.** The operator can choose to have the service
  generate a self signed certificate for loopback use. It is generated only
  on that explicit request, never silently, and its file is created with
  restrictive permissions. The certificate carries the loopback names the
  listeners use.
- **Telling a client to trust it.** The dashboard and the deployment guide
  show the certificate path, its subject and its SHA-256 fingerprint, and
  give the steps to add the certificate to the operating system or client
  trust store (for Thunderbird, the client's own certificate store or the
  system store). A client that has not been told to trust the certificate
  rejects the connection, which is the expected behaviour.
- **Hot reload.** The service watches the configured certificate and key
  files. A replacement pair is validated before use and served to new
  connections without a restart; established connections finish on the
  certificate they started with. An invalid pair is rejected and logged, and
  the previous certificate stays in use.
- **Expiry.** A warning is logged and shown in the dashboard before the
  configured expiry threshold. At expiry the service keeps serving the
  certificate and reports it as expired; it does not generate a replacement
  and does not fall back to plaintext. Renewal is an operator action and
  takes effect through hot reload.

## 8. Message handling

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

## 9. Dashboard

### Authentication

- Authentication is required. There is no anonymous mode.
- A single administrator password is set per installation. It is stored as a
  salted hash with PBKDF2-HMAC-SHA256 and the parameters in
  [ADR-0009](../decisions/ADR-0009-credential-protection.md), is never
  recoverable, and its plaintext is never written anywhere.
- The session cookie is `HttpOnly`, `Secure` and `SameSite=Strict`.
- A session has an idle expiry and an absolute expiry, and is renewed
  explicitly by re-entering the password.
- CSRF protection is applied to every state changing request.
- Authentication attempts are rate limited per source address and per
  account, and the authentication endpoint has its own rate limit.
- Destructive actions, including removing an account and authorising a
  remote delete, require re-authentication.
- No bearer token is ever placed in browser JavaScript. The management API
  token is a separate credential from the dashboard password and is not used
  by the browser.

### Message previews

- The first release shows message previews as plain text only. There is no
  HTML rendering of message bodies in the dashboard at all.
- Provider supplied markup is never injected into the dashboard as markup.
  This is the single most important web security rule in the project.
- If HTML preview is added later, it requires a sandboxed cross-origin
  iframe with its own content security policy, no cookies, blocked remote
  content and a server side allowlist sanitiser, with cross site scripting
  fixtures in the test suite. It is not part of the first release.

### Headers and exports

- Security headers: a strict content security policy, `frame-ancestors none`,
  `nosniff`, a strict referrer policy, and a restrictive permissions policy.
- Diagnostic exports are sanitised and are generated on demand, never served
  automatically.

## 10. Logging and redaction

- The logging pipeline redacts by pattern, not by convention at the call site.
  A value that looks like a token, a password, a cookie or an authorisation
  header value is replaced before it reaches any sink.
- Message bodies, attachment names and full headers are not logged by
  default. A log entry carries identifiers and counts.
- Log files are written with restrictive permissions and are rotated with a
  bounded retention.

## 11. Filesystem

- The installation directories are created with restrictive permissions on
  Unix, owned by the service account.
- The payload store, the profile directory and the database live under
  configurable roots, and each is created with permissions appropriate to its
  contents.
- The service refuses to start if a configured root is world readable on
  Unix, unless the operator explicitly overrides it with a logged warning.

### Archive confidentiality at rest

The payload store is plain text EML. An ordinary backup therefore contains
the mail content in plain text: credentials are excluded from it, the mail is
not. If disk theft or backup theft is in the threat model, this is a gap. The
mitigation, if the operator wants it, is archive encryption; it is not in the
first release. The browser profile directory is excluded from backups, as
stated in section 3.

## 12. Path traversal protection

Every path that originates from provider data, a configuration value or a
message header is:

1. Interpreted relative to its designated root.
2. Normalised with `Path.GetFullPath`.
3. Checked to be inside the root after normalisation.
4. Rejected with an error if it escapes, including via symlink traversal
   where the platform permits it.

This applies to attachment identifiers, folder names, account identifiers,
message identifiers and export destination names.

## 13. Explicitly out of scope

These are deliberate refusals, not omissions:

- No CAPTCHA solving or bypassing.
- No MFA automation. A second factor or other challenge is completed by the
  operator in a headed browser, never by generating a code or reading a
  stored secret. See [ADR-0011](../decisions/ADR-0011-account-survival.md).
- No forgery of the browser's identity. The user agent and client hints stay
  honest, no `navigator.*` or `window.chrome` property is overridden by an
  init script, and no `Sec-` header is forged, because a mismatched identity
  is a stronger signal than an honest one.
- A per account browser engine that reduces the automation signals a
  fingerprint based check could look for is permitted, as is a per account
  request budget that keeps the session below human browsing pace. Both are
  documented in [ADR-0010](../decisions/ADR-0010-browser-posture.md). They are
  availability controls for the account owner, not a way of accessing
  anything that is not already theirs.
- No proxy rotation, VPN hopping or egress address rotation. The provider
  blocks VPN use and address ranges, and a changed egress address reads as
  account takeover.
- No circumvention of provider quotas, rate limits or account protections.
- No unauthenticated SMTP relay.
- No disabling of certificate validation. A certificate problem is reported,
  not bypassed.
- No exposure of a browser debugging port.
- No automatic deletion of provider messages.
