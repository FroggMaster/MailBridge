# MailBridge

MailBridge is a self-hosted, cross-platform webmail bridge. It reads mail from a
webmail provider through the provider's own API, keeps a local archive of the
mailbox, and republishes that archive through embedded IMAP and SMTP servers so
ordinary email clients such as Thunderbird work with an account that has no
official protocol access.

The first supported provider is mail.com. The architecture is provider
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

**Milestone 2: a working vertical slice for a mail.com free-tier account.**
The pieces below are implemented and pass their self checks; the end to end
integration test drives the real store, the real embedded servers and MailKit
clients. A live run against the maintainer's account needs the operator to
complete the second factor once (see Quick start), so it has not been
reproduced unattended.

| Area | Status |
| --- | --- |
| Core domain, storage contracts, MIME reconstruction, IMAP envelope/body structure | Implemented |
| SQLite metadata store + content-addressed blob store with schema migrations | Implemented, 76-assertion self check |
| Synchronisation engine (whole-mailbox scan, paced by the request budget) | Implemented |
| mail.com web transport (HTTP JSON, bearer tokens) + request budget | Implemented, 16-assertion self check |
| Browser layer (persistent per-account profile, login detection, token observation) | Implemented; interactive sign-in needs a headed browser |
| Embedded IMAP4rev1 server | Implemented, verified with MailKit in the end to end test; Thunderbird not yet tested |
| Embedded SMTP submission server (queue, sender check, size limit) | Implemented, verified with MailKit in the end to end test |
| Sync service host: workers, embedded servers and loopback control API | Implemented |
| Dashboard web service: status, account actions, logs, backup/restore, environment variables | Implemented |
| Command line tool: account, password, login, env, sync, status, version, backup/restore | Implemented |
| POP3 server | Not implemented (deferred) |
| Forwarding rules, migration to another provider, full backfill workflow | Not implemented |
| Read/flag changes made in a mail client pushed to the provider | Not implemented (recorded locally as pending) |

The detailed list of what this build does not do is in
[docs/known-limitations.md](docs/known-limitations.md) (section 10).

## Requirements

- .NET SDK 10.0.401 or later in the 10.0.4xx feature band (pinned in
  `global.json`).
- Chromium for the browser layer, installed once with the Playwright script
  that ships with the probe tool (see Quick start).
- Windows x64 or Linux x64. ARM64 is not an initial target.

## Building

```powershell
dotnet restore
dotnet build -c Release
```

## Quick start

The default data directory is `%LOCALAPPDATA%\MailBridge` on Windows and
`$XDG_DATA_HOME/mailbridge` (or `~/.local/share/mailbridge`) on Linux. Every
command below accepts `--data-dir <dir>` to use another directory; the
environment variable `MAILBRIDGE_DATA_DIR` sets it too. When neither is given,
a per-user pointer file written by the dashboard's **Move data directory**
action (`%APPDATA%\MailBridge\data-directory.json` on Windows,
`$XDG_CONFIG_HOME/mailbridge/data-directory.json` or
`~/.config/mailbridge/data-directory.json` on Linux) points at the current
directory. Use the same data directory for the CLI and the service.

```powershell
# 1. Install Chromium for Playwright, once.
pwsh -NoProfile -ExecutionPolicy Bypass -File src\MailBridge.ProviderProbe\bin\Release\net10.0\playwright.ps1 install chromium

# 2. Add the account and set the local protocol password (the one Thunderbird will use).
$cli = "src\MailBridge.Cli\bin\Release\net10.0\mailbridge-cli.exe"
& $cli account add you@example.com --name "You"
$env:MAILBRIDGE_LOCAL_PASSWORD = "choose-a-local-password"
& $cli password set you@example.com
Remove-Item Env:\MAILBRIDGE_LOCAL_PASSWORD

# 3. Sign in once in a visible browser. The operator completes the second factor in the window.
#    The mail.com password can be set for this account with `env set` (see below);
#    the MAILBRIDGE_PROBE_PASSWORD process variable is used as a fallback.
$env:MAILBRIDGE_PROBE_PASSWORD = "the-mailcom-password"
& $cli login you@example.com
Remove-Item Env:\MAILBRIDGE_PROBE_PASSWORD

# 4. Optional: a bounded foreground sync before starting the service.
& $cli sync you@example.com --days 7 --max 10

# 5. Run the dashboard. It starts the sync service as a child process.
#    Dashboard: http://127.0.0.1:18080/  API: http://127.0.0.1:18080/api/v1/status
src\MailBridge.Dashboard\bin\Release\net10.0\mailbridge-dashboard.exe
```

