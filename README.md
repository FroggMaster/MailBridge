# MailBridge

MailBridge is a self-hosted bridge for using mail.com through standard local
email clients. It synchronizes a mail.com mailbox into a local archive and
serves that archive through embedded IMAP and SMTP servers.

The service is intended for accounts that need local protocol access without
using mail.com's official protocol services. The web transport currently
supports mail.com.

## Features

- Synchronizes messages, folders, attachments, and read state with mail.com.
- Publishes the local mailbox through IMAP over implicit TLS.
- Accepts outgoing mail through SMTP submission with STARTTLS and an outgoing
  queue. Outgoing attachments are not supported.
- Provides a web dashboard for account management, synchronization status,
  logs, backups, settings, and stored environment variables.
- Provides a command-line tool for account management, login, synchronization,
  backups, and status.
- Stores message metadata in SQLite and message content in a local
  content-addressed archive.
- Supports encrypted per-account environment values, including the
  `MAILBRIDGE_PROBE_PASSWORD` used during browser sign-in.
- Supports portable backups and integrity verification.

POP3 is not implemented.

## Requirements

- Windows or Linux.
- .NET SDK 10.0.401 or a later SDK accepted by the `latestFeature` roll-forward
  policy in [`global.json`](global.json).
- Chromium for the Playwright browser used by the mail.com sign-in and
  synchronization layers.

The default data directory is `%LOCALAPPDATA%\MailBridge` on Windows and
`$XDG_DATA_HOME/mailbridge` or `~/.local/share/mailbridge` on Linux. Set
`MAILBRIDGE_DATA_DIR` or pass `--data-dir <path>` to use another directory.
The dashboard can also record a per-user data-directory pointer when moving an
instance to another location.

## Build from source

From the repository root:

```powershell
dotnet restore
dotnet build MailBridge.sln -c Release --nologo
```

The executables are written to the `bin\Release\net10.0` directory of each
project. The main executables are:

- `src\MailBridge.Dashboard\bin\Release\net10.0\mailbridge-dashboard.exe`
- `src\MailBridge.Service\bin\Release\net10.0\mailbridge.exe`
- `src\MailBridge.Cli\bin\Release\net10.0\mailbridge-cli.exe`

On Linux, use the corresponding paths under `bin/Release/net10.0` without the
`.exe` suffix.

Install Chromium once after building:

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass `
  -File src\MailBridge.ProviderProbe\bin\Release\net10.0\playwright.ps1 install chromium
```

## Installation and first use

1. Build the solution and install Chromium as described above.
2. Add an account and set the password that local IMAP and SMTP clients will
   use:

   ```powershell
   $cli = "src\MailBridge.Cli\bin\Release\net10.0\mailbridge-cli.exe"
   & $cli account add you@mail.com --name "You"
   $env:MAILBRIDGE_LOCAL_PASSWORD = "choose-a-local-password"
   & $cli password set you@mail.com
   Remove-Item Env:\MAILBRIDGE_LOCAL_PASSWORD
   ```

3. Sign in to mail.com in a visible browser. Set
   `MAILBRIDGE_PROBE_PASSWORD` for the command, or store it with
   `mailbridge-cli env set`. Complete any second-factor challenge in the
   browser:

   ```powershell
   $env:MAILBRIDGE_PROBE_PASSWORD = "your-mailcom-password"
   & $cli login you@mail.com
   Remove-Item Env:\MAILBRIDGE_PROBE_PASSWORD
   ```

4. Start the dashboard:

   ```powershell
   src\MailBridge.Dashboard\bin\Release\net10.0\mailbridge-dashboard.exe
   ```

   Open <http://127.0.0.1:18080/>. The dashboard starts the synchronization
   service when it is not already running.

For convenient local start and stop commands, use the scripts in `scripts/`:

```powershell
.\scripts\startmailbridge.ps1
.\scripts\stopmailbridge.ps1
```

Both scripts accept an optional `-DataDir <path>` argument. The start script
launches the dashboard and waits for it to become ready; the dashboard starts
the synchronization service. The stop script requests a clean service shutdown
and then stops the dashboard.

### Run as an operating-system service

The synchronization service supports Windows Services and systemd. Running the
service directly starts synchronization, IMAP, and SMTP without opening the
dashboard.

On Windows, run PowerShell as Administrator and register the built executable:

```powershell
sc.exe create MailBridge `
  binPath= "`"D:\Projects\MailBridge\src\MailBridge.Service\bin\Release\net10.0\mailbridge.exe`" --data-dir `"C:\Users\YourName\AppData\Local\MailBridge`"" `
  start= auto `
  DisplayName= "MailBridge"

sc.exe start MailBridge
```

Use `sc.exe stop MailBridge` and `sc.exe delete MailBridge` to stop or remove
the service. Replace the executable and data-directory paths with the paths
used on the host.

