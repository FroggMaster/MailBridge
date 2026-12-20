# Provider probe harness

Status: `VERIFIED` for the selftest pipeline (build, fake webmail, headless Chromium capture, redaction,
inventory, inspect, orphan process check). `PLANNED` / code-only for live capture mode: the live mode has
not been executed against mail.com because no authorized test account is available in this environment.
Anything the live mode discovers remains `OPEN` until a human runs it and pastes the filled checklist
(section 12) into `docs/research/mailcom.md`.

## 1. Purpose

`src/MailBridge.ProviderProbe` is a standalone .NET 10 console tool (`probe`) that drives Microsoft
Playwright plus Chromium against a webmail provider, initially mail.com, to **discover and record the
provider's real API behaviour**. Endpoint shapes for the webmail SPA are not documented and are not yet
verified, so the harness is built around one rule:

> The probe never assumes endpoints. It observes them.

Everything in the endpoint inventory comes from traffic that was actually captured in a browser session
(or from a HAR file produced by such a session). The tool contains no hard-coded mail.com URLs, no
hard-coded API paths, no provider-specific selectors, and no test credentials. The only things supplied by
the operator are the login URL (`--url`), an optional provider label (`--label`), an optional email
address for credential assistance (`--user`), and optionally the password in an environment variable.

### What it discovers

- The real login flow: login page, login request shape, token or cookie issuance, challenge/MFA steps.
- Authentication mechanism in use for API requests (`cookie`, `bearer`, `header:<name>` or `none`).
- Folder list endpoint and shape.
- Message list endpoint, including query parameters such as folder filters and incremental (`since`)
  parameters when the UI triggers them.
- Message detail, raw message source (`message/rfc822`, `.eml`, header-block `text/plain`) and attachment
  endpoints, with captured bodies and checksums saved to disk.
- Send endpoint, only when the human explicitly enables and confirms the send step.
- Session expiry signals (HTTP 401/403 responses, return to a login form or login URL).
- An authentication challenge indicator (`AUTH_CHALLENGE_DETECTED`) when the page shows visible MFA,
  CAPTCHA or verification markers.

### What it assumes

- Nothing about endpoint paths, query names, JSON keys, response shapes, or provider selectors.
- The exploration script only assumes generic English-ish UI conventions and generic HTML controls:
  visible links and buttons whose text, `href`, `aria-label` or `title` mention `folder`, `inbox`, `sent`,
  `draft`, `trash`, `archive`, `spam`, `junk`, `settings`, `compose`, `search`; a visible message row
  candidate (attributes such as `data-message-id`, row/list markup, links containing `/message`, `/mail`
  or `/read`); and detail controls mentioning `raw`, `.eml`, `download`, `original`, `source`,
  `attachment`, `attach`, `save`. If the provider uses another language or icon-only controls, the
  exploration finds less; that is recorded as a limitation, not filled in with guesses.
- All output is labelled by confidence `observed` because every inventory entry comes from captured
  traffic. The schema also allows `inferred`, reserved for later analysis layers; the probe itself does not
  currently emit inferred entries.

### What it never does

- It never logs in to any real account, registers anything, or sends email by itself. Live mode is run by
  a human with their own authorized test account.
- It never attempts to solve, bypass or automate MFA, CAPTCHA, device-trust or "security check" prompts.
  It detects visible challenge markers, logs `AUTH_CHALLENGE_DETECTED`, and waits for the human.
- It never clicks send. With `--allow-send`, a typed `SEND` confirmation is required and the human still
  clicks send in the browser.
- It never reads the password from the command line or a file. Only the `MAILBRIDGE_PROBE_PASSWORD`
  environment variable is read, and only when `--user` is given and a visible password field is found.
- It never writes secrets into emitted artifacts. Cookie values go only to `secrets/cookies.json`; the
  redactor replaces credential values with `[REDACTED:<kind>]` everywhere else.

## 2. Layout

```
src/MailBridge.ProviderProbe/
  MailBridge.ProviderProbe.csproj   net10.0 console app, AssemblyName probe
  NuGet.config                      local package source mapping (see section 3)
  Program.cs                        entry point, cancellation, hand-rolled argument parser
  Commands/
    SelftestCommand.cs              selftest drive, artifact assertions, selftest-report.json
    SelftestChecks.cs               in-repo unit checks for redactor, detector, inventory, HAR, expiry
    CaptureCommand.cs               live capture: persistent profile, login wait, exploration, send gate
    InspectCommand.cs               HAR to inventory, no browser
  Capture/
    NetworkRecorder.cs              request/response events, body capture limits, drain
    HarWriter.cs                    sanitized HAR 1.2 emission
    HarReader.cs                    HAR 1.2 reading for inspect
    ArtifactStore.cs                body classification and captured-bodies/<sha256>.<ext> storage
    ProbeArtifactWriter.cs          single emission pipeline shared by selftest and capture
    PageSignals.cs                  challenge/login/expiry detection, cookie mapping, process inspector
    GenericExplorer.cs              selector-agnostic post-login exploration
  Analysis/
    EndpointInventory.cs            EndpointInventoryEntry/Document and Markdown rendering
    InventoryBuilder.cs             grouping, path templating, auth/purpose inference, notes
  Security/
    SecretDetector.cs               sensitive header/key/field/JWT/blob heuristics
    Redactor.cs                     header, URL, JSON, form, text and MIME redaction with event log
  Fake/
    FakeWebmailServer.cs            minimal HTTP/1.1 TcpListener server for selftest
    FakeMail.cs                     HTML pages, fake messages, fake attachments, fake secrets
  Logging/
    ProbeLog.cs                     structured console logger (no Serilog)
  Model/                            records for captures, inventory, redaction and reports
```

Dependency: `Microsoft.Playwright` **1.66.1** (resolved by `dotnet add package Microsoft.Playwright` on
2026-12-20; recorded in `Directory.Packages.props`). License MIT. No Serilog, no Test framework, no
`System.CommandLine` (a small hand-rolled parser is used).

## 3. Build and browser install (Windows, pwsh)

Prerequisites:

