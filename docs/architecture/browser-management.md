# Browser management

Status: **Milestone 1, working design.** The provider probe harness in
[research/probe-harness.md](../research/probe-harness.md) is the first
implementation of the capture and profile handling described here.

## 1. Purpose

MailBridge uses a real browser to establish and renew authenticated sessions
with webmail providers. The browser layer is responsible for everything about
the browser that is not provider specific: process lifecycle, isolated
persistent profiles, session establishment and renewal, crash detection and
recovery, concurrency limits, timeouts and diagnostics.

The browser is not in the data path. It establishes or renews a session and
produces a credential for the transport, and it is closed as soon as it has
done so. The mail.com web transport then retrieves folders and messages over
plain HTTP with a bearer token. The decision and its evidence are in
[ADR-0013](../decisions/ADR-0013-browser-role.md) and
[research/mailcom-live-observations.md](../research/mailcom-live-observations.md).

Provider specific knowledge (which page completes the login, which request
returns the bearer token) lives in the provider, never here. The browser layer
knows how to launch a Chromium profile, drive it through a session
establishment and close it. It does not know what a folder is.

### Steady state

A running MailBridge with an authenticated account normally has no Chromium
process at all. The browser is launched only when:

- an account synchronises for the first time and holds no token;
- a token cannot be refreshed, and a new session has to be established;
- the provider's second factor has to be completed by the operator.

Each launch ends with the browser closed again once it has produced a token.
The transport's HTTP data path runs with no browser process present.

The browser layer does not notify mail clients of new mail. The per-folder
change bus in `MailBridge.Protocols` (see
[ADR-0012](../decisions/ADR-0012-layering-and-project-graph.md)) notifies
idle clients, for example IMAP clients in `IDLE`, of new mail and other
stored changes. The browser layer only produces a credential; the transport
produces stored messages; it does not implement the change bus.

## 2. Modes

| Mode | Purpose | Browser visibility |
| --- | --- | --- |
| Headless | the default, session establishment and renewal without intervention | none |
| Interactive | an operator completes MFA, CAPTCHA or device trust | visible window |
| Diagnostic | troubleshooting, verbose capture | visible window, optional |

Interactive and diagnostic modes are entered per operation, not by
reconfiguring the service. An operator asks for an interactive authentication
session; the service opens a visible Chromium window with that account's
profile, the operator completes the challenge or the second factor, and the
service obtains the token and closes the window. The two-factor
authentication flow is described in section 8.

The same profile directory is used in both modes. That is what makes the
session survive the transition and survive restarts, and what lets a later
renewal reuse the provider's session without the password.

## 3. Browser engine

The browser engine is pluggable. The layer depends on an interface, not on a
concrete driver:

```csharp
internal interface IBrowserEngine
{
    string EngineId { get; }             // "playwright", "patchright"
    Task<IBrowserSession> LaunchAsync(BrowserLaunchOptions options, CancellationToken ct);
}
```

| Engine | Package | Role |
| --- | --- | --- |
| Microsoft Playwright for .NET 1.66.1 | `Microsoft.Playwright` | Default. Microsoft maintained, MIT |
| Patchright 1.66.0 | `Patchright` | Optional, per account. Apache-2.0, community maintained, single maintainer |

Both packages provide the `Microsoft.Playwright` assembly name and namespace,
so they are mutually exclusive within a project. The engine is selected by
build configuration, not by a runtime switch, and the version is pinned.

The default configuration is the important part:

```csharp
var context = await playwright.Chromium.LaunchPersistentContextAsync(
    userDataDir: absoluteProfileDir,
    new BrowserTypeLaunchPersistentContextOptions
    {
        Channel = "chromium",          // full Chromium in new headless, not the headless shell
        Headless = true,               // false in interactive mode, with Channel = "chrome"
        ChromiumSandbox = true,        // fall back to false only if the service cannot launch sandboxed
        ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
        AcceptDownloads = true,
        DownloadsPath = absolutePerAccountDownloadDir,
        Args = Array.Empty<string>()
    });
```

- `Channel = "chromium"` matters more than any detection-avoidance measure.
  Without a channel, Playwright selects `chromium-headless-shell`, which is
  the most distinguishable browser build available: empty
  `navigator.plugins`, no `window.chrome`, software WebGL, and a
  `Notification.permission` value that contradicts the Permissions API.
- The user agent and the client hints stay honest. Both headless modes
  report `HeadlessChrome` in `navigator.userAgent` and in `Sec-CH-UA`, and
  page script cannot change the client hints, so overriding only the user
  agent creates a contradiction that is a stronger signal than the honest
  value.
- The locale and the time zone are left at the machine defaults unless the
  account's region differs from the host's, in which case both are set
  consistently for that account.
- `--disable-blink-features=AutomationControlled` is available per account
  and is not applied by default. The evidence is that mail.com does not
  evaluate fingerprints, so applying it everywhere would be a claim the
  project cannot support.
- `ChromiumSandbox` is `true` where it works, because this browser navigates
  the provider's untrusted pages during the login flow.