On Linux, create `/etc/systemd/system/mailbridge.service`:

```ini
[Unit]
Description=MailBridge synchronization service
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
ExecStart=/path/to/mailbridge --data-dir /var/lib/mailbridge
Restart=on-failure
RestartSec=10

[Install]
WantedBy=multi-user.target
```

Then enable and start it:

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now mailbridge
sudo systemctl status mailbridge
```

The dashboard remains optional and can be started separately when management
or status views are needed.

An optional foreground synchronization can be started with:

```powershell
& $cli sync you@mail.com --days 7 --max 10
```

The dashboard and service bind to loopback by default. The dashboard uses port
`18080`, the service control API uses port `18081`, IMAP uses port `993`, and
SMTP submission uses port `587`. Configuration is in
`src/MailBridge.Dashboard/appsettings.json` and
`src/MailBridge.Service/appsettings.json`; per-instance overrides are stored
in `<data-dir>/settings.json`.

The dashboard and control API do not provide authentication in this build.
Keep their loopback bindings and do not expose these ports directly.

### Configure an email client

Use the local protocol password set with `mailbridge-cli password set`, not the
mail.com password.

| Service | Host | Port | Security |
| --- | --- | --- | --- |
| IMAP | `127.0.0.1` | `993` | Implicit TLS |
| SMTP submission | `127.0.0.1` | `587` | STARTTLS |

Use the full mail.com address as the username. MailBridge generates a
self-signed certificate, so the client will ask you to accept the local
certificate on first connection.

The embedded protocol behavior is covered by MailKit-based tests. Compatibility
with specific desktop clients is not guaranteed.

### Command-line reference

```text
mailbridge-cli version
mailbridge-cli status
mailbridge-cli account add <address> [--name <display name>] [--provider <provider>]
mailbridge-cli account list
mailbridge-cli account enable <address>
mailbridge-cli account disable <address>
mailbridge-cli account remove <address>
mailbridge-cli password set <address>
mailbridge-cli sync [<address>] [--max <messages per folder>] [--days <initial window>]
mailbridge-cli login <address> [--headless]
mailbridge-cli code <email> <2facode>
mailbridge-cli backup create <archive.zip> [--force] [--include-secrets] [--include-settings]
mailbridge-cli backup restore <archive.zip> [--force]
mailbridge-cli backup verify <archive.zip>
mailbridge-cli env list <address>
mailbridge-cli env set <address> <NAME>
mailbridge-cli env remove <address> <NAME>
```

Run `mailbridge-cli --help` for the same list and global options.

## Backups

Create and verify a backup with:

```powershell
& $cli backup create C:\backups\mailbridge.zip
& $cli backup verify C:\backups\mailbridge.zip
```

Backups include the SQLite database, stored messages and attachments, and
server certificates. The account secrets key and dashboard settings are
excluded by default. Use `--include-secrets` to include the key required to
decrypt stored environment values, or `--include-settings` to include
`settings.json`. Treat archives containing the secrets key as sensitive.

Stop the dashboard and synchronization service before restoring:

```powershell
& $cli backup restore C:\backups\mailbridge.zip --data-dir D:\MailBridgeData
```

## Verification

The repository includes self-checks and an end-to-end test that run without
provider credentials:

```powershell
dotnet build MailBridge.sln -c Release --nologo
src\MailBridge.Storage\bin\Release\net10.0\MailBridge.Storage.exe selftest
src\MailBridge.Protocols\bin\Release\net10.0\MailBridge.Protocols.exe selftest
src\MailBridge.Providers.MailCom\bin\Release\net10.0\MailBridge.Providers.MailCom.exe selftest
src\MailBridge.ProviderProbe\bin\Release\net10.0\probe.exe selftest --out "$env:TEMP\probe-selftest"
dotnet run --project tests\MailBridge.EndToEnd -c Release --no-build
```

## Repository layout

- `src/MailBridge.Core`: domain types, contracts, MIME, and protocol structures.
- `src/MailBridge.Storage`: SQLite metadata and content-addressed storage.
- `src/MailBridge.Sync`: synchronization engine.
- `src/MailBridge.Browser`: Playwright browser integration.
- `src/MailBridge.Providers.MailCom`: mail.com provider transport.
- `src/MailBridge.Protocols`: embedded IMAP and SMTP servers.
- `src/MailBridge.Service`: synchronization service host.
- `src/MailBridge.Dashboard`: web dashboard.
- `src/MailBridge.Cli`: command-line management tool.
- `src/MailBridge.ProviderProbe`: provider observation and diagnostics tool.
- `tests/MailBridge.EndToEnd`: integration tests.
- `docs`: architecture and operational documentation.

## License

MailBridge is licensed under the GNU General Public License v3.0
(GPL-3.0). See [`LICENSE`](LICENSE).