- .NET SDK pinned to `10.0.401` by `global.json`.
- Central Package Management is enabled by `Directory.Build.props`
  (`ManagePackageVersionsCentrally=true`), so package versions live in root `Directory.Packages.props`.
- The machine-level NuGet configuration lists several package sources (nuget.org plus private GitHub
  feeds). CPM raises `NU1507` as an error when multiple sources exist without source mapping, so
  `src/MailBridge.ProviderProbe/NuGet.config` clears inherited sources for this project and adds only
  nuget.org. This file is intentionally local to the probe project; other projects in the solution must
  solve source mapping at repository level when their package set is decided.

From the repository root:

```pwsh
dotnet restore src/MailBridge.ProviderProbe
dotnet build src/MailBridge.ProviderProbe
```

The build has `TreatWarningsAsErrors=true`, `Nullable=enable`, `GenerateDocumentationFile=true` and
`EnforceCodeStyleInBuild=true` inherited from `Directory.Build.props`; it must finish with 0 warnings and
0 errors.

Install the browser once per machine (the NuGet package does not contain browsers):

```pwsh
pwsh -NoProfile -ExecutionPolicy Bypass -File src/MailBridge.ProviderProbe/bin/Debug/net10.0/playwright.ps1 install chromium
```

`playwright install --with-deps chromium` is a Linux-only OS dependency helper and is not used on
Windows; `chromium` alone is correct here.

Verified installation on 2026-12-20 with Playwright 1.66.1:

| Component | Version | Location |
| --- | --- | --- |
| Chrome for Testing (Playwright `chromium`) | 161.0.8219.4, build v1260 | `C:\Users\Dom\AppData\Local\ms-playwright\chromium-1260` |
| Chrome Headless Shell | 161.0.8219.4, build v1260 | `C:\Users\Dom\AppData\Local\ms-playwright\chromium_headless_shell-1260` |
| FFmpeg | 1013 | `C:\Users\Dom\AppData\Local\ms-playwright\ffmpeg-1013` |

The build copies a `playwright.ps1` helper into the output directory, so the install command above works
without a global tool. If the browser download fails, the code still builds; rerun the install command
(or run from a different network) before using selftest or capture.

## 4. CLI reference

```text
probe selftest [--out <dir>]
probe capture --url <login-url> --profile-dir <dir> [--headed] [--user <email>] [--wait-seconds N] [--out <dir>] [--label <name>] [--allow-send]
probe inspect --har <file.har> [--out <dir>]
probe --help
```

Run the built executable directly (`src/MailBridge.ProviderProbe/bin/Debug/net10.0/probe.exe ...`) or via
`dotnet run --project src/MailBridge.ProviderProbe -- <args>`.

| Option | Commands | Meaning |
| --- | --- | --- |
| `--out <dir>` | all | Output directory. `selftest` default: `<temp>\mailbridge-probe-selftest-<yyyyMMdd-HHmmss>`. `capture` default: `<current dir>\artifacts\probe\<label>-<yyyyMMdd-HHmmss>`. `inspect` default: print Markdown only, write nothing. |
| `--url <login-url>` | capture | Login page URL to open. Required. |
| `--profile-dir <dir>` | capture | Chromium persistent user data directory. Created if missing. Treated as sensitive. Required. |
| `--headed` | capture | Show the browser window so a human can complete login, MFA, CAPTCHA or device trust prompts. |
| `--user <email>` | capture | Optional email/username to fill in a generically located field. Password is never taken from argv. |
| `--wait-seconds N` | capture | Maximum seconds to wait for login (and challenge completion). Default 300. |
| `--label <name>` | capture | Provider label recorded in reports and inventory. Default `mail.com`. |
| `--allow-send` | capture | Enables the optional send step. Requires interactive typed `SEND` confirmation; the human sends the message manually. |
| `--har <file.har>` | inspect | HAR file to read. Required. |

Environment variable read by capture: `MAILBRIDGE_PROBE_PASSWORD` (only when `--user` is supplied).

Exit codes:

| Code | Meaning |
| --- | --- |
| 0 | Success. Selftest: every assertion passed. Capture: authenticated and artifacts written. Inspect: inventory built. |
| 1 | Failure. Selftest: one or more assertions failed. Capture: navigation failed or browser session failed. Inspect: HAR missing or unreadable. |
| 2 | Capture finished without completing login within `--wait-seconds`. Artifacts are still written. |
| 64 | Usage error (missing or invalid arguments). |
| 130 | Canceled with Ctrl+C. Partial artifacts are still written. |

Logging: structured lines go to standard error in the format
`yyyy-MM-dd HH:mm:ss.fff [PID:TID] [LEVEL] [Category] Message` with categories `Probe`, `Browser`,
`Capture`, `Redact`, `Selftest`, `Inspect`, `Explorer`, `FakeServer`. Command results (selftest summary,
inspect Markdown) go to standard output, so `probe inspect --har network.har > inventory.md` is clean.
Ctrl+C cancels the token; the browser context is closed in a `finally` block and pending artifact writes
use `CancellationToken.None` so partial data is not lost.

## 5. Selftest mode (no credentials, no internet)

`probe selftest --out <dir>` proves the capture, redaction, inventory and inspect pipeline end to end
without any real account or network access:

1. Runs in-repo unit assertions for `SecretDetector`, `Redactor`, `InventoryBuilder`, `InventoryMarkdown`,
   the `HarWriter`/`HarReader` round trip and `ExpiredAuthDetector`.
2. Starts `FakeWebmailServer` on `http://127.0.0.1:<ephemeral port>` using `TcpListener` (no URL ACL, no
   admin rights, loopback only).
3. Launches Playwright Chromium headless and drives the fake webmail with deterministic selectors:
   - `GET /login` login form (email, password, "Sign in"), `POST /api/login` returning a fake JWT and
     setting the `fake_session` cookie, then a fake challenge step (`GET /api/challenge`,
     `POST /api/challenge/verify`), then `GET /app`.
   - `GET /api/folders`, `GET /api/messages?folder=INBOX`, `GET /api/message/{id}`,
     `GET /api/message/{id}/raw` (`message/rfc822`), `GET /api/message/{id}/attachment/{n}`
     (`application/octet-stream`), `GET /api/messages?folder=INBOX&since=...` from a Refresh button,
     and `POST /api/send` from a fake compose form.
   - The fake endpoints require either `Authorization: Bearer <fake JWT>` or the `fake_session` cookie;
     the fake SPA sends both, so redaction of both header forms is exercised.
