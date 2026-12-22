# Known limitations

Status: **Milestone 1.** This is the consolidated list of what MailBridge
cannot do, or cannot do well, as currently designed. It is the operator-facing
answer to "what will this not do for me".

Each limitation says where it comes from, what it means in practice, and what
would change it. Nothing here is a surprise that only surfaces in
production: every item is traceable to a research document or a decision
record.

---

## 1. Mail.com account and provider limits

These are the provider's limits, not ours. They are documented and
unchangeable.

| Limit | Value | Consequence |
| --- | --- | --- |
| Official IMAP, POP3 and SMTP | Premium only, and off by default until enabled in Settings, and auto-disabled after a long period of non-use | A free account has no official protocol access at all. The browser transport is the only local protocol path for a free account. |
| Mail storage | 65 GB | A full archive of a large mailbox will not fit in the provider. The local archive is the copy that outlives the account. |
| Free attachment size | 30 MB | Larger attachments cannot be sent from a free account. |
| Spam auto-deletion | 30 days | Messages in Spam are gone a month later unless archived locally first. |
| Trash auto-deletion | 1 day per the help centre, 90 days per the marketing page, inconsistent | Treat Trash as ephemeral. Sync it if it matters. |
| Account inactivity | A free account must be logged into at least once every six months or it may be terminated with the data erased | The operator has a monthly duty to log in. MailBridge never logs in on the operator's behalf automatically, because that is what triggers the IP block. |
| IP block | Usually a few hours, after repeated wrong passwords | One failed login stops the automatic path. The operator logs in. |
| Rate limiting | HTTP 429 on login under load | Backoff honours `Retry-After` and the account pauses. |
| Account blocks | "Irregular activity", meaning detected spam or phishing | Requires customer support and possibly identity verification. The sending rate limits exist to avoid this. |
| VPN and address ranges | Blocked at registration | One stable egress address per account. No rotation. |

## 2. Message fidelity

| Limitation | Detail |
| --- | --- |
| Web-sourced messages are reconstructed, not original | No raw RFC 822 source was found on any web or mobile surface. The reconstructed document preserves the body bytes, the attachments, the provider message identifier and a documented subset of headers, and declares itself with `X-MailBridge-Fidelity: reconstructed`. |
| The available header set is now known exactly | The provider API exposes `messageId`, `from`, `to`, `cc`, `bcc`, `date`, `replyTo`, `subject`, `priority`, `sensitivity`, `messageType` and `dispositionNotificationTo`. It does **not** expose `Received`, `DKIM-Signature`, `ARC-Seal`, `Authentication-Results`, `Return-Path`, `In-Reply-To` or `References`. The reconstruction fidelity can therefore be stated precisely rather than approximately. |
| Authentication results are lost | `Received`, `DKIM-Signature`, `ARC-Seal` and `Authentication-Results` are never synthesised. DKIM, ARC, S/MIME and PGP signatures cannot be verified on reconstructed messages. |
| Threading data is not available | The API exposes neither `In-Reply-To` nor `References`, so a local client threads on subject and date. A stable synthetic identifier is used where the provider does not expose `messageId`. |
| Exact headers are lost | Header bytes, order, folding and casing are not preserved. Custom `X-` headers, `List-*`, `Precedence`, `Auto-Submitted` and `Return-Path` are not carried. |
| MIME structure is rebuilt | Boundaries, part ordering, transfer encodings, original charsets and the original `text/plain` alternative are not preserved. |
| Inline images | `cid:` references are rewritten to remote or attachment URLs, so the link between a part and an inline image is not preserved. The API exposes `hasHtmlDisplayPart` and `hasDownloadableAttachments`, which say what exists but not how it was referenced. |
| Calendar and PGP parts | The API exposes `hasCalendarRelatedPart` and `hasPgpPubkeyPart`, so their presence is known, but whether the raw part is retrievable is not. |
| The body is HTML and there is no original source | Confirmed. The body comes from `POST mailcom.mailbody-ui.de/Mail/{id}/Body/html` and returns `text/html`. The headers come from a structured `mailHeader` object. A message in this archive is therefore always reconstructed, though the reconstruction is complete in the ways that matter, because the headers are exact and the body is the provider's own rendering. |
| Fetching a body does not mark the message read | Confirmed by the shape of the API. The read state is driven by a separate call, `POST mailcollector.mail.com/mailcollectors/trigger`, which the application makes when a message is opened. The body endpoint returns the body on its own, so an archive can fetch bodies for a backfill without touching the read state on the provider. The engine must use the body endpoint directly for backfill and must not open messages through the application. |
| The provider's own verdicts are kept | `senderAuthenticated`, `senderTrusted`, `contentTrusted`, `isBlueTick` and `trustLabels` are available per message and are stored, so the local archive keeps a signal the webmail does not otherwise expose. |