The evidence behind these choices, the mechanism of Patchright, and the
cases where a fingerprint based challenge would justify switching engines
are in [research/browser-detection.md](../research/browser-detection.md). The
decision is in
[ADR-0010](../decisions/ADR-0010-browser-posture.md).

### Request budget

The request budget is enforced in the provider adapter, not left to the call
pattern, because it is the control that matches the provider's documented
defences. The full table is in ADR-0010. It applies to the transport's HTTP
data requests and to the occasional session establishment alike, because it
is about what the account can absorb, not about how the requests are made.
The parts that belong here:

| Control | Default |
| --- | --- |
| Steady-state request rate | at most 6 requests per minute sustained, with a 1.5 to 4 s randomised delay between requests and at most 15 requests in any 30 s window |
| Initial backfill | at most 1,000 requests per hour, with a 30 to 60 s pause after every 50 to 100 requests |
| Inbox polling | 1 to 3 requests every 5 to 15 minutes, jittered, and not at all overnight |
| Operations in flight per account | 1 |
| Live browsers per account | 1 |
| HTTP 429 | honour `Retry-After`, otherwise at least 15 minutes, doubling per consecutive 429, capped at 6 hours; the account pauses after two consecutive 429s |
| Consecutive failures | hard stop after 3 consecutive failures, the account is paused until the operator resumes it |

A large historical mailbox therefore backfills over days rather than
minutes. That is deliberate: a block costs hours to days of lost
synchronisation, and an "irregular activity" block costs days and a
support-only recovery.


## 4. Profile isolation

Each account owns one directory:

```text
<profiles-root>/<accountId>/chromium/
```

- One account, one directory, one Chromium persistent context. Cookies, local
  storage, service workers and caches are never shared.
- The directory is treated as a credential. It contains live session material.
  It is excluded from backups, excluded from Git, and its filesystem
  permissions are restricted to the service account.
- The directory is created with restrictive permissions on Unix, and the
  containing tree is not world readable.
- The account identifier is a random identifier, not the email address, so
  that directory listings do not disclose the address.

## 5. Lifecycle

```text
Account enabled
  -> worker needs the provider
  -> transport needs a token (none held, or expired and not refreshable)
  -> browser manager checks for a live context for this account
       -> if none, and the concurrency budget allows, launch one
  -> provider completes authentication and obtains a bearer token
  -> browser closed once the token is in hand
  -> transport performs data operations over HTTP with the token
  -> on token expiry: refresh where the provider allows, otherwise request a session again
  -> on account disable or host shutdown, close any context
```

### Launch

- Chromium is launched with the persistent context pointing at the account's
  profile directory.
- Launch flags are minimal and deliberate. In particular: no remote debugging
  port is opened, and the debugging endpoint is never bound to a routable
  interface. Playwright communicates over a local pipe.
- The browser is launched with a dedicated, isolated operating system context
  where the platform offers one, so that a crashed browser cannot take down
  the service.
- The browser is closed as soon as it has produced a token, or as soon as the
  attempt has failed and been classified.

### Session lifetime

The rules are:

- One browser per account at a time. A browser is launched when a session has
  to be established or renewed, and closed as soon as it has produced a
  token.
- No browser is kept alive between sessions. In steady state there is no
  browser for an account and therefore no idle browser to time out.
- A browser is never closed and relaunched in order to "fix" a problem.
  Recovery is a crash response, not a routine action.
- The total number of live browsers is capped by a global concurrency limit
  and a per account limit of one, because several accounts can need their
  first session at the same time after a host restart.

### Crash detection and recovery

- The Playwright connection is monitored. A browser process exit that was not
  requested is a crash.
- On crash, the in flight authentication is failed with a temporary error,
  the browser is marked dead, and the account's worker backs off before
  relaunching.
- A crash loop is detected: if the same account crashes more than a configured
  number of times within a window, the account is paused and the operator is
  notified through the dashboard. The service itself keeps running.
- After a crash the profile directory is inspected. A Chromium crash can leave
  lock files behind; the manager removes only the known transient lock files
  and never touches cookies or storage.

### Orphan prevention

- The host tracks every child process id it starts.
- On graceful shutdown the manager closes every context and kills any
  remaining child process belonging to it.
- A startup sweep removes stale lock files in profile directories left by a
  previous crash.

## 6. Concurrency and limits

| Limit | Default | Scope |
| --- | --- | --- |
| Live browsers | 4 | global |
| Operations per browser | 1 | per account |
| Navigation timeout | 30 s | per operation |
| Operation timeout | 120 s | per operation |
| Launch retry | 3, exponential backoff | per account |

Every operation takes a cancellation token and honours it. A cancelled
operation aborts the in flight browser call rather than waiting for the
timeout.

## 7. Backoff

Failures are classified:

| Failure | Response |
| --- | --- |
| Navigation timeout | retry with backoff, up to the retry limit |
| Browser crashed | relaunch, then retry the operation |
| Provider returned a temporary error | retry with backoff, honouring the provider's own guidance if it exposes one |
| Provider rate limited | wait for the indicated or a computed interval, no aggressive retrying |
| Authentication challenge detected | do not retry, request interactive authentication |
| Permanent provider error | do not retry |