4. Runs a simulated expired session: `fetch('/api/folders?simulate=401')` produces an HTTP 401, which must
   appear as `sessionExpired: true` with an `http-status` indicator in the selftest `probe-report.json`.
   This is intentional: the selftest report is expected to show `sessionExpired: true`.
5. Runs `GenericExplorer` against the fake app to exercise the live exploration code (keyword
   enumeration, message row opening, raw/attachment detail clicks).
6. Emits the same artifacts as capture mode into `--out` (`network.har`, `endpoint-inventory.json/.md`,
   `captured-bodies/`, `probe-report.json`, `redaction-report.json`, `secrets/cookies.json`) plus
   `inspect-out/` (from `inspect` run on the generated HAR), `unit-har/unit.har` (HAR round-trip check)
   and `selftest-report.json`.
7. Asserts, among other things: all expected endpoints are in the inventory; the raw MIME body is stored
   as `.eml` and starts with a valid RFC 822 header block; attachment bytes match the expected SHA-256 and
   byte sequence; the HAR is HAR 1.2 with one entry per recorded exchange; `Authorization`, `password`,
   `token` and cookie values are redacted in the HAR, the stored login body, the reports and all
   captured bodies; the fake password, fake JWT and fake session cookie value appear in no emitted
   artifact (cookie value only in `secrets/cookies.json`); no new `chrome`/`chrome-headless-shell`
   process remains after the browser closes.

Run it:

```pwsh
$out = "$env:TEMP\mailbridge-probe-selftest"
probe.exe selftest --out $out
"exit code: $LASTEXITCODE"
```

Output ends with:

```text
SELFTEST RESULT: PASS (61 passed, 0 failed)
Artifacts: <out dir>
```

`selftest-report.json` contains `result`, `passed`, `failed`, `outDir`, `observedEndpoints`,
`inventoryEntryCount` and the full `assertions` list (`name`, `passed`, `detail`). Exit code is 0 only if
every assertion passed.

Verified on 2026-12-20 (Playwright 1.66.1, Chromium 161.0.8219.4, Windows):

- `dotnet build` in `src/MailBridge.ProviderProbe`: Build succeeded, 0 Warning(s), 0 Error(s).
- `probe.exe selftest --out C:\Users\Dom\AppData\Local\Temp\opencode\probe-selftest-final`:
  `SELFTEST RESULT: PASS (61 passed, 0 failed)`, exit code 0, about 6 seconds, 11 inventory entries,
  24 HAR entries.
- Process check after selftest: 0 Playwright Chromium / headless shell processes remained.

## 6. Live capture workflow (human operated)

**Preconditions**

- Use a mail.com account that you own and are authorized to test, ideally a dedicated test account with
  synthetic messages only (a plain text message, a message with an attachment, a sent message, a draft).
- Choose a profile directory outside the repository so an authenticated session is never committed, for
  example:
  `C:\Users\<you>\AppData\Local\MailBridge\probe-profiles\mailcom`
  The probe records this path as sensitive in `probe-report.json`. The directory persists cookies and
  local storage so the session survives restarts; delete it when you are done with the capture.
- Choose an output directory that cannot be committed. The default (`artifacts\probe\<label>-<timestamp>`)
  is covered by the repository `.gitignore` (`artifacts/`), as are `secrets/`, `*.eml` and
  `cookies*.json`. A directory outside the repository such as
  `C:\Users\<you>\AppData\Local\Temp\mailcom-capture-<date>` is also fine. Treat the entire output
  directory as confidential personal data (see section 9).
- Do not paste real mailbox content, tokens, cookies or third-party addresses into `docs/research`.
  Only the filled checklist (section 12) with secret-free facts goes into `docs/research/mailcom.md`.

**Step-by-step**

1. Run the selftest once after building to confirm the machine is ready (section 5).

2. Decide on credential assistance:
   - Recommended: pass `--user <test-account-email>` and type the password in the browser yourself. Leave
     `MAILBRIDGE_PROBE_PASSWORD` unset. The probe fills the email field, logs `pathTaken:
     "assisted-email"`, and leaves the password field to you.
   - Optional: set `$env:MAILBRIDGE_PROBE_PASSWORD = '<password>'` in the same pwsh session, pass
     `--user`, and the probe fills both fields (only if it finds a visible password field). Clear it
     afterwards with `Remove-Item Env:MAILBRIDGE_PROBE_PASSWORD`. The value is never logged, never
     written to argv or files, and never stored in artifacts.
   - Or omit `--user` and complete the whole form manually.

3. Start a headed capture:

   ```pwsh
   $profile = "$env:LOCALAPPDATA\MailBridge\probe-profiles\mailcom"
   $out = "$env:TEMP\mailcom-capture-$(Get-Date -Format yyyyMMdd-HHmmss)"
   .\src\MailBridge.ProviderProbe\bin\Debug\net10.0\probe.exe capture `
     --url https://www.mail.com/ `
     --profile-dir $profile `
     --out $out `
     --label mail.com `
     --user "<test-account-email>" `
     --headed `
     --wait-seconds 600
   ```

   Always use `--headed` for live capture: MFA, CAPTCHA and device-trust prompts need a visible window.
   The log states the target URL (redacted), output directory and profile directory.

4. Complete login manually in the Chromium window, including any password entry, MFA/TOTP, CAPTCHA or
   device-trust confirmation. If the page shows visible challenge markers (text such as "captcha",
   "verification code", "two-factor", "authenticator", "security check", or visible captcha/challenge
   elements or iframes), the probe logs:

   ```text
   AUTH_CHALLENGE_DETECTED: <markers>. Complete the challenge manually in the browser window; the probe will keep waiting.
   ```

   It does not solve or bypass anything. It keeps polling until login looks complete (no visible password
   field, and either the URL moved away from the login URL or the page shows logged-in markers such as
   `inbox`, `compose`, `sign out`, `folders`, `sent`, `drafts`), or `--wait-seconds` expires.