**The protocol transport has none of these limits.** A Premium account read
over IMAP receives byte-exact messages. The difference is the single largest
reason to prefer the protocol transport where it exists.

## 3. The browser transport

| Limitation | Detail |
| --- | --- |
| The provider's web API is undocumented | The mail.com webmail endpoints are not published anywhere. They must be rediscovered by live capture, and they can change without notice. The adapter fails loudly and pauses the account rather than guessing when the shape changes. |
| The old no-JavaScript surface is gone | `lightmailer.mail.com` no longer resolves. The `<noscript>` fallback on `navigator-lxa.mail.com/login/lightmailer_fallback` is alive, but it is a browser support notice that links to the application stores and to mail.com's own IMAP documentation, not a webmail. It was verified directly with JavaScript disabled. There is therefore no server rendered surface to fall back on, and the browser transport has to drive the single page application. |
| Session lifetime is the provider's decision | Sessions are terminated automatically "after some time", when the password changes, or when the operator terminates them in Manage Sessions. The bridge cannot extend them. |
| A second factor stops automated login | A 2FA account needs the operator to enter the code in a headed browser. The bridge never stores the shared secret. |
| A challenge on login is unknown | No CAPTCHA was found on any login surface, and the login pages' content security policies do not allow the known challenge vendors. Whether one can be injected after suspicious attempts is not known. |
| Headed operation needs a desktop session | On Windows the service runs in session 0 with no interactive desktop, and on a headless Linux server there is no display. Interactive authentication needs a forwarded desktop session or a virtual display. |
| The headless browser is identifiable | Both headless modes report `HeadlessChrome`, and page script cannot change the client hints. Running the full Chromium rather than the headless shell removes the other tells, but not that one. |
| Backfill is slow by design | At most 1,000 requests per hour, so a 65 GB mailbox backfills over days. A block costs more than a slow backfill. |

## 4. The embedded protocol servers

The IMAP, POP3 and SMTP servers are implemented in this project, because no
mature permissively licensed embedded IMAP server exists for modern .NET.

| Limitation | Detail |
| --- | --- |
| IMAP4rev1 baseline, not rev2 | The server implements the rev1 command set. It does not implement `SORT`, `THREAD`, `CONDSTORE`, `QRESYNC`, `QUOTA`, `ACL` or `OBJECTID`, and does not advertise them. Clients that need them fall back to client-side behaviour. |
| A precise capability list | Advertised: `IMAP4rev1`, `ID`, `UIDPLUS`, `LITERAL+`, `IDLE`, `NAMESPACE`, `SPECIAL-USE`, `SASL-IR`, `MOVE`, `UNSELECT`, `AUTH=PLAIN`, `AUTH=LOGIN`. `STARTTLS` is advertised only on a configured plaintext listener. `ENABLE` is not advertised, and `UTF8=ACCEPT` is not advertised, so mailbox names use modified UTF-7. |
| First release is validated against Thunderbird only | Thunderbird is the client in use, and it is the most forgiving of the four. Outlook desktop, iOS Mail and Outlook mobile are validated in a later milestone, and they are the most likely source of interop pain. |
| POP3 is deferred | POP3 is built after the IMAP interop gate passes. It is not removed from the product. Its scope is decided: inbox only, `UIDL` derived from the local UID, `DELE` creates a local tombstone and never deletes on the provider, and concurrent sessions take an exclusive maildrop lock. `APOP` is not implemented, because the local credential is a salted hash and cannot produce a password-equivalent digest. |
| SMTP is a submission server | No relay, no outbound delivery, no `VRFY`, no `DSN`. |
| A parser defect is a process defect | The protocol servers, the dashboard and the synchronisation engine share one process. The listeners bind to loopback only unless the operator explicitly configures otherwise, and the command parsers are fuzzed with strict line and literal limits. |
| Interoperability is unproven until it is tested | No client has been connected yet. The milestone 5 acceptance criteria require Thunderbird; the other clients are a later gate. |

