# Browser management

Status: **Milestone 1, working design.** The provider probe harness in
[research/probe-harness.md](../research/probe-harness.md) is the first
implementation of the capture and profile handling described here.

## 1. Purpose

MailBridge talks to webmail providers through a browser. The browser layer is
responsible for everything about the browser that is not provider specific:
process lifecycle, isolated persistent profiles, session reuse, crash
detection and recovery, concurrency limits, timeouts and diagnostics.

Provider specific knowledge (which selector opens the folder list, which
request returns the message list) lives in the provider, never here. The
browser layer knows how to keep a Chromium process alive and how to talk to
it. It does not know what a folder is.

## 2. Modes

| Mode | Purpose | Browser visibility |
| --- | --- | --- |
| Headless | the default, continuous operation | none |
| Interactive | an operator completes MFA, CAPTCHA or device trust | visible window |
| Diagnostic | troubleshooting, verbose capture | visible window, optional |

Interactive and diagnostic modes are entered per operation, not by
reconfiguring the service. An operator asks for an interactive authentication
session; the service opens a visible Chromium window with that account's
profile, the operator completes the challenge, and the service continues in
headless mode afterwards using the same profile directory.

The same profile directory is used in both modes. That is what makes the
session survive the transition and survive restarts.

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
- `ChromiumSandbox` is `true` where it works, because this browser renders
  untrusted email content.

The evidence behind these choices, the mechanism of Patchright, and the
cases where a fingerprint based challenge would justify switching engines
are in [research/browser-detection.md](../research/browser-detection.md). The
decision is in
[ADR-0010](../decisions/ADR-0010-browser-posture.md).

### Request budget

The request budget is enforced in the provider adapter, not left to the call
pattern, because it is the control that matches the provider's documented
defences. The full table is in ADR-0010. The parts that belong here:

| Control | Default |
| --- | --- |
| Steady-state request rate | at most 6 requests per minute, 1.5 to 4 s randomised delay between requests, at most 15 requests in any 30 s window |
| Initial backfill | at most 1,000 requests per hour, a 30 to 60 s pause after every 50 to 100 requests |
| Inbox polling | 1 to 3 requests every 5 to 15 minutes, jittered, and not at all overnight |
| Operations in flight per account | 1 |
| Live browsers per account | 1 |
| HTTP 429 | honour `Retry-After`, otherwise at least 15 minutes, doubling per consecutive 429, capped at 6 hours |
| Consecutive failures | hard stop after 3, the account pauses until the operator resumes it |

A large historical mailbox therefore backfills over days rather than
minutes. That is deliberate: a block costs hours to days of lost
synchronisation, and an "irregular activity" block costs days and a
support-only recovery.


## 3. Profile isolation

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

## 4. Lifecycle

```text
Account enabled
  -> worker needs the provider
  -> browser manager checks for a live context for this account
       -> if none, and the concurrency budget allows, launch one
  -> provider performs the operation
  -> on idle timeout, keep the context alive for a configurable period
  -> on account disable or host shutdown, close the context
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

### Idle management

Browsers are expensive. The rules are:

- One browser per account, reused across operations. A browser is not
  relaunched per operation.
- A browser idle for longer than the configured idle timeout is closed, unless
  an operation is in flight.
- A browser is never closed and relaunched in order to "fix" a problem.
  Recovery is a crash response, not a routine action.
- The total number of live browsers is capped by a global concurrency limit
  and a per account limit of one.

### Crash detection and recovery

- The Playwright connection is monitored. A browser process exit that was not
  requested is a crash.
- On crash, the in flight operation is failed with a temporary error, the
  browser is marked dead, and the account's worker backs off before relaunching.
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

## 5. Concurrency and limits

| Limit | Default | Scope |
| --- | --- | --- |
| Live browsers | 4 | global |
| Operations per browser | 1 | per account |
| Navigation timeout | 30 s | per operation |
| Operation timeout | 120 s | per operation |
| Idle browser timeout | 15 min | per account |
| Launch retry | 3, exponential backoff | per account |

Every operation takes a cancellation token and honours it. A cancelled
operation aborts the in flight browser call rather than waiting for the
timeout.

## 6. Backoff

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

## 7. Administrator assisted authentication

### With a graphical session

The operator triggers an interactive authentication from the dashboard or the
CLI. The service opens a visible Chromium window on the account's profile. The
operator completes MFA, CAPTCHA or device trust. The service detects the
authenticated state by polling for a state change, then closes the window and
continues headless.

The service never attempts to solve or bypass a challenge. There is no
captcha solver, no automated challenge handling and no fingerprint
modification.

### Without a graphical session

A Linux server usually has no desktop. Options, in order of preference:

1. **Remote browser through a separate desktop session.** An operator opens an
   RDP, VNC or X11 forwarded session on the host and the interactive window
   appears there. This is the recommended approach for a headless server.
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

## 8. Diagnostics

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

## 9. Security rules

- No remote debugging port is opened, ever.
- Profile directories are created with restricted permissions and are treated
  as credentials.
- The browser does not run with a shared or system profile.
- The service never logs cookies, tokens, authorisation headers or passwords.
- Page content from the provider is treated as untrusted input. It is never
  rendered inside the privileged dashboard context. Email HTML is rendered
  through a sanitising path, and provider supplied markup is never injected
  into the dashboard as markup.

## 10. Known constraints

- Chromium under a Windows Service runs in session 0, which has no interactive
  desktop. Headless operation works. Interactive operation for the
  administrator assisted flow requires the interactive session to be
  available, which means an operator cannot drive an interactive
  authentication through the Windows SCM session alone. This is a real
  limitation and is documented in the deployment guide.
- A headed Chromium on a Linux server without a display server cannot start
  unless a virtual display is provided.