Backoff is exponential with jitter and a cap. There is no tight retry loop
anywhere in this layer.

## 8. Administrator assisted authentication

### Two-factor authentication flow

The account has two-factor authentication enabled, so the normal path is:

1. A session ends or a renewal needs the operator, and the account enters
   the state that needs an operator (`NeedsOperator`), with the reason shown
   in the dashboard.
2. The operator triggers an interactive authentication session from the
   dashboard or the CLI.
3. A headed Chromium window opens on that account's persistent profile
   directory.
4. The operator enters the provider password and completes the second
   factor, for mail.com a six-digit code from an authenticator app, in the
   window.
5. The service detects the authenticated state by polling for a state
   change, obtains a bearer token from the provider, closes the headed window,
   and hands the token to the transport. The transport continues on HTTP with
   no browser running.
6. The provider session in the profile is reused for later renewals until the
   provider ends it. A session ends on its own, on a password change or from
   Manage Sessions, and at that point the account returns to `NeedsOperator`
   and waits for the operator again; no automatic re-login is attempted.

The one-time-password shared secret is never stored, read or extracted by
the service. The provider password is not stored by default, and storing it
is refused for an account with two-factor authentication, because the
password alone cannot complete the login. The state machine and the login
rules are in [ADR-0011](../decisions/ADR-0011-account-survival.md).

### With a graphical session

The operator triggers an interactive authentication from the dashboard or the
CLI. The service opens a visible Chromium window on the account's profile. The
operator completes MFA, a CAPTCHA or device trust. The service detects the
authenticated state by polling for a state change, obtains the bearer token,
then closes the window and hands the token to the transport.

The service never attempts to solve or bypass a challenge. There is no
captcha solver and no automated challenge handling.

### Without a graphical session

A Windows Service runs in session 0, which has no interactive desktop, and a
Linux server usually has no desktop. The first release targets both Windows
and Linux, so headed operation for the interactive login needs a separate
interactive session on Windows, and a forwarded desktop session or a virtual
display on Linux. Options, in order of preference:

1. **A separate interactive session.** On Windows, the operator logs on to
   the host interactively, locally or through Remote Desktop, and the headed
   browser needs to run in that session. On Linux, an operator opens an RDP,
   VNC or X11 forwarded desktop session and the interactive window appears
   there. This is the recommended approach for a headless server or a Windows
   service.
2. **A local virtual display.** An Xvfb server is started for the
   interactive session. This is workable but the operator still needs to see
   the window, which means forwarding the display, so it solves the "no
   display server" problem rather than the "no operator present" problem.
3. **Manual credential entry.** The service performs the part of the login
   that it can and asks the operator to complete the remaining steps through
   the dashboard. This only works for providers whose challenge flow is
   expressible without visual input.

The service must remain fully functional in headless mode without a display
for every operation except the interactive challenge itself. Where the
platform provides no display at all, the interactive option is unavailable
and the account waits for interactive authentication until one is possible.
The transport's HTTP data path is unaffected: an account whose token can be
renewed from the profile needs neither a display nor an operator.

## 9. Diagnostics

Diagnostic mode adds:

- Verbose protocol level logging of browser actions, at debug level.
- Sanitised capture of request and response metadata, with the redaction rules
  used by the probe harness.
- A per account browser state view in the dashboard: running or not, launch
  count, last crash time, current operation.

Sensitive material is never captured: credentials, cookie values, tokens and
authorisation headers are redacted by the capture layer itself, not by the
call site.

Diagnostic captures contain message content and are treated as confidential.
They are written outside the message store, are not included in ordinary
backups, and are not served by the dashboard without an explicit operator
action.

## 10. Security rules

- No remote debugging port is opened, ever.
- Profile directories are created with restricted permissions and are treated
  as credentials.
- The browser does not run with a shared or system profile.
- The service never logs cookies, tokens, authorisation headers or passwords.
- Page content from the provider is treated as untrusted input. It is never
  rendered inside the privileged dashboard context. The dashboard shows
  message previews as plain text only in the first release; HTML preview is a
  later decision with its own sandbox and sanitiser, recorded in
  [security.md](security.md). Provider supplied markup is never injected into
  the dashboard as markup.

## 11. Known constraints

- The browser is needed only occasionally: at first synchronisation, when a
  token cannot be refreshed, and when the second factor has to be completed
  by the operator. A failure to launch the browser blocks those events only;
  an account that holds a valid token continues to synchronise over HTTP
  without a browser.
- The first release targets both Windows and Linux.
- On Windows the service runs in session 0, which has no interactive desktop.
  Headless operation works. Headed operation for the interactive login needs
  a separate interactive session, so the operator cannot drive an interactive
  authentication through the Windows Service session alone. This is a real
  limitation and is documented in the deployment guide.
- On Linux, a headed Chromium on a server without a display server cannot
  start unless a forwarded desktop session or a virtual display (Xvfb) is
  provided for the interactive login. Headless operation works without
  either.