## 5. Account survival limits

These are the deliberate constraints that keep the operator's account alive.
They reduce what the bridge can do on its own, and they are the reason it is
safe to run unattended.

| Limitation | Detail |
| --- | --- |
| Login is interactive | The account has two-factor authentication, so the bridge cannot log in unattended. It enters a state that needs the operator, who completes the second factor in a headed browser. The session is then reused until the provider ends it. |
| No automatic re-login after an expiry | A failed login stops the account. Repeated wrong passwords cause an IP block keyed to the address, so a retry loop reliably turns a recoverable session expiry into an outage. The account therefore waits for the operator: the failure is written to the log once, an unchanged failure stays quiet for fifteen minutes, and the log says that the account needs a person. The recovery is `mailbridge-cli login <address>` followed by a restart of the sync service, which signs in again on its own when the account password is stored. |
| The initial archive is date-limited | The first synchronisation covers a configurable window, 12 months by default, and it is metadata-first with a paced body fetch. A full backfill is a separate, explicitly confirmed operation. |
| Forwarding covers new mail only | A rule forwards messages received after it was activated. Forwarding the archive is a separate operation with a preview, a cap and a stop control. |
| Sending is capped | At most 10 messages per hour and 50 per day per account, shared between direct sends and forwards. The excess is queued rather than dropped. |
| No unattended bulk sending | There are no automatic replies and no unattended automated sending. The provider blocks accounts for detected spam or phishing, and the published free tier limit is unknown. |
| The archive arrives slowly | A large mailbox backfills over days. A block costs hours to days, and an irregular activity block costs days plus a support-only recovery. |
| The account's inactivity clock is tracked | The dashboard shows the last human login and warns at 150 and 180 days, because a free account that is not logged into for six months may be terminated with its data erased. |

## 6. Platform and deployment limits

| Limitation | Detail |
| --- | --- |
| Headed browser in a Windows Service | Session 0 has no interactive desktop. Headless works. Interactive authentication needs a separate interactive session for the operator. |
| Linux keyring | A headless `systemd` service usually has no unlocked keyring, so the master key falls back to a `0600` key file unless `systemd` credentials are used. The protection is then the file permissions alone. |
| SQLite on network storage | WAL mode needs local disk and shared memory. A data directory on SMB or NFS misbehaves, and the service refuses to start on such a directory. |
| ARM64 | Not a target for the first release. The managed code is architecture independent, but the browser bundle and the deployment are validated on x64 only. |
| No Docker | Deliberate. Native Windows Service and systemd deployment only. |

## 7. Product scope limits