5. After login is detected, the probe runs the generic exploration automatically (read-mostly):
   - Waits for network idle and captures everything since navigation.
   - Enumerates visible links/buttons matching folder/inbox/sent/draft/trash/archive/spam/junk/settings/
     compose/search and clicks each distinct candidate once (max 8), returning to the previous URL when a
     click navigates away.
   - Ensures the inbox view, finds the first visible message row, opens it, then clicks up to 5 visible
     detail controls matching raw/.eml/download/original/source/attachment/attach/save (blocking
     compose/send/delete/remove/sign out/settings/reply/forward controls).
   - Captures every request and response along the way, including responses whose content type is
     `message/rfc822`, `text/plain` that starts with a header block, `application/octet-stream`, or whose
     filename ends in `.eml` or another attachment extension.
   - **No message is sent.** Do not click extra controls in the window unless you want them recorded;
     anything you do in the browser during the run is part of the capture. Keep unrelated tabs closed;
     context-level events record every page in the same browser context.

   Exploration is bounded (8 navigation clicks, 5 detail clicks, per-click 5 second timeout, network-idle
   waits of 3 to 4 seconds) and best effort; failures are logged and skipped. If it accidentally opens
   Compose or Settings it does not submit anything.

6. Optional send test: not run by default. To exercise the send flow, add `--allow-send`. The probe asks
   on the console:

   ```text
   Type SEND to enable the send step:
   ```

   Only the exact uppercase word `SEND` is accepted; anything else refuses the send step and records
   `send.allowed: false`. After confirmation the probe tries to click a generic Compose control, then
   prints instructions and waits:

   ```text
   Fill in a recipient you are authorized to send to, review the message, and SEND IT YOURSELF in the browser window. The probe will not click send.
   Press Enter here when you are done, or type SKIP and press Enter to skip the send step.
   ```

   The human fills the compose form (use a recipient you are authorized to mail, for example the test
   account itself), clicks send manually, and presses Enter in the terminal so the last network activity
   settles and is recorded. Type `SKIP` to skip. `--allow-send` is refused automatically if console input
   is redirected, because a typed confirmation is impossible.

7. Finish: wait for `Capture finished.` and `Artifacts written to <dir>`, or press Ctrl+C at any time.
   Ctrl+C cancels cleanly: the token cancels waiting and exploration at the next await, the browser context
   is closed, pending header/body reads finish (bounded timeouts), partial artifacts are written and
   `probe-report.json` has `canceled: true`. Exit codes: 0 authenticated, 2 login not completed,
   1 navigation/browser failure, 130 canceled.

8. Review the artifacts (section 7), then run `probe inspect` to re-render the inventory outside the
   browser:

   ```pwsh
   .\src\MailBridge.ProviderProbe\bin\Debug\net10.0\probe.exe inspect --har "$out\network.har" --out "$out\inspect"
   ```

9. Fill in the checklist template in section 12 from the artifacts (secret-free facts only) and paste it
   into `docs/research/mailcom.md` (for example as a new "Live probe observations (date)" subsection
   next to section 9). Keep the raw output directory and profile directory out of git.

### Session state, expiry and challenges

- The persistent profile (`--profile-dir`) is the only session storage. No `storage-state*.json` is
  written by the probe.
- `probe-report.json` records:
  - `authenticated`: whether the logged-in heuristic succeeded.
  - `authChallengeDetected` and `authChallengeDetails`: visible challenge markers observed while waiting.
  - `loginAssist`: whether `--user` was supplied, whether the email field was filled, whether a password
    field was found, whether the password was filled from `MAILBRIDGE_PROBE_PASSWORD`, and `pathTaken`
    (`human`, `assisted-email` or `assisted-email-and-password`). No values.
  - `sessionExpired` and `sessionExpiryIndicators`: evaluated after login. Any captured HTTP 401 or 403
    response becomes an `http-status` indicator; a visible password field on the page after authentication
    becomes a `login-form` indicator; a login-like URL becomes a `login-url` indicator. Each indicator
    stores the redacted URL, method, status and timestamp. 401/403 responses during the login phase itself
    are treated as failed login, not as an expired session.
- A human (or the test account) may log out or the provider may expire the session mid-capture; the probe
  keeps running, records what it can and sets `sessionExpired: true`.

## 7. Artifacts

Everything lands in `--out`:

| Artifact | Sensitive? | Contents |
| --- | --- | --- |
| `network.har` | Yes (traffic metadata, redacted credentials, captured text) | HAR 1.2 document, one entry per recorded request/response, sanitized. |
| `endpoint-inventory.json` | Low (no values, but reveals provider API surface) | Endpoint inventory document (section 8). |
| `endpoint-inventory.md` | Low | Same inventory as a GitHub flavoured Markdown table. |
| `captured-bodies/<sha256>.<ext>` | **Yes, personal data** | Response bodies up to limits: redacted JSON, HTML, text; MIME (`message/rfc822`, `.eml`, header-block `text/plain`) with header lines redacted; binary attachments verbatim. |
| `probe-report.json` | Low / metadata | Run metadata, auth and challenge status, expiry indicators, cookie names and expiry only, sensitive artifact list, exploration summary, send status, notes. |
| `redaction-report.json` | Low | Every redaction event (`location`, `target`, `kind`, `replacement`) and counts by kind. Never original values. |
| `secrets/cookies.json` | **Yes, credentials** | `sensitive: true`, warning text, and every cookie of the browser context including `name`, `value`, `domain`, `path`, `expiresUtc`, `httpOnly`, `secure`, `sameSite`. The only artifact holding cookie values. |
| `selftest-report.json` (selftest only) | Low | Assertion results and summary. |
| `<profile-dir>` (capture) | **Yes, credentials** | Persistent Chromium user data directory with authenticated session state and local storage. Outside the output directory; never commit. |

HAR notes:

- Standard HAR 1.2 fields: `log.version` (`1.2`), `log.creator` (`MailBridge.ProviderProbe` 0.1.0),
  `entries[]` with `startedDateTime`, `time`, `request` (`method`, `url`, `httpVersion`, `cookies`,
  `headers`, `queryString`, `headersSize`, `bodySize`, optional `postData`), `response` (`status`,
  `statusText`, `httpVersion`, `cookies`, `headers`, `content`, `redirectURL`, `headersSize`, `bodySize`),
  `cache`, `timings` (`send`, `wait`, `receive`).
- Custom vendor annotations use the HAR `_` prefix: `_sequence`, `_resourceType`,
  `_isNavigationRequest`, `_failure`, `_error`, `content._artifact`, `content._sha256`,
  `content._storedSizeBytes`, `content._verbatim`, `content._skipReason`, `content._textNote`.
- `request.cookies` and `response.cookies` arrays are intentionally left empty; the redacted `Cookie` and
  `Set-Cookie` headers carry `[REDACTED:cookie]`, and cookie names/expiry are in `probe-report.json`.
- `content.text` is present for captured text-ish bodies up to 65536 characters after redaction; larger
  bodies or binary bodies are referenced through `content._artifact` instead.
- `httpVersion` is recorded nominally as `HTTP/1.1`; `headersSize` is `-1` (not measured); `timings.send`
  and `timings.receive` are 0 with the whole duration in `wait`.

Captured bodies:

- Body capture limits: text-ish bodies up to 512 KiB; MIME and binary bodies up to 2 MiB; per-body read
  timeout 10 seconds. Bodies over the limit are not read; the reason is in `content._skipReason`.
- Redirects, 204 and 304 responses have no body. A body that the page abandons by navigating away before
  Playwright reads it (for example the response that triggers a redirect in page script) is recorded with
  the skip reason and `_failure` such as `net::ERR_ABORTED` instead of bytes.
- File extensions: `.json`, `.html`, `.txt`, `.xml`, `.css`, `.js`, `.csv`, `.eml` for MIME, and the
  attachment's own extension (for example `.bin`, `.pdf`) when safe, otherwise `.bin`.
- Filenames are the lowercase SHA-256 of the stored bytes plus extension. Identical bodies are stored
  once. `content._sha256` equals the hash in the filename. For redacted text bodies the hash covers the
  redacted stored bytes, not the original response; for binary attachments (`_verbatim: true`) the stored
  bytes are the original response bytes, so `_sha256` is the hash of the exact response body.

## 8. Endpoint inventory schema

`endpoint-inventory.json`:

```json
{
  "schemaVersion": 1,
  "provider": "mail.com",
  "generatedAtUtc": "2026-12-20T10:47:04+00:00",
  "source": "capture",
  "entries": [
    {
      "method": "GET",
      "path": "/api/message/{messageId}/raw",
      "host": "mail.example.test",
      "purpose": "fetch raw message",
      "auth": "bearer",
      "requestContentType": "",
      "responseContentType": "message/rfc822",
      "statusCodes": [200],
      "responseSizeBytes": 384,
      "confidence": "observed",
      "samplePathParams": ["messageId=1001"],
      "notes": "resource types: fetch; raw MIME response"
    }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `method` | Uppercase HTTP method. |
| `path` | Normalized path template. Numeric ids, UUIDs and 8 to 39 character hex ids become contextual placeholders: `{messageId}`, `{attachmentId}`, `{folderId}`, `{userId}`, `{accountId}`, `{threadId}`, `{draftId}` or `{id}` (with numeric suffix if a placeholder repeats). JWT, long blob or redacted path segments become `{token}`. Other segments stay literal. Query strings are not part of `path`. |
| `host` | Host, with `:port` when not the default port. |
| `purpose` | One short inferred phrase from method, path words and content types, for example `authenticate session`, `login page`, `fetch authentication challenge`, `verify authentication challenge`, `list folders`, `list messages`, `get message details`, `fetch raw message`, `fetch attachment`, `send message`, `page navigation`, `data query`, `submit data`. Verify these by hand; they are heuristics. |
| `auth` | Observed authentication mechanism: `bearer` (Authorization header with `Bearer ` prefix), `header:<lowercase-name>` (another Authorization scheme or an auth header such as `x-api-key`), `cookie` (non-empty Cookie header, no Authorization), `none` (no auth header observed), `unknown` (request headers unavailable, for example a HAR without headers). Priority across samples: bearer, then header:*, then cookie, then none, then unknown. |
| `requestContentType` | Distinct request media types observed, comma separated; empty string when none. Also listed as `-` in Markdown. |
| `responseContentType` | Distinct response media types observed, comma separated; empty string when none. |
| `statusCodes` | Distinct observed status codes in ascending order. |
| `responseSizeBytes` | Largest observed response body size in bytes for the endpoint (0 when unknown or bodyless). |
| `confidence` | `observed` for every entry built from captured traffic; `inferred` is allowed by the schema but not currently emitted. |
| `samplePathParams` | Up to 8 distinct `placeholder=value` samples. Values for `{token}` placeholders are always `[redacted]`. Message ids and attachment ids are kept because they are identifiers, not credentials. |
| `notes` | `; `-joined facts: `query: <names only>`, `request body keys: <top-level key names only>`, `resource types: ...`, `raw MIME response`, `binary attachment response`, `network failure or abort observed`. Values are never included. |

Grouping: entries are grouped by (method, host, path template). No query values, header values, or body
values are ever written to the inventory. Markdown rendering uses the header
`| Method | Path | Host | Purpose | Auth | Request Content-Type | Response Content-Type | Status Codes | Response Size (bytes) | Confidence | Sample Path Params | Notes |`
with a `| --- | ... |` separator, escaping `|` in cells as `\|` and rendering empty cells as `-`.

Reading artifacts, in order:

1. `endpoint-inventory.md`: the quickest overview of what the provider exposes and how each endpoint is
   authenticated. Verify purpose phrases against paths.
2. `probe-report.json`: was the session authenticated, was a challenge seen, did the session expire,
   which cookies exist (names and expiry), how many requests/bodies were captured, exploration actions.
3. `redaction-report.json`: which fields were redacted and how many times, to confirm what was treated as
   secret.
4. `network.har`: inspect individual entries with any HAR viewer or `probe inspect`; check
   `content._skipReason` for bodies that could not be captured.
5. `captured-bodies/`: raw MIME messages (`.eml`, header lines redacted), redacted JSON/text responses,
   and verbatim binary attachments.
6. `secrets/cookies.json`: only when a captured flow must be reproduced locally; treat as credentials.

## 9. Redaction rules and what is NOT redacted

### Redacted rules

Redaction is applied by one `Redactor` instance per emission in the shared pipeline, and every
replacement is logged in `redaction-report.json`. Header, URL, JSON key, form field and query parameter
names are matched case-insensitively. Replacement marker format: `[REDACTED:<kind>]`.

Kinds in use: `header`, `authorization`, `cookie`, `token`, `secret`, `password`, `session`, `api-key`,
`csrf`, `pin`, `code`, `otp`, `form`, `jwt`, `blob`, `credentials`, `query`, `json`.

Headers (in URLs too, where applicable):

- Sensitive header names: `authorization`, `proxy-authorization`, `cookie`, `set-cookie`,
  `x-auth-token`, `x-api-key`, `x-csrf-token`, plus any header name containing `token`, `secret`,
  `password` or `session` (for example `x-my-token`, `x-client-secret`, `x-password-hash`,
  `x-session-id`).
- Whole value is replaced with `[REDACTED:<kind>]` (`cookie` for Cookie/Set-Cookie, `authorization` for
  Authorization/Proxy-Authorization, `token`, `secret`, `password`, `session`, `api-key` otherwise).
- Authorization headers keep only the scheme word: `Bearer [REDACTED:authorization]`,
  `Basic [REDACTED:authorization]`. The credential is removed; the scheme is not sensitive and keeps
  `auth: bearer` detectable in `probe inspect`.
- URL valued headers `location`, `referer` and `content-location` are passed through URL redaction.
- Other header values whose entire trimmed value looks like a JWT or a long blob are replaced with
  `[REDACTED:jwt]` or `[REDACTED:blob]`.

URLs:

- Host, scheme, path structure and non-sensitive query parameters are preserved. The URL itself is never
  replaced as a whole.
- Query parameter (and fragment) names matching the sensitive JSON keys below, or the form field names
  (`password`, `pwd`, `pin`, `code`, `otp`), have their values replaced, for example
  `?folder=INBOX&token=[REDACTED:token]&page=2`.
- Query/fragment values or path segments that are JWTs become `[REDACTED:jwt]`; values or segments that
  are long blobs become `[REDACTED:blob]`.
- Embedded userinfo is replaced: `https://[REDACTED:credentials]@host/path`.