The sync service can also be run directly with
`dotnet run --project src\MailBridge.Service -c Release`; the dashboard then
attaches to its loopback control endpoint on port 18081.

On Linux use `src/MailBridge.Cli/bin/Release/net10.0/mailbridge-cli` and
`src/MailBridge.Service/bin/Release/net10.0/mailbridge` in the same way.

### When the provider session ends

mail.com ends a webmail session after some hours. When that happens the sync
service cannot read the mailbox any more and the account is moved to the state
that needs the operator. The service never signs in again by itself, because a
retry loop after a wrong password ends in an IP block for the address.

The failure is written to the log once. An unchanged failure then stays quiet
for fifteen minutes, so the log is not filled with the same line on every pass,
and the account card in the dashboard shows the error and the state. The
recovery is:

```powershell
# Sign in again in a browser window, with the second factor if the account has one.
& $cli login you@example.com

# Restart the sync service so it signs in again with the stored password.
# The dashboard can do this with Stop and Start in the service controls.
```

A restart of the sync service on its own is enough when the account password
is stored, because the service signs in automatically with it.

### Connecting Thunderbird

| Setting | Value |
| --- | --- |
| Incoming | IMAP, `127.0.0.1`, port `993`, SSL/TLS (implicit), normal password |
| Outgoing | SMTP, `127.0.0.1`, port `587`, STARTTLS, normal password |
| Username | the full mail.com address |
| Password | the local protocol password set with `password set` |

The listeners use a generated self-signed certificate, so the client asks once
to accept the certificate exception.

### Backup and restore

`backup create` writes a portable zip containing the metadata database, every
stored message and attachment payload and the server certificates. The database
is snapshotted through SQLite's online backup API, so the backup can run while
the service is syncing. `backup verify` extracts the archive to a temporary
directory and checks every entry against its SHA-256 checksum, the manifest
counts and the database integrity. The per-instance account secrets key
(`secrets/account-secrets.key`) is left out unless `--include-secrets` is passed,
so the default archive cannot decrypt stored environment variables. The
dashboard settings file (`settings.json`) is also left out unless
`--include-settings` is passed; it is stored as `settings/settings.json` in the
archive.

```powershell
# Write and check a backup of the default data directory.
& $cli backup create C:\backups\mailbridge-2026-12-21.zip
& $cli backup verify C:\backups\mailbridge-2026-12-21.zip

# Include the account secrets key so stored environment variables survive
# restoring on another instance. The archive can then decrypt them.
& $cli backup create C:\backups\mailbridge-with-secrets.zip --include-secrets

# Include the dashboard settings file too.
& $cli backup create C:\backups\mailbridge-with-settings.zip --include-settings

# Import it on another instance: point --data-dir at that instance's directory.
& $cli backup restore C:\backups\mailbridge-2026-12-21.zip --data-dir D:\MailBridgeData
```

Stop the sync service and the dashboard before restoring; the command refuses
to run while the instance for the target data directory is answering, or while
its database is open. Restoring replaces the database, stored payloads and
certificates. If the target already holds data the restore is refused unless
`--force` is passed, and with `--force` the existing data is moved into a
`pre-restore-<timestamp>` folder inside the data directory first (logs and
browser profiles are left alone). When the archive includes the account secrets
key, the restore also replaces `<data-dir>/secrets/account-secrets.key` and moves
the previous key into the pre-restore folder, so the environment values from
the backup are readable again. An archive without the key leaves the target's
existing key untouched. When the archive includes `settings/settings.json`,
restoring replaces `<data-dir>/settings.json` and moves the previous file into
the pre-restore folder; an archive without settings leaves the current
`settings.json` untouched.