| Limitation | Detail |
| --- | --- |
| Single operator, own accounts | The product is a self-hosted tool for the operator's own accounts. It is not a hosted service for other people's mailboxes. |
| Mail only | Contacts, calendars and the provider's other data are out of scope. The provider's own export features cover them. |
| No provider rules, filters or aliases management | The bridge reads and writes mail. It does not manage the provider's rule engine. Aliases are read so that the envelope sender can be validated. |
| Search is local, not server side | `SEARCH` runs against the local index. It is not the provider's search and does not have the provider's syntax. |
| The original messages are never deleted remotely | By default and by design. A remote delete exists only as an explicit, separately authorised operator action. |
| No quota circumvention | The bridge never extends the provider's storage timers, never auto-empties Trash or Spam, and never works around the attachment limits. |
| The provider's own IMAP is preferred | Where the account has it, the protocol transport is used, because it is more faithful, more capable and less risky for the account. On a free tier account there is no such option, so the browser transport is the only one. |
| The mobile JSON API is not a default transport | The provider's own mobile API on `hsp2.mail.com` returns structured JSON instead of rendered HTML, which would be more robust to automate, but it authenticates with the official Android app's client id and a static embedded secret and spoofs the app's user agent. It is researched in [research/mailcom-mobile-api.md](research/mailcom-mobile-api.md) and recorded as an opt-in fallback only. It is not built in the first release. |
| No external relay is assumed | There is no external SMTP relay in the first release's design centre, so every outgoing message, direct or forwarded, is sent by the mail.com account itself. The send caps are therefore account survival controls rather than convenience settings. |
| The first release is one account | Multi-account support is in the design and the storage model is keyed by account from the first commit, but the first release is deliberately scoped to one account so that the end to end path is proven before the isolation is exercised. |

## 8. What is not yet known

These are open questions, not defects. Each has a way to settle it.

| Question | Settled by |
| --- | --- |
| Does the webmail expose original RFC 822 source anywhere? | The live capture, checklist step 6 |
| Does the `noscript` fallback path still serve a no-JavaScript webmail? | The live capture, checklist step 2a |
| Does the provider's mobile JSON API work for a free-tier account, and is it worth a third transport? | The live capture, checklist step 12 |
| What is the provider's actual rate limit threshold? | Observed responses during normal use. Not probed deliberately. |
| What is the real session lifetime? | Measured from login to the first login redirect |
| Does headless Chromium run reliably under a Windows Service session 0? | A deployment spike |
| Which Windows service account identity runs the service? | A maintainer decision, it determines the DPAPI scope |

## 9. Where to look for the reasoning

| Topic | Document |
| --- | --- |
| Provider behaviour, quotas, terms | [research/mailcom.md](research/mailcom.md) |
| Browser behaviour, detection, request budget | [research/browser-detection.md](research/browser-detection.md) |
| Library evaluation and blocking risks | [research/dependency-evaluation.md](research/dependency-evaluation.md) |
| Why the protocol servers are in house | [ADR-0005](decisions/ADR-0005-embedded-protocol-servers.md) |
| Why the web transport exists and what it is allowed to do | [ADR-0008](decisions/ADR-0008-compliance-posture.md), [ADR-0010](decisions/ADR-0010-browser-posture.md) |
| Why the account is protected the way it is | [ADR-0011](decisions/ADR-0011-account-survival.md) |
| How the projects fit together | [ADR-0012](decisions/ADR-0012-layering-and-project-graph.md) |
| Fidelity and transports | [ADR-0007](decisions/ADR-0007-transport-fidelity.md) |
| Storage and data preservation | [ADR-0003](decisions/ADR-0003-storage-split.md) |

## 10. Limits of the current build (milestone 2)

These are implementation gaps of the working slice in this repository, not
design decisions. Each names the observable consequence.