JSON bodies (request post data, JSON responses, nested objects and arrays at any depth):

- Sensitive keys, replaced with a marker string whatever the original value type: `password`, `passwd`,
  `pwd`, `token`, `access_token`, `refresh_token`, `id_token`, `secret`, `apiKey`, `api_key`,
  `authorization`, `cookie`, `sessionId`, `session_id`, `csrf`.
- String values that are JWT or long blob shaped are replaced with `[REDACTED:jwt]` or
  `[REDACTED:blob]`.
- Non-sensitive keys and values are preserved: subjects, folder names, message ids, `email`, `from`,
  `to`, `date`, `body`, `challengeId`, `expiresIn`, `tokenType`, and similar.
- Malformed JSON falls back to free-text scanning for JWT and long blob substrings.

Form bodies (`application/x-www-form-urlencoded`) and form fields:

- `password`, `pwd`, `pin`, `code`, `otp` values are redacted; sensitive key names from the JSON list
  (`token`, `csrf`, `secret`, ...) are also redacted when used as form field names; JWT and blob values
  are redacted. Field names and non-sensitive values (such as `email`, `folder`) are preserved.

Free text (HTML, script, XML, plain text, and non-JSON/form request bodies):

- Embedded JWT-shaped substrings are replaced with `[REDACTED:jwt]`.
- Embedded long blob-shaped tokens (40 or more characters from the base64/hex alphabet containing at
  least one digit) are replaced with `[REDACTED:blob]`.

MIME messages (`message/rfc822`, `.eml` filename, or `text/plain` starting with a header block):

- Only the header block (before the first blank line) is processed. Sensitive header lines and header
  values that are whole JWT/blob shapes are replaced (`Name: [REDACTED:<kind>]`); folded continuation
  lines of a redacted header are dropped. The message body after the blank line, including base64 parts,
  boundaries and attachment data, is left byte-for-byte intact.

Secret detection shapes:

- JWT: starts with `eyJ`, exactly two dots, three non-empty segments of base64url characters (padding
  allowed).
- Long blob: at least 40 characters, all from `A-Z a-z 0-9 + / = - _`, containing at least one digit.
  Requiring a digit keeps long ordinary words from matching. 39 characters or fewer never match.

### Not redacted (and why this matters)

- **URLs as a whole**, schemes, hosts, path structure, path ids, non-sensitive query parameters and their
  values.
- **HTTP methods**, status codes, timings, resource types.
- **Non-sensitive JSON keys and values**, including subjects, folder names, message ids, sender and
  recipient email addresses, dates, body text, `challengeId`, `tokenType`, `expiresIn`, `messageId`,
  `status`, and similar. This is deliberate: the harness must preserve the evidence that identifies
  message and folder semantics.
- **Request body key names** appear in inventory notes (never their values).
- **Captured message content**: raw MIME bodies (after header-line redaction), HTML/text responses (after
  JWT/blob scanning), attachment filenames in response headers, and every binary attachment stored
  verbatim in `captured-bodies/`.
- **Cookies**: names, domains, paths and expiry in `probe-report.json` and `network.har` header names;
  values only in `secrets/cookies.json`.
- **The persistent browser profile**: `--profile-dir` holds live cookies, local storage, cache and
  possibly tokens in IndexedDB or service worker storage. It is outside the redaction pipeline entirely.