Browser profiles are not part of a backup, so a restored instance has no
signed-in session and needs `mailbridge-cli login <address>` before it can
sync; the
account rows, the local protocol password hash and the IMAP/SMTP certificate
are restored, so mail clients keep working. The archive contains the mailbox,
the account settings and the certificate private key, so store it securely; an
archive created with `--include-secrets` also contains the account secrets key,
so anyone who gets it can decrypt stored environment variables, including the
mail.com password. Use `--force` on `backup create` to overwrite an existing
archive.

The dashboard's **Backup and restore** panel drives the same archive format:

- **Create backup** starts a background backup in the configured backup folder
  (`<data-dir>/backups` by default; editable in **Settings**) and shows file
  and byte progress. Recent backups are listed with their manifest counts and
  any archive that cannot be read; backups that include the account secrets key
  are marked **Includes secrets key** and archives that include the dashboard
  settings are marked **Includes settings**. The **Include the account secrets
  key** checkbox is off by default; when it is ticked, creating a backup first
  opens a confirmation that warns the archive can decrypt stored environment
  variables, including the mail.com password. The **Include dashboard settings**
  checkbox is also off by default and needs no confirmation; it adds
  `settings/settings.json` to the next backup.
- **Restore** on a listed backup, or **Restore from file** with a zip chosen on
  the computer, first asks for confirmation. The dashboard stops the sync
  service, verifies the archive in a staging folder, moves the current
  database, stored payloads and certificates into a
  `pre-restore-<timestamp>` folder, applies the restore, applies any pending
  schema migrations and restarts the sync service if it was running before.
  Browser profiles and logs are left alone. When the selected backup includes
  the account secrets key, the confirmation warns that the restore replaces the
  local key; the previous key moves into the pre-restore folder with the old
  data and the backed-up environment variables become readable again. When the
  selected backup includes the settings file, the confirmation warns that
  restoring it replaces the current `settings.json`, with the previous file
  moved into the pre-restore folder; the dashboard re-reads the settings file
  afterwards and its log level follows on the next dashboard start.
- **Remove** on a listed backup asks for confirmation, names the archive and
  warns that the deletion is permanent. Only the archive file is deleted; the
  mailbox, account settings, certificates and secrets key are untouched. An
  archive that includes the account secrets key is marked with an extra warning,
  because removing it discards that copy of the key. The dashboard refuses the
  removal while a backup or restore is running and reports a missing archive
  instead of silently succeeding.
- While a restore runs, other dashboard API calls answer HTTP 503, and the
  dashboard's service and backup controls are disabled until the operation
  finishes. A restore that fails validation leaves the existing data in place
  and restarts the sync service. Uploaded files are saved only in the system
  temporary folder during the restore and are removed afterwards. The dashboard
  accepts uploads up to 16 GiB.

### Instance settings and the data directory

The dashboard's **Settings** tab edits the instance settings that normally live
in `appsettings.json` and writes only the keys that differ from the defaults to
`<data-dir>/settings.json` in the same `MailBridge` shape. Precedence is:
code defaults, `appsettings.json`, `<data-dir>/settings.json`, environment
variables (`MailBridge__Section__Key`) and command line arguments. A field
overridden by the environment or command line shows the effective value, the
variable or option name, and is read-only in the form; **Reset to default**
removes the key from `settings.json` so the lower source applies again.

Editable fields cover the synchronisation interval, quick poll interval, first
sync window, consecutive failure limit, request budget (requests per minute,
minimum and maximum request delay, hourly backfill budget), concurrent
browsers, browser operation timeout, the SMTP maximum message size, the log
level and the backup folder. The backup folder applies immediately; the other
service settings are read when the sync service starts, so after saving the tab
shows a **Restart sync service** banner until the service reports the new
settings fingerprint on `/control/status`. The log level defaults to **Debug**;
a change applies to the dashboard immediately and to the sync service after a
restart.

The **Storage** section shows the data directory and how it was chosen
(`--data-dir`, `MAILBRIDGE_DATA_DIR`, the pointer file, or the platform
default), the database, messages, profiles, certificates, secrets key presence,
log folder and file, and the backup folder with its archive count. Paths that
`appsettings.json` overrides outside the data directory are marked **Not moved
by migration**.