| Limitation | Detail |
| --- | --- |
| The browser stays open while an account synchronises | Bearer tokens are observed from the webmail application's own traffic, so the transport keeps the account's browser session open for as long as it is using it (headless by default). A Chromium process per synchronised account is alive while the service runs and is closed when the service stops. Closing it after token capture and renewing later is planned. |
| The first live sync needs the account password | With 2FA off, the headless service signs in with the password in `MAILBRIDGE_PROBE_PASSWORD`. Store it per account with `mailbridge-cli env set <address> MAILBRIDGE_PROBE_PASSWORD` or the dashboard's Environment dialog (encrypted at rest, never returned by the API); the process environment variable of the same name is the fallback. When the account has two-factor authentication, an operator runs mailbridge-cli login <address> once in a headed browser, or supplies the 6-digit code to the headless sign-in with mailbridge-cli code <email> <2facode> (or POST /api/v1/accounts/{id}/code, which the dashboard's 2FA code button calls); the bridge only types the code the operator supplied. A sign-in has to be waiting for the code, and the wait is ten minutes. The service never retries a rejected sign-in automatically. |
| First sync is deliberately slow | Every provider request goes through the request budget (the shipped appsettings.json allows 30 per minute sustained and 1,500 per hour for backfill bodies and attachments, with a 1.5 to 4 s randomised delay between requests). The shipped appsettings.json also sets Synchronization.InitialWindowDays to 0, so the whole mailbox is covered; the code default is 365 days, and a CLI sync accepts --days. A request that finds the per-minute window full waits for it to open, so a pass moves at the budget's pace until it reaches 500 new messages in a folder or the hourly backfill allowance; a full mailbox of several thousand messages takes hours rather than days. The pacing is the account survival posture: a session that is used gently survives, and a session that is hammered ends, and the bridge cannot sign in again by itself after that. |
| The provider's folder counters are not reliable | mail.com reports a total for each folder, but the number is not always the number of messages the folder holds. On the maintainer's account the Drafts folder reported 4 while it held 396 real drafts, and the Sent count lagged behind the messages that were sent. The counters are therefore only used for the mailbox total in the dashboard, and the Folders panel shows both numbers per folder. What is still missing is decided by what the synchronisation actually fetched, so a folder that is still being filled is named as such instead of being counted as complete because the provider says so. |
| The sync window is kept in memory | After a restart the worker starts its window again at now minus InitialWindowDays. Already stored messages are skipped cheaply and no message is duplicated, but messages older than that window are only fetched by an explicit sync with --days. There is no persisted per-folder cursor yet. |
| Read and flag changes are local only | Marking a message read, unread or flagged in a mail client updates the stored row and records PendingRead / PendingFlagged; no worker pushes those changes to the provider yet, so the provider's own read state is left alone. |
| A failed fetch aborts the pass, not the message | When a headers, body or attachment fetch fails, the message is not stored at all (no partial or empty message is left behind) and the pass stops with the reason. The next pass retries the same message. A message whose attachment is permanently refused by the provider therefore blocks the folder behind it until the window moves. |
| Bodies are HTML only | The provider returns the HTML rendering and no plain text alternative, so reconstructed messages carry a `text/html` part plus attachments and no `text/plain` alternative. |
| Send caps are not enforced yet | ForwardingOptions.MaxPerHour and MaxPerDay are configured but not applied by the outgoing queue worker. The queue submits one message per account at a time through the provider's compose panel. |
| An uncertain send waits for the operator | After the send control is clicked, the message is confirmed in the provider's Sent folder (retrying for about 45 seconds when the request budget defers the check). If confirmation still fails, the submission is stored as Uncertain and never resent automatically, so the operator can check Sent. There is no resolution screen or command yet. A send that needs authentication is stored as AuthenticationRequired. Sending attachments through the compose panel is refused before anything is clicked. |
| The SMTP server accepts only the account's own address | The envelope sender must equal the authenticated account address; aliases are not accepted as senders yet. |
| POP3 is not implemented | The configuration section exists but no listener is built. |
| Forwarding is not implemented; data directory migration is | The forwarding configuration exists but no rule engine is built. Moving the data directory from the dashboard's **Settings** tab copies and verifies the archive, records the new location in the per-user pointer file and leaves the old directory for a confirmed cleanup; see the rows below for its limits. |
| The dashboard and API have no authentication | They bind to loopback only. DashboardOptions.AdministratorPassword is not used. Interactive sign-in is available from the CLI, not from the dashboard. |
| Thunderbird is not yet verified against this build | The embedded IMAP and SMTP servers were exercised with the MailKit client (the end to end test). Thunderbird is the next gate. |
| No service packaging scripts | The host uses the Windows service and systemd integrations when launched as one, but no installer, unit file or deployment scripts are included. |
| Not every provider path is verified live | Folder listing, the message list, message headers and HTML bodies, attachment download, the IMAP and SMTP servers and the compose send path with its Sent folder confirmation were exercised against the real account. The provider's read-state trigger has not been exercised live yet and still needs a hands-on pass. |
| Backups can only be removed from the configured backup folder | The dashboard's **Remove** button deletes a listed archive from the configured backup folder (`<data-dir>/backups` by default) after a confirmation, and the same operation is available as `DELETE /api/v1/backups/{name}`. Only top-level `.zip` files in that folder are listed and removable; archives kept elsewhere are not touched, and there is no undo. The removal is refused while a backup or restore is running, and the current mailbox, account settings, certificates and secrets key are never affected. |
| Backups exclude the browser session, logs, the settings file and the secrets key by default | `mailbridge-cli backup create` and the dashboard's Create backup archive the database snapshot, the stored payloads and the certificates; browser profiles (which hold live session material), logs and `<data-dir>/settings.json` are not included unless requested. The per-instance encryption key `secrets/account-secrets.key` is excluded by default, so per-account environment variables restored into an instance with a different key show `readable: false` (Needs re-entry) until the value is entered again, while a same-instance restore keeps them readable. Passing `--include-secrets` to `mailbridge-cli backup create`, or ticking the dashboard's **Include the account secrets key** checkbox and confirming its warning, includes the key in the archive and marks it in the backups list; restoring that archive replaces the target's key (moving the previous key with the replaced data into the `pre-restore-<timestamp>` folder) so the backed-up environment values are readable again, but anyone with the archive can decrypt them, including the mail.com password. Passing `--include-settings` or ticking **Include dashboard settings** includes `settings/settings.json` and marks the archive **Includes settings**; restoring it replaces the target's `settings.json` (moving the previous file to the pre-restore folder), while an archive without it leaves the current settings file untouched. Archives without the key leave the target's existing key untouched. `backup restore` requires the service and dashboard to be stopped; the dashboard's restore buttons perform that stop and restart themselves around the restore, reject other API calls with HTTP 503 while restoring, and can restore from the list or from an uploaded zip. A restore replaces the database, payloads and certificates and moves any existing data to a `pre-restore-<timestamp>` folder inside the data directory unless the target is empty. The archive holds the mailbox, the account settings, the encrypted environment values, the certificate private key and, when included, the settings file, so it must be stored securely; archives with the secrets key are more sensitive because they decrypt those values. |
| Settings take effect on a service restart, except the backup folder | The **Settings** tab writes only changed keys to `<data-dir>/settings.json`. Precedence is code defaults, `appsettings.json`, `settings.json`, environment variables (`MailBridge__Section__Key`) and command line; an environment or command line override is shown read-only with its variable or option name. The backup folder and the dashboard log level apply immediately, but the sync settings and the service log level are read at service start, so the tab shows a pending restart banner until the service restarts. An invalid `settings.json` that was edited by hand is ignored at startup (with a warning in the log) instead of stopping the service, and the service replaces invalid environment values with the code default. `Browser.IdleTimeoutSeconds` is not exposed because no code reads it yet. |
| Moving the data directory is a copy, not an atomic rename | The **Move data directory** action in **Settings** stops the sync service started by the dashboard, copies the database through SQLite's online backup API plus `messages/`, `profiles/`, `secrets/`, `certs/`, `settings.json` and optionally the backup folder when it is inside the data directory, verifies database integrity, table counts and copied file counts and sizes, then writes the per-user pointer file. Log files are not copied, and paths that `appsettings.json` overrides outside the data directory stay where they are (marked **Not moved by migration**). The move refuses relative, nested, non-empty or too-small destinations, a running backup or restore, and a sync service not started by the dashboard. The old directory is left intact until the dashboard runs on the new location and the operator confirms **Delete previous data directory**; deletion refuses to touch the current data directory, the backup folder, or a path overlapping either. A large archive takes time to copy and temporarily needs that much free space on the destination drive. When the dashboard runs as a Windows service or systemd unit, it cannot restart itself and shows the restart instruction instead. |