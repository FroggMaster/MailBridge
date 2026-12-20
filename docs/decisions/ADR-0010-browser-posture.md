# ADR-0010: Browser automation posture and request budget

- **Status:** Accepted
- **Date:** 2026-12-20
- **Decision owners:** MailBridge maintainer
- **Amends:** commitments 6 and 7 of
  [ADR-0008](ADR-0008-compliance-posture.md)
- **Supersedes:** the "no fingerprint spoofing or anti-detection" bullet in
  section 7.3 of [research/mailcom.md](../research/mailcom.md), which was a
  research recommendation made before this question was investigated
- **Evidence:** [research/browser-detection.md](../research/browser-detection.md)

## Context

The maintainer asked for Patchright to help with bot detection, so the
question had to be answered on facts rather than assumption. Three findings
from the research determine the answer.

### 1. Patchright does have a .NET package

`Patchright` on NuGet (owner `DevEnterpriseSoftware`, Apache-2.0, 33,979
downloads, 59 GitHub stars, single maintainer) is a rebuild of
`Microsoft.Playwright` that keeps the same assembly name and namespace, so it
is a drop-in replacement rather than a plugin. Its latest NuGet version is
1.66.0 (2026-12-16); 1.66.1 exists only as a GitHub prerelease that is
explicitly not published to NuGet. `Microsoft.Playwright` is 1.66.1
(2026-12-18).

What Patchright actually changes, from the driver patch sources:

- it avoids the CDP `Runtime.enable` call per frame, which is the classic
  page-detectable leak;
- it disables the Console API entirely;
- it adds `--disable-blink-features=AutomationControlled` and removes a set
  of default Chromium switches;
- it forces the new headless mode;
- it removes the `//# sourceURL=` marker from injected scripts.

What stock `Microsoft.Playwright` 1.66.1 can reproduce from C#: the
`navigator.webdriver` half, by passing
`--disable-blink-features=AutomationControlled`. What it cannot reproduce:
the `Runtime.enable` avoidance, the Console API removal, the `sourceURL`
removal and the alternative init-script delivery. The equivalent rebrowser
patches exist for Node.js and Python only.

### 2. mail.com does not appear to use fingerprint-based bot detection

First-hand probes of the landing page, the premium login page, the login
endpoints, the webmail SPA login page and the account portal found no
DataDome, Cloudflare Bot Management, Turnstile, Akamai, PerimeterX, HUMAN,
Kasada or hCaptcha headers, cookies or scripts.

The anti-bot technology mail.com demonstrably deploys is **CaptchaFox**, and
it is on **registration**, the **contact form**, the **password reset** page
and **mail.com Search**. It is not on the password login form, and the
content security policies of `login.mail.com` and
`navigator-lxa.mail.com/login` do not currently allow the CaptchaFox or
reCAPTCHA script hosts, which makes an in-flow challenge unlikely without a
server-side change.

What mail.com does defend against, all of it behavioural or server-side:

- an IP block "usually for a few hours" after repeated wrong passwords;
- HTTP 429 responses on login;
- account blocks for "irregular activity", meaning detected spam or
  phishing;
- VPN and IP-range blocks at registration;
- automatic session termination.

None of these is affected by `navigator.webdriver`, by a headless flag or by
the `Runtime.enable` patch.

### 3. The high-value change is not a stealth patch

Playwright selects `chromium-headless-shell` when running headless with no
channel set. That binary is the most distinguishable browser build available:
empty `navigator.plugins`, no `window.chrome`, software WebGL, and a
`Notification.permission` value that contradicts the Permissions API.
Running the full Chromium in the new headless mode removes all of those.

Concurrently, the operator's actual risk is not detection. It is losing the
account. A blocked IP costs hours, an "irregular activity" block costs days
and a support-only recovery, and the free tier terminates an account that
has not been logged into for six months, with the data erased.

## Decision

### 1. The engine is configurable per account, and Patchright is one option

The browser layer keeps the engine behind `IBrowserEngine`, so the operator
can choose per account:

| Engine | Package | Use |
| --- | --- | --- |
| `playwright` | `Microsoft.Playwright` 1.66.1 | Default. Microsoft maintained, MIT |
| `patchright` | `Patchright` 1.66.0 | Optional, per account. Apache-2.0, community maintained, single maintainer |

Because both packages provide the `Microsoft.Playwright` assembly name, they
are mutually exclusive within a project. The engine is therefore selected by
a build configuration or a separate project, not by a runtime switch, and
the version is pinned.

The default is stock Playwright with the configuration below, which is
expected to be sufficient for mail.com on the evidence above. Patchright is
adopted for an account when, and only when, an observed challenge or block is
shown to be fingerprint based.

### 2. The stock Playwright configuration

```csharp
var context = await playwright.Chromium.LaunchPersistentContextAsync(
    userDataDir: absoluteProfileDir,
    new BrowserTypeLaunchPersistentContextOptions
    {
        Channel = "chromium",          // full Chromium, new headless, not the headless shell
        Headless = true,               // false in interactive mode, with Channel = "chrome"
        ChromiumSandbox = true,        // fall back to false only if the service cannot launch sandboxed
        ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
        AcceptDownloads = true,
        DownloadsPath = absolutePerAccountDownloadDir,
        Args = Array.Empty<string>()
    });
```

- `Channel = "chromium"` is the single highest value change, and it is
  enabled by default.
- The user agent is left honest. Both headless modes report `HeadlessChrome`
  in `navigator.userAgent` and in the `Sec-CH-UA` client hints, and page
  script cannot change the client hints. Overriding only the user agent
  produces a contradiction that is a stronger signal than the honest value.
- The locale and time zone are left at the machine defaults unless the
  account's region differs from the host's, in which case both are set
  consistently for that account.
- `navigator.webdriver` is left as Playwright reports it in the default
  configuration. The `--disable-blink-features=AutomationControlled` flag is
  available as a per-account option and is enabled when an account needs
  it, rather than applied everywhere on the assumption that it helps.
- `ChromiumSandbox` is `true` where it works, because this browser renders
  untrusted email content.

### 3. The request budget

The request budget is the control that matches mail.com's documented
defences, so it is enforced in the provider adapter rather than left to
individual call sites. The defaults are deliberately conservative, because
the cost of a block is hours to days of lost synchronisation.

| Control | Default |
| --- | --- |
| Automatic login attempts | 1 per operator-initiated login, 0 automatic retries |
| Login concurrency | 1 per account, 1 per egress address |
| Live browsers per account | 1 |
| Operations in flight per account | 1 |
| Steady-state request rate | at most 6 requests per minute, 1.5 to 4 s randomised delay between requests, at most 15 requests in any 30 s window |
| Initial backfill | at most 1,000 requests per hour, a 30 to 60 s pause after every 50 to 100 requests |
| Inbox polling | 1 to 3 requests every 5 to 15 minutes, jittered, and not at all overnight |
| HTTP 429 | honour `Retry-After`, otherwise at least 15 minutes, doubling per consecutive 429, capped at 6 hours; the account pauses after two consecutive 429s |
| HTTP 5xx or network error | exponential backoff with jitter: 30 s, 1 m, 2 m, 4 m, 8 m, capped at 30 m |
| IP block wording | the account stops for at least 6 hours and the operator is notified. No address change, no proxy |
| Challenge page | the account stops immediately, is marked as needing interactive authentication, and a headed browser is opened for the operator. No automatic retry |
| Session expiry | the account stops and is marked as needing interactive authentication. No automatic re-login loop |
| Consecutive failures | hard stop after 3, the account is paused until the operator resumes it |
| Browser crash loop | 3 crashes in 30 minutes pauses the account |
| Sending | at most 10 messages per hour and 50 per day per account, no bulk and no unattended automated replies |
| Human login cadence | the operator logs in normally at least monthly, and always before the six-month inactivity limit |
| Network | one stable egress address per account. No proxy, no VPN, no address rotation |
| Profile | one profile per account, never copied to another machine |