- Any secret that does not match the rules above, for example a credential embedded in a MIME body, in an
  HTML attribute of a non-JWT shape, inside a JSON string value as stringified JSON, in a multipart form
  field, or in a cookie value written by the site into a page body, is not redacted.

> **Warning: captured artifacts still contain personal message content.** Redaction removes credential
> values, not mailbox content. `captured-bodies/`, `network.har`, `endpoint-inventory.*` and the browser
> profile must be treated as confidential personal data. Do not commit them, do not share them, do not
> paste their contents into documentation, issues or chat. The repository `.gitignore` covers `artifacts/`,
> `secrets/`, `*.eml`, `cookies*.json`, `browser-profiles/`, `profiles/` and `user-data-dirs/`, but keeping
> the output directory and profile directory outside the repository is safer. Delete both when the
> capture has been reviewed. Only sanitized summaries (the checklist in section 12) belong in docs.

The redaction pipeline itself is verified by the selftest: every emitted artifact is scanned for the fake
password, fake JWT and fake session cookie value, and the HAR, stored login body, probe report and
redaction report are checked for the expected `[REDACTED:...]` markers.

## 10. Known limitations

- **Live mode is unexecuted here.** No mail.com credentials exist in this environment. Live capture code
  (persistent context, login wait, challenge markers, exploration, send gate, expiry detection) is
  implemented and compiles, and the exploration code is exercised against the local fake webmail in the
  selftest, but it has not been run against the real mail.com SPA. Expect selector and timing adjustments
  after the first human run.
- **English keyword heuristics only.** Exploration matches visible text, `href`, `aria-label` and `title`
  against English keywords. Non-English UI labels, icon-only buttons, canvas-rendered controls, content
  inside cross-origin iframes, shadow DOM or closed shadow roots are invisible to the enumeration.
- **Bounded exploration.** At most 8 navigation clicks and 5 detail clicks; only the first visible message
  row; no scrolling, pagination, "load more" handling, search execution, folder creation, mark-read,
  delete, move or settings changes. The captured endpoint set is what the generic script reached, not
  every endpoint of the provider.
- **Clicks can have side effects.** Opening a message row may mark it read; opening Compose or Settings
  views may create drafts or fire preference requests. Use a dedicated test account. The explorer blocks
  send/delete/sign-out/reply/forward in detail clicks, but cannot know what arbitrary page buttons do.
- **Response body gaps.** Bodies are only captured when Playwright can read them: single responses larger
  than 512 KiB (text-ish) or 2 MiB (MIME/binary) are skipped; redirect, 204 and 304 responses have no
  body; bodies that the page abandons by navigating away before Playwright reads them are unavailable
  (observed in the selftest for the response that immediately navigates to `/app`, recorded as
  `_failure: net::ERR_ABORTED` and `_skipReason`); response bodies of fetch/XHR requests that the page
  never consumes can stall the read until the 10 second timeout, after which the body is marked
  unavailable. Real browser download responses may not expose bodies through Playwright.
- **HAR is sanitized and simplified.** `httpVersion` is nominal `HTTP/1.1`, `headersSize` is `-1`,
  `timings.send`/`receive` are 0, request/response `cookies` arrays are empty, response bodies are decoded
  as UTF-8, and query strings are parsed from the redacted URL text rather than a structured model.
  The HAR is not schema-validated beyond what the selftest checks.
- **Redaction blind spots.** Free-text and HTML capture only catches JWT and long blob shapes; key/value
  secrets in HTML or JS are not recognised. Sensitive JSON keys inside stringified JSON values are not
  recognised. `multipart/form-data` request bodies only receive JWT/blob text scanning, not field name
  redaction. MIME bodies after the header block are stored verbatim (deliberately, to keep fidelity and
  attachment checksums), so a secret inside an email body would be stored as message content. The long
  blob heuristic requires at least one digit and at least 40 characters, so shorter opaque tokens are not
  caught unless their field/header name is sensitive.
- **Login and challenge detection are heuristics.** Login is considered complete when no visible password
  field exists and either the URL changed from the initial login URL or visible text contains generic
  logged-in markers (`inbox`, `compose`, `sign out`, `folders`, `sent`, `drafts`). Single-page logins that
  keep the same URL and use other words can time out even though login succeeded (use a longer
  `--wait-seconds`, and note that artifacts are still written). A page that happens to mention those
  words while logged out could be mistaken for logged in. Challenge detection uses visible text phrases,
  URL fragments and visible captcha/challenge elements or iframes; custom challenge widgets may be
  missed. The tool only logs and waits; it never interacts with challenge widgets.
- **Expired session detection is post-hoc.** 401/403 responses and page login indicators are evaluated
  after the post-login actions complete (and after Ctrl+C cancellation), not continuously in real time.
  401/403 during the login wait is treated as failed login.
- **Send step is manual.** `--allow-send` never lets the probe click send, requires an interactive TTY
  for the typed `SEND` confirmation, and relies on the human to fill and submit the compose form. The
  generic compose trigger may not be found on providers with icon-only compose buttons; the human can
  open compose manually.
- **Cookie scope.** `secrets/cookies.json` stores every cookie visible to the context, which may include
  unrelated cookies if a reused profile directory contains them. Use a dedicated profile directory per
  capture.
- **Chromium only, Windows verified.** Only Playwright Chromium is installed. Linux would need
  `playwright install --with-deps chromium`; headless operation under a Windows Service (Session 0) is
  unverified.
- **Package restore needs source mapping for CPM.** The project-local `NuGet.config` clears inherited
  sources. If the repository later adds authenticated feeds for other projects, this file may need to be
  revisited.
- **No concurrency control for the output directory.** Two captures pointing at the same `--out` will
  overwrite files with the same names. Use distinct output directories.
- **No automatic profile cleanup.** Delete the profile directory manually when done; the probe never
  deletes profile data or artifacts.

## 11. Relationship to `docs/research/mailcom.md`