**Move data directory** copies the data directory to a new absolute path after
stopping the sync service: the database through SQLite's online backup API,
`messages/`, `profiles/`, `secrets/`, `certs/`, `settings.json` and, when the
checkbox is ticked, the backup folder if it is inside the data directory. Logs
are not copied, a backup folder configured outside the data directory stays
where it is, and the old directory is left untouched. The copy is verified
(quick_check, table counts and file counts and sizes) before the per-user
pointer file records the new directory and the previous one. The move refuses
invalid targets, a running backup or restore, and a sync service that was not
started by the dashboard. After a successful move the dashboard must be
restarted; when it is interactive the result offers **Restart dashboard now**,
which starts a new dashboard process with `--data-dir <new>` and exits, and a
running dashboard service shows the restart instruction instead. Once the
dashboard runs on the new directory, the Storage section shows the previous
directory with its size and remaining contents and a **Delete previous data
directory** action. Deletion is never automatic, needs confirmation, warns
when backup archives remain there, and refuses when the recorded path is the
current data directory, the configured backup folder, or overlaps either.

### Per-account environment variables

Sign-in inputs can be stored with an account instead of in the process
environment. `MAILBRIDGE_PROBE_PASSWORD` is the mail.com password the browser
transport fills into the sign-in form; a stored value takes precedence over a
process environment variable of the same name, which remains the fallback.

```powershell
# List names and states (values are never shown).
& $cli env list you@example.com

# Set a value: read from MAILBRIDGE_ENV_VALUE or prompted with masked input.
& $cli env set you@example.com MAILBRIDGE_PROBE_PASSWORD

# Remove a value.
& $cli env remove you@example.com MAILBRIDGE_PROBE_PASSWORD
```

The dashboard's **Environment Variables** button on an account card does the same
over `/api/v1/accounts/{id}/environment`, and its **Which variables can I set?**
help section lists the variable you can set there and what it does. The
**local protocol password**, the
password a mail client such as Thunderbird uses for the local IMAP and SMTP
servers, is separate from these variables and is set with **Set password** on
the account card (`POST /api/v1/accounts/{id}/password`, the same call as
`mailbridge-cli password set`). It is stored as a salted hash in the account
row, not as an environment value, because the protocol servers verify it on
every connection and the credential is deliberately not recoverable. The
account card's **2FA code** button supplies a second factor code to a sign-in
that is waiting for one (`POST /api/v1/accounts/{id}/code`); the code is typed
into the provider's page and never stored. Names are normalized to upper case and
may contain letters, digits and underscores, starting with a letter or
underscore. Values are encrypted at rest with AES-256-GCM using a per-instance
key stored at `<data-dir>/secrets/account-secrets.key`; the API never returns
a value. The key is left out of backups by default, so entries restored into an
instance with a different key show **Needs re-entry** (`readable: false`)
until the value is entered again. Restoring on the same instance keeps the
existing key and its values readable. Pass `--include-secrets` to `backup create`
or tick **Include the account secrets key** in the dashboard to include the key
in an archive; restoring that archive replaces the target's key and makes the
backed-up values readable again, but anyone with the archive can decrypt them,
including the mail.com password.

### What the service exposes

- `http://127.0.0.1:18080/` is the dashboard web service: account status,
  stored mail, logs, backup and restore, per-account environment variables,
  instance settings and data directory management. It starts the sync service
  when it is not running and can start, stop or restart it. The page is split
  into the tabs **Overview**, **Accounts**, **Mail**, **Backups**, **Logs** and
  **Settings**; the tab bar stays visible while the page scrolls, the arrow
  keys move between tabs, and the active tab is kept in the address bar so a
  tab can be linked or reloaded.
- The message count on the overview and account cards is the number of
  messages the mailbox holds: what the archive has and what the local mail
  server serves. It grows when mail arrives and when a backfill learns of
  mail that mail.com's counters do not count, so it is the number that is
  right. mail.com's own counters are not shown beside it, because they
  disagree with the folders they count: on the maintainer's account the Drafts
  folder is reported as 4 while it holds several hundred real drafts. The
  **Folders** panel in the **Mail** tab shows both numbers per folder and
  marks the folders where they differ, and a folder that the synchronisation
  is still filling is marked **Still fetching**, because what is missing is
  decided by what was fetched and not by the provider's counters.