### 4. The lines that are kept, and why

These are kept for the account's sake, which is the operator's actual goal.
None of them is an obstacle to a working bridge.

- **No CAPTCHA or challenge solving.** A challenge is completed by the
  operator in a headed browser. This is also the fastest way to get an
  account terminated and its archive deleted, which is the opposite of the
  objective.
- **No second factor automation and no one-time-password secret storage.**
  The operator completes the second factor in the headed browser.
- **No user agent or client hint spoofing.** It is measurably
  counterproductive.
- **No proxy rotation or VPN.** mail.com blocks VPN use and address ranges,
  and a changed egress address reads as account takeover.
- **No copying a browser profile between accounts or between machines.**
- **No defaulting to an aggressive rate.** A faster backfill that trips a
  block finishes later than a paced one.

## Alternatives considered

**Adopt Patchright as the only engine.** Rejected for the default. It
replaces a Microsoft maintained package with a community package that has one
maintainer, lags upstream by days to weeks, has an open reliability issue
about spontaneous `TargetClosedException` failures, drops Console API
events, and changes init-script delivery in a way that interacts with
request routing. On the evidence, mail.com does not look at fingerprints, so
this buys nothing measurable and costs a dependency the operator does not
control.

**Use stock Playwright with `--disable-blink-features=AutomationControlled`
everywhere.** Rejected as a blanket default. The flag is harmless and cheap,
but the evidence says it changes nothing for mail.com, and applying a
detection-avoidance measure by default to every account is a claim the
project cannot support. It is available per account.

**Run the Python or Node Patchright package as a sidecar.** Rejected. The
sidecar would own the Chromium process and therefore the persistent profile
directory, so response interception and download streaming would move across
an IPC boundary and the existing capture code would be reimplemented. Two
runtimes would have to be shipped and patched. It is only worth it if the
.NET package is rejected for trust reasons and the `Runtime.enable` patch is
still required, which the evidence does not support.

**Override `navigator.webdriver`, `navigator.plugins` and `window.chrome`
with an init script.** Rejected. The classic property overrides are
themselves detectable, they break real feature detection in the webmail
application, and they contradict the client hints that cannot be overridden.

**Do nothing about detection and rely on pacing alone.** Rejected as
incomplete. Pacing is the primary control, but using the full Chromium build
rather than the headless shell is a free improvement, and the per-account
engine option means an observed fingerprint based challenge can be met
without a rebuild.

## Consequences

- The default deployment has one browser dependency, from Microsoft, with a
  configuration that removes the most distinguishable traits of the headless
  shell.
- The detection-avoidance capability is present and switchable per account,
  so an observed fingerprint based challenge can be answered without changing
  the architecture. It is not applied speculatively.
- The request budget is an explicit, tested part of the provider adapter
  rather than an emergent property of the call pattern. It is a testable
  contract, which means a regression that makes the bridge faster and more
  aggressive is caught.
- The budget deliberately makes a large historical backfill slow. A 65 GB
  mailbox backfills over days, not minutes. This is the correct trade for
  the operator's objective.
- The operator has a monthly human login duty. This is also what keeps the
  free tier account alive under the six-month inactivity rule, so the duty
  and the objective point the same way.
- The `Patchright` package carries an open reliability issue and a version
  lag. If it is adopted, the version is pinned and the probe harness is the
  acceptance test.

## Verification

- A test asserts that the provider adapter never exceeds the configured
  request rate, and that the jittered delay is applied between requests.
- A test asserts that a 429 response pauses the account for the computed
  interval and does not retry sooner.
- A test asserts that an expired session does not trigger an automatic
  re-login.
- A test asserts that three consecutive failures pause the account.
- A test asserts that the sending rate limiter refuses the hundredth message
  of an hour and the fifty-first of a day.
- The probe harness runs against the configured engine, so an engine change
  is validated by the same capture that validated the previous one.