`docs/research/mailcom.md` section 9 describes the full manual observation program (noscript fallback
probe, localStorage/IndexedDB names, polling, destructive operations, session persistence tests, IMAP
comparison). The probe harness automates the network capture portion of those steps and adds repeatable
redaction and inventory. When the live probe has been run, fill in the checklist below and append it to
`docs/research/mailcom.md` as a new subsection or appendix. Keep every entry secret-free: no cookie
values, tokens, passwords, authorization headers, full URLs with sensitive query values, real third-party
addresses, or message content beyond short synthetic samples.

## 12. Live observation checklist template (blank)

Copy this block, fill it in from the `probe capture` artifacts, and paste the completed block into
`docs/research/mailcom.md`. Leave items as `NOT OBSERVED` rather than guessing.

```markdown
### Live probe observation checklist (mail.com)

- Date and time (local + UTC):
- Operator and authorization basis (own test account):
- Account tier (free / Premium) and 2FA setting:
- Probe tool: MailBridge.ProviderProbe 0.1.0, Microsoft.Playwright 1.66.1
- Browser version reported by probe-report.json:
- OS and Playwright browser build:
- Command options used (no credentials): `--url <redacted> --label mail.com --headed` plus: [ ] `--user` [ ] `--allow-send` [ ] other:
- Profile directory (path only, outside repo):
- Output directory (path only, outside repo):
- UI language observed:

#### 1. Run result

- `probe-report.json`: `authenticated` = ____, `authChallengeDetected` = ____, `sessionExpired` = ____, `canceled` = ____
- `loginAssist.pathTaken` = ____
- Number of HAR entries (`network.requestCount` / `har.valid`): ____
- Inventory endpoints (`inventoryEntryCount`): ____
- `redaction-report.json` total redactions and kinds: ____
- `selftest` run before capture: PASS / FAIL (count: ____)

#### 2. Login and challenge observations

- Login URL before redirects (redacted):
- Redirect chain (hosts and statuses only):
- Visible login form fields (labels and names only, no values):
- "Keep me logged in" style control, if any:
- Challenge observed? [ ] No [ ] MFA/TOTP [ ] CAPTCHA [ ] Device trust [ ] Other: ____
- `authChallengeDetails` markers logged by probe:
- How the human completed each challenge:
- Post-login landing URL (redacted):
- Approximate time from first navigation to authenticated state: ____ seconds
- Did the login heuristic fire correctly? [ ] Yes [ ] No (describe):

#### 3. Authentication mechanism observed

- Inventory `auth` values seen (summary): bearer = ____, header:* = ____, cookie = ____, none = ____, unknown = ____
- Authorization header scheme(s) seen (scheme only): ____
- Auth header names seen (names only): ____
- Cookie names in `probe-report.json` (names, domain, path, expiry, HttpOnly, Secure, SameSite only):
  - ____
- CSRF/anti-forgery tokens observed (header or field names only):
- Other session identifiers (names only, storage type):

#### 4. Endpoint inventory summary (from endpoint-inventory.md)

| Method | Path template | Purpose (confirmed / corrected) | Auth | Request content-type | Response content-type | Status codes | Notes |
| --- | --- | --- | --- | --- | --- | --- | --- |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |

- Purposes that were heuristics and need confirmation:
- Endpoints clearly missing from the inventory (and why the explorer did not reach them):

#### 5. Feature observations from captured traffic

- Folder list: endpoint path template, query parameters, response fields (names only):
- Message list: endpoint, folder parameter name, pagination or cursor fields, incremental (`since` style) parameter, page size:
- Message detail: endpoint, fields present (Message-ID, References, In-Reply-To, size, flags, labels):
- Raw message source: endpoint or NOT FOUND; content type (`message/rfc822` / `text/plain` header block / none); `.eml` filename if any; appears to be full RFC 822? [ ] Yes [ ] Partial [ ] No; notes:
- Attachment: endpoint path template, metadata fields, Content-Disposition, filename encoding, inline `cid:` handling:
- Send: endpoint, request fields (names only), response fields, timing to appear in Sent/Inbox, or NOT RUN:
- Search: endpoint or NOT OBSERVED:
- Settings / contacts / other hosts observed (hostnames only):
- Response headers of interest on API calls (names only; for example rate-limit, cache, CSP):

#### 6. Session expiry signals observed

- 401/403 responses captured after authentication (method + path template + status):
- Page returned to a login form or login URL during capture? [ ] No [ ] Yes (describe):
- `sessionExpired` and `sessionExpiryIndicators` from probe-report.json:
- How the provider appears to signal expiry (status code vs redirect vs login form vs JSON error code):

#### 7. Raw artifact review

- `content._skipReason` entries worth noting (method + path template + reason):
- Requests with `_failure` (method + path template + code):
- Captured bodies stored (count by extension): json ____ html ____ txt ____ eml ____ bin/other ____
- Raw MIME samples valid header blocks? [ ] Yes [ ] No (describe):
- Attachment bytes matched expected checksum? [ ] Yes [ ] No [ ] Not checked
- Any redaction gaps noticed (a value that should have been redacted but was not; do NOT paste the value): [ ] None [ ] Yes (describe the location and kind only):

#### 8. Anomalies, protections and limits

- Anti-bot / rate-limit / "unusual activity" notices:
- CAPTCHA vendor or challenge URL pattern (host only):
- Polling or background requests observed while idle (paths and approximate interval):
- Anything that looked risky or unexpected during exploration:
- Would a second capture with different starting state (empty inbox, folder with many messages, sent item, draft, attachment) add value? [ ] No [ ] Yes (why):

#### 9. Conclusions and follow-ups

- Endpoints now considered observed for the adapter design (list method + path template):
- Still unverified (requires other UI steps or account tiers):
- Impact on docs/research/mailcom.md sections 3 to 8 (what should change from UNVERIFIED to VERIFIED):
- Recommended follow-up captures or code changes to the probe:

#### 10. Sanitization confirmation

- [ ] No cookie values, tokens, passwords, authorization header values or session identifiers are written above
- [ ] No real third-party email addresses, subjects or message bodies are written above
- [ ] Raw output directory and profile directory remain outside git and will be deleted after review
- [ ] Only the sanitized summary (this checklist) is added to docs/research/mailcom.md
```