- When mail.com ends the provider session, the account card says that the
  session ended and offers **Sign in again**, which restarts the sync service.
  The service signs in on its own with the stored account password; when the
  account has a second factor, the operator signs in with
  `mailbridge-cli login <address>` first.
- `http://127.0.0.1:18080/api/v1/...` is the dashboard's management API:
  status, accounts (add, remove, enable, disable, password, environment),
  folders, stored messages, queue, logs, backup and restore, a manual sync
  trigger, backup removal (`DELETE /api/v1/backups/{name}`), settings
  (`GET` and `PUT /api/v1/settings`) and storage (`GET /api/v1/storage`,
  `POST /api/v1/storage/migrate`,
  `POST /api/v1/storage/restart-dashboard`,
  `POST /api/v1/storage/cleanup-previous`). The sync
  service's own control API is on loopback port 18081 and is
  used by the dashboard. Both bind to loopback and have no authentication in
  this build; do not expose the ports.
- `src\MailBridge.Dashboard\appsettings.json` configures the dashboard port and
  whether it starts the sync service; `src\MailBridge.Service\appsettings.json`
  configures the sync interval, the interval at which the inbox and the Sent
  folder alone are polled between full passes
  (`Synchronization.QuickPollSeconds`, 15 seconds; zero turns it off), initial
  window in days, request budget, browser and protocol listeners, and the
  control endpoint. Values saved from the **Settings** tab live in
  `<data-dir>/settings.json` and override these files; environment variables and
  command line arguments override both.

### Tests and self checks

Everything runs without credentials or external network access:

```powershell
dotnet build MailBridge.sln -c Release --nologo
src\MailBridge.Storage\bin\Release\net10.0\MailBridge.Storage.exe selftest
src\MailBridge.Protocols\bin\Release\net10.0\MailBridge.Protocols.exe selftest
src\MailBridge.Providers.MailCom\bin\Release\net10.0\MailBridge.Providers.MailCom.exe selftest
src\MailBridge.ProviderProbe\bin\Release\net10.0\probe.exe selftest --out "$env:TEMP\probe-selftest"
dotnet run --project tests\MailBridge.EndToEnd -c Release --no-build
```

The end to end test starts the real SQLite store, the real blob store, the
real embedded IMAP and SMTP servers on free loopback ports and drives them with
MailKit: authentication, folder listing, message fetch byte-for-byte through
the blob store, envelope and body structure parsing, search, flag updates,
sender enforcement on SMTP and the outgoing queue.

## Layout

```text
MailBridge/
  MailBridge.sln
  src/
    MailBridge.Core/             Domain, contracts, MIME reconstruction, IMAP structure, logging, options
    MailBridge.Storage/          SQLite metadata store, blob store, migrations, self check
    MailBridge.Application/      Account services and runtime state tracker
    MailBridge.Sync/             Synchronisation engine
    MailBridge.Browser/          Playwright browser layer: profiles, login detection, token observation
    MailBridge.Providers.MailCom/ mail.com HTTP transport, request budget, transport factory, self check
    MailBridge.Protocols/        Embedded IMAP4rev1 and SMTP submission servers, self check
    MailBridge.Service/          Sync service host: workers, embedded servers, loopback control API, appsettings.json
    MailBridge.Dashboard/        Dashboard web service and static UI: status, logs, backup/restore, environment variables
    MailBridge.Cli/              Command line tool: account, login, env, backup/restore, sync
    MailBridge.ProviderProbe/    Live provider observation tool (milestone 1 and 2)
  tests/
    MailBridge.EndToEnd/         Integration test: real store + real servers + MailKit clients
  docs/                          Architecture, research, decisions, known limitations
  Directory.Build.props          Shared build settings
  Directory.Packages.props       Central package versions
  global.json                    SDK pin
```

## Documentation

Start at [docs/README.md](docs/README.md). The provider probe procedure is in
[docs/research/probe-harness.md](docs/research/probe-harness.md).

## Licence

To be decided. No third party source code has been vendored into the
repository.
