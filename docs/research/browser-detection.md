# Browser detection, Patchright and mail.com

Research date: 2026-12-20
Author: Explorer subagent
Status: desk research plus unauthenticated first-hand probes. No account was used, no login was attempted, no form was submitted, no mail was sent. No package was installed and no project file was changed.

## 0. Scope, method and confidence legend

Scope: the question "does MailBridge need Patchright, or any other anti-detection technique, to keep a free-tier mail.com account working from a .NET 10 / Microsoft.Playwright Chromium bridge?" It covers Patchright availability for .NET, the techniques available from stock Microsoft.Playwright, what mail.com actually deploys on its public surfaces, and the operational limits that keep an account healthy.

Method:
- Primary sources: GitHub REST API, NuGet v3 API (search, flat container, registration, nuspec), PyPI JSON API, npm registry, raw source files from `microsoft/playwright` tag `v1.66.1`, `Kaliiiiiiiiii-Vinyzu/patchright`, `DevEnterpriseSoftware/patchright-dotnet`, Chromium `content/child/runtime_features.cc`, `rebrowser-patches` README.
- Official docs: `playwright.dev/dotnet` (browsers, BrowserType, BrowserContext, Download, network, emulation) and mail.com / support.mail.com pages.
- First-hand probes from the research machine on 2026-12-20: plain GET/HEAD with a desktop Chrome User-Agent, redirects not followed unless stated, DNS over HTTPS via Cloudflare. Recorded inline in section 5.
- Third-party articles and community reports are labelled CROSS-REFERENCE and never treated as provider behaviour.

Confidence legend (same as `docs/research/mailcom.md`):

| Label | Meaning |
|---|---|
| VERIFIED | Stated in official documentation or source code, read from a registry API, or directly observed first-hand on 2026-12-20. |
| CROSS-REFERENCE | Read in third-party code, benchmarks or community write-ups. Second-hand. |
| INFERRED | Reasoned from verified facts plus general platform behaviour. Not directly observed. |
| UNKNOWN | No information found. |

Note on scope conflict (resolved): `docs/decisions/ADR-0008-compliance-posture.md` (commitment 4) and `docs/research/mailcom.md` (section 7.3, item 2) said "No fingerprint spoofing or anti-detection" and "no stealth plugins". Patchright is, by its own description, an anti-detection patch. The maintainer asked for it, so this document reported the facts and the options and left the decision open. The decision was taken afterwards and is recorded in `docs/decisions/ADR-0010-browser-posture.md`: a per-account engine and a request budget are available, the user agent and client hints stay honest, and challenge solving stays out of scope. The bullet in section 7.3 of `mailcom.md` has been updated accordingly.

---

## 1. Executive summary

- **Patchright does have a .NET package, but it is community-maintained, not first-party** (VERIFIED: the main Patchright README lists "the community-driven .Net Package"; NuGet package id `Patchright`, owner `DevEnterpriseSoftware`, not marked verified on NuGet, 33,979 total downloads). It is a rebuild of `Microsoft.Playwright` (same assembly name and namespace) with a patched `patchright-core` driver bundled in. Latest NuGet version is 1.66.0 (2026-12-16); 1.66.1 exists only as a GitHub prerelease and is explicitly "NOT PUBLISHED TO NUGET". Microsoft.Playwright is at 1.66.1 (2026-12-18).
- **Patchright works by patching the Playwright driver, not by injecting JavaScript into pages** (VERIFIED: patchright README and `driver_patches/*.ts`). Its headline change is avoiding the CDP `Runtime.enable` call, plus disabling the Console API, adding `--disable-blink-features=AutomationControlled`, removing `--enable-automation` and several other default switches, forcing `--headless=new`, and removing the `//# sourceURL=` marker from injected scripts. Its own README recommends headed Google Chrome (`Channel = "chrome"`, `Headless = false`), a persistent context, `ViewportSize.NoViewport`, and no custom User-Agent or headers.
- **The launch-flag half of Patchright is trivially reproducible with stock `Microsoft.Playwright` 1.66.1 from C#** (VERIFIED: `BrowserTypeLaunchOptions.Args` and `IgnoreDefaultArgs` exist in the .NET API). Playwright always passes `--remote-debugging-pipe`, and Chromium enables the `AutomationControlled` Blink feature when `--headless`, `--enable-automation` or `--remote-debugging-pipe` is present, which is why `navigator.webdriver` is `true`; adding `--disable-blink-features=AutomationControlled` turns it back to `false` (VERIFIED: Chromium `runtime_features.cc`; CROSS-REFERENCE: Castle test with Playwright). In Playwright 1.66.1 `--enable-automation` is no longer in the default switch list, so there is nothing to remove with `IgnoreDefaultArgs`.
- **The `Runtime.enable` half of Patchright is not reproducible with stock `Microsoft.Playwright` .NET** (INFERRED from source and package survey). There is no option to stop the bundled driver calling `Runtime.enable` per frame; `rebrowser-patches` and its drop-in packages exist only for Node.js and Python (VERIFIED: rebrowser README); no NuGet package or .NET port was found. Patchright is the only maintained .NET route to that patch.
- **Patchright's practical importance for mail.com is low, because mail.com shows no sign of a fingerprint-based bot manager on login or webmail** (VERIFIED first-hand 2026-12-20). No DataDome, Cloudflare, Akamai, PerimeterX, HUMAN, Kasada, Turnstile or hCaptcha headers, cookies or scripts were found on `www.mail.com`, `www.mail.com/premiumlogin`, `login.mail.com` (GET only), `navigator-lxa.mail.com/login`, `account.mail.com/ciss/login`, or the login form itself. The anti-bot technology mail.com demonstrably deploys is **CaptchaFox** (with a legacy reCAPTCHA configuration), and it is on **signup**, the **contact form**, the **password reset** page, and mail.com Search, not on the password login form.
- **mail.com's documented controls against automation are behavioural and server-side**: an IP block "usually for a few hours" after repeated wrong passwords (VERIFIED: mail.com blog), HTTP 429 `Too Many Requests` JSON errors observed on login by users (CROSS-REFERENCE), account blocks for "irregular activity" meaning detected spam/phishing (VERIFIED: support.mail.com), VPN and IP-range blocks at registration (VERIFIED), automatic session termination (VERIFIED), and Terms 8.7 forbidding scripts and "overburden" (VERIFIED: mail.com terms). None of these is affected by Patchright, `navigator.webdriver` or headless flags.
- **For a .NET bridge, the highest-value browser changes are not stealth patches**: use the new headless mode (`Channel = "chromium"`) instead of the default `chromium-headless-shell`, keep one persistent profile per account (already the design in `docs/architecture/browser-management.md`), leave the User-Agent honest, and keep locale and timezone consistent with the machine and the egress IP. The headless shell is the most distinguishable build: empty `navigator.plugins`, no `window.chrome`, software WebGL, and `Notification.permission` returning `denied` while the Permissions API says `prompt` (CROSS-REFERENCE: three independent 2026 benchmarks).
- **Do not spoof the User-Agent while headless**: both headless modes report `HeadlessChrome` in `navigator.userAgent` and in the `Sec-CH-UA` client hints, which page script cannot change; overriding only the User-Agent produces a mismatch that is a stronger signal than an honest one (CROSS-REFERENCE: Arcjet, Clearcote, RenderScreenshot). If a normal `Chrome/...` identity is required, the browser must run headed (desktop session or virtual display) with the `chrome` channel.
- **Account safety is dominated by request discipline and login discipline, not by fingerprinting**: one automatic login attempt and then stop, one browser and one operation per account, low request rate with jitter, exponential backoff that honours 429, hard stop after a small number of consecutive failures, no automatic re-login after session expiry, no IP/VPN rotation. Concrete defaults are in section 6.

---

## 2. Patchright

### 2.1 What it is

| Attribute | Value | Source |
|---|---|---|
| Driver repository | `Kaliiiiiiiiii-Vinyzu/patchright` | api.github.com |
| Description | "Undetected version of the Playwright testing and automation library" | GitHub API |
| Licence | Apache-2.0 | GitHub API, README |
| Language | TypeScript | GitHub API |
| Stars / forks / open issues | 5,485 / 266 / 3 (2026-12-20) | GitHub API |
| Created / last push | 2023-11-07 / 2026-12-18 | GitHub API |
| Latest driver release | v1.66.1, published 2026-12-18 (auto-deployed in response to a `microsoft/playwright` release) | GitHub releases API |
| Core driver package | npm `patchright-core` 1.66.1 | registry.npmjs.org |
| Node.js client | npm `patchright` 1.66.1, Node >= 20 | registry.npmjs.org |
| Python client | PyPI `patchright` 1.64.4, Python >= 3.10 (lags the driver; metadata lists Playwright source v1.64.1 and patchright-core 1.64.3) | pypi.org JSON API |
| .NET client | NuGet `Patchright` 1.66.0 (community package, see 2.3) | NuGet |
| Supported browsers | Chromium-based only; Firefox and WebKit are not supported | README |

Release cadence: the driver repository publishes a release for every Playwright release, usually within days (v1.66.0 on 2026-12-11, v1.66.1 on 2026-12-18). The README warns that "bugs due to Playwright codebase changes may occur. Fixes for these bugs might take a few days to be released."

### 2.2 What Patchright actually changes (the mechanism)

From the Patchright README and the driver patch sources in `driver_patches/`:

1. **`Runtime.enable` leak.** Stock Playwright calls CDP `Runtime.enable` per frame to learn execution-context IDs. With that domain enabled, Chromium serializes `console.*` arguments for the client, which has historically been detectable from page script (the `Error.stack` getter trick). Patchright avoids `Runtime.enable` by running JavaScript in isolated execution contexts and adds an `isolatedContext` parameter (default `true`) to `EvaluateAsync`, `EvaluateHandleAsync`, `EvaluateAllAsync` and the `EvalOnSelector*` family. The .NET patch adds the same parameter to the generated interfaces (`src/Playwright/API/Generated/*.cs`).
2. **`Console.enable` leak.** The Console API is disabled entirely, so console events do not work in Patchright. The .NET `BUGS.md` lists the affected tests.
3. **Command-flag leaks** (`chromiumSwitchesPatch.ts`). Adds `--disable-blink-features=AutomationControlled`. Removes `--enable-automation`, `--disable-popup-blocking`, `--disable-component-update`, `--disable-default-apps`, `--disable-extensions`, `--disable-client-side-phishing-detection`, `--allow-pre-commit-input`, `--disable-ipc-flooding-protection`, `--metrics-recording-only`, `--unsafely-disable-devtools-self-xss-warnings`, `--disable-back-forward-cache`, `--force-color-profile=srgb`, `--disable-background-timer-throttling`, `--disable-renderer-backgrounding`, `--disable-backgrounding-occluded-windows`; and re-enables `MediaRouter` and `ThirdPartyStoragePartitioning`. Note: the `--enable-automation` entry is absent from the `chromiumSwitches.ts` fetched at Playwright tag `v1.66.1`, so on that version the removal is a no-op; the switch that matters is the added `--disable-blink-features=AutomationControlled`.
4. **Headless mode** (`chromiumPatch.ts`). Forces `--headless=new` instead of the default `--headless`, and removes `--enable-unsafe-swiftshader`.
5. **Init scripts without `Runtime.enable`.** Patchright injects `AddInitScript` content by intercepting HTML requests with Playwright routes instead of `Page.addScriptToEvaluateOnNewDocument`. The README states these init scripts "can be detected by Timing Attacks", which the authors consider a low risk today.
6. **Other.** Removes the `//# sourceURL=` comment that Playwright appends to evaluated scripts (`ClientHelper.AddSourceUrlToScript` returns `source` unchanged in the .NET patch), supports closed shadow roots, and adds a `FocusControl` launch option.

### 2.3 .NET availability: yes, as a community package

| Question | Answer | Evidence |
|---|---|---|
| Official .NET binding from the Patchright core team? | No. The core team (Vinyzu / Kaliiiiiiiiii) ships Python and Node.js packages. | patchright README; PyPI/npm metadata |
| Is there a .NET package at all? | Yes. NuGet id `Patchright`, linked from the main README as the "_community-driven_ .Net Package" and described in patchright issue #89 as "now supported as the official community-driven .NET Patchright Package". | README; issue #89; nuget.org |
| Who maintains it? | `DevEnterpriseSoftware` (author "Werner van Deventer", GitHub `brutaldev`), repository `DevEnterpriseSoftware/patchright-dotnet`, Apache-2.0, C#. Created 2025-12-01, 59 stars, 7 forks, 1 open issue, last push 2026-12-18. | GitHub API |
| NuGet trust signals | Owner `DevEnterpriseSoftware`, `verified: false`, authors "Microsoft Corporation, patched by Werner van Deventer", 33,979 total downloads, 12 versions (1.56.0 to 1.66.0). Search for "patchright" on NuGet returns exactly one package. | NuGet search + registration API |
| Versions and dates | 1.56.0 (2025-12-03), 1.57.0 (2025-12-29), 1.58.0 (2026-02-07), 1.58.1 (2026-03-06), 1.59.0 (2026-05-14), 1.61.0 (2026-06-24), 1.62.0 (2026-08-18), 1.62.1 (2026-08-19), 1.63.0 (2026-09-20), 1.63.1 (2026-10-20), 1.64.1 (2026-10-23), 1.66.0 (2026-12-16). | NuGet registration API |
| Latest state | 1.66.0 is the newest version listed on NuGet. GitHub release v1.66.1 (2026-12-18) is marked prerelease and says "NOT PUBLISHED TO NUGET"; its `.nupkg` asset is 242,418,129 bytes. The 1.66.0 package is 241,387,541 bytes. | GitHub releases API; NuGet HEAD |
| Lag behind Microsoft.Playwright | Patchright 1.66.0 was published 2026-12-16; `Microsoft.Playwright` 1.66.1 was published 2026-12-18. Release notes for 1.64.1 state "based on Playwright .NET v1.64.1". | NuGet; dependency-evaluation.md |
| How it is built | `Patchright.cs` clones `microsoft/playwright-dotnet`, patches it, and `build_driver.js` packs the npm `patchright-core` driver instead of building `playwright-core` from source. The package bundles the driver and Node runtime for all platforms (hence about 240 MB); browsers are not included and are installed with `playwright.ps1 install`. | `Patchright.cs`, `build.ps1`, `utils/build_driver.js` diff in `patchright.patch` |
| Does it replace `Microsoft.Playwright` or sit beside it? | It replaces it. The patch sets `<PackageId>Patchright</PackageId>` but keeps `<AssemblyName>Microsoft.Playwright</AssemblyName>` and `<RootNamespace>Microsoft.Playwright</RootNamespace>`. The README says "Instead of using the Microsoft.Playwright package just install the Patchright package instead", and its examples use `using Microsoft.Playwright;`. Referencing both packages in one project would put two assemblies with the same identity in the output (INFERRED conflict; do not attempt). | `patchright.patch`; README |
| Known reliability issues | Open issue #9: after upgrading to 1.64.1 a user gets random `Microsoft.Playwright.TargetClosedException: System error` and `IsConnected` returning false while the browser is open; the reporter says downgrading to 1.63.1 resolved it. The maintainer asked for a repro on the core repository. `BUGS.md` lists known Playwright test failures: console events, WebSocket routing, `exposeFunction` inside init scripts, init scripts. README: "Deployment of new Patchright versions are not automatic (yet)". | GitHub issue #9; `BUGS.md`; README |

Licence note: the package is Apache-2.0 and is derived from MIT-licensed Playwright .NET code. Apache-2.0 is permissive, but redistributing a modified driver carries notice obligations (mark modified files, retain notices). This is a description, not legal advice.

### 2.4 Is Patchright usable from C#? The three routes

**(a) Use the NuGet package `Patchright` directly.** This is the only route that keeps the Playwright .NET API surface, including `LaunchPersistentContextAsync`, `RouteAsync`, `OnResponse`, `WaitForDownloadAsync` and `Download.SaveAsAsync`. Practicality: high, with three caveats: it is a single-maintainer package with no NuGet verification; the version tracks Playwright with a lag of days to weeks; and the patched driver drops the Console API and changes init-script delivery, which `BUGS.md` documents as behaviour differences. API changes: `EvaluateAsync`-family calls gain an optional `bool isolatedContext = true` parameter; existing call sites still compile.

**(b) Drive the Python or Node.js package as a sidecar process.** The official packages (`patchright` on PyPI 1.64.4, `patchright` on npm 1.66.1) are maintained by the core team and the Node package is on the latest driver. Practicality for MailBridge: low to medium, and it is a large architectural change:
- The sidecar owns the Chromium process and therefore the persistent profile directory; the .NET process cannot open the same `userDataDir` (Chromium allows one process per profile directory).
- Response interception and download streaming happen inside the sidecar, so the .NET side needs an IPC protocol (local socket, named pipe, or stdio JSON) that forwards commands and streams response bodies and download bytes. The existing `NetworkRecorder` and artifact store in `src/MailBridge.ProviderProbe` would have to be re-implemented on the other side of that boundary.
- Two runtimes must be shipped and patched (Python >= 3.10 or Node >= 20, plus the sidecar code), and the Python package currently lags upstream Playwright by two minor versions (1.64.4 against 1.66.1).
- It only makes sense if the .NET package is rejected for trust or maintenance reasons and the maintainer still wants the `Runtime.enable` patch.

**(c) Do not use Patchright; use stock `Microsoft.Playwright` with specific launch and context options.** Practicality: highest. It is already the referenced package (`Directory.Packages.props`: `Microsoft.Playwright` 1.66.1), it is Microsoft-maintained, MIT, and it covers everything MailBridge needs except the driver-level `Runtime.enable` patch. Section 3 explains what can and cannot be reproduced.

No other maintained community port was found: NuGet search for "patchright" returns one package, and a GitHub repository search for rebrowser/playwright .NET ports returned no results.

### 2.5 What stock Microsoft.Playwright can and cannot reproduce

| Patchright effect | Reproducible with stock Microsoft.Playwright 1.66.1 from C#? | How |
|---|---|---|
| `navigator.webdriver` is `false` | Yes | `Args = new[] { "--disable-blink-features=AutomationControlled" }` on launch or persistent context. |
| No `--enable-automation` switch | Already absent | `chromiumSwitches.ts` at tag `v1.66.1` does not contain `--enable-automation`. `IgnoreDefaultArgs` exists if a future version adds it. |
| No `Runtime.enable` CDP call | No | Hard-coded in the bundled driver; no public option. rebrowser patches are Node.js and Python only. |
| Console API disabled | No | No option. |
| No `//# sourceURL=` in evaluated scripts | No | Hard-coded in the .NET client. |
| New headless mode | Yes | `Channel = "chromium"` (bundled Chromium) or `Channel = "chrome"` (installed Google Chrome). |
| Init scripts delivered without `addScriptToEvaluateOnNewDocument` | No | `AddInitScriptAsync` uses the standard Playwright mechanism. |
| Closed shadow root access | No | Playwright locators do not pierce closed shadow roots. Not needed for mail.com as far as is known. |

---

## 3. Techniques available in C# with stock Microsoft.Playwright

Legend for "detectability effect": what a page or edge can observe. Recommendations assume the maintainer has not amended ADR-0008; items marked "only if ADR-0008 is amended" are listed because the question asked for them.

| Technique | Mechanism | Detectability effect | Risk | Recommendation |
|---|---|---|---|---|
| `--disable-blink-features=AutomationControlled` in `Args` | Disables the Blink `AutomationControlled` runtime feature that Chromium turns on for `--headless`, `--enable-automation` or `--remote-debugging-pipe` (Playwright always passes `--remote-debugging-pipe`). | `navigator.webdriver` returns `false` instead of `true`. Removes one signal; does not hide CDP, headless UA or anything else. | Low functional risk. The flag itself is a known automation marker in the process command line (not readable by page script). | Only if ADR-0008 is amended. It is the cheapest and most reliable single change. |
| `IgnoreDefaultArgs` / `IgnoreAllDefaultArgs` | `IgnoreDefaultArgs` is `IEnumerable<string>?` on `BrowserTypeLaunchOptions` and `BrowserTypeLaunchPersistentContextOptions`; `IgnoreAllDefaultArgs` is `bool?`. | Can drop defaults such as `--disable-extensions` or (in versions that add it) `--enable-automation`. | `IgnoreAllDefaultArgs = true` breaks Playwright (it drops `--remote-debugging-pipe`, `--user-data-dir` handling assumptions and more). Selective removal of `--disable-extensions` etc. can change behaviour. | Do not use on 1.66.1; `--enable-automation` is not a default there. Never set `IgnoreAllDefaultArgs`. |
| `AddInitScriptAsync` overriding `navigator.webdriver`, `navigator.plugins`, `navigator.languages`, `window.chrome` | Runs JavaScript before page scripts via `Page.addScriptToEvaluateOnNewDocument`. | The classic property overrides are themselves detectable: prototype getters vs own properties, `Object.getOwnPropertyDescriptor`, `Function.prototype.toString` on the replaced getter, `navigator.plugins` length/type checks, and the fact that the script ran before page script. Redundant for `webdriver` when the launch flag works. | Medium to high: an inconsistent or badly faked object graph is a stronger signal than the honest value, and it breaks real feature detection (for example `window.chrome` used by the SPA). Also conflicts with ADR-0008. | Do not. Fix the cause (channel, headless mode) instead of patching the symptom. |
| `Permissions.query` / `Notification.permission` | In `chromium-headless-shell`, `Notification.permission` returns `denied` even when the Permissions API reports `prompt` or `granted`, and granting `notifications` does not change it; this works in headed Chromium and with `channel: "chromium"`. | Headless shell shows an inconsistent permission state that a fingerprint script can read. | No risk if fixed by choosing the right binary; overriding the API by script would be detectable. | Use `Channel = "chromium"` or headed; do not grant `notifications` unless needed. |
| `Channel = "chromium"` (new headless) vs default `chromium-headless-shell` | Playwright picks `chromium-headless-shell` when `Headless = true` and no channel is set; `Channel = "chromium"` runs the full Chromium binary in new headless mode. Install with `playwright.ps1 install --no-shell` or a full install. | Removes shell-only tells: empty `navigator.plugins` (shell 0 vs 5 in new headless), `window.chrome` undefined, software SwiftShader WebGL, full build number in UA, `Notification.permission` inconsistency. Both modes still report `HeadlessChrome` in UA and `Sec-CH-UA`. | Slightly slower start and more memory than the shell. Requires the full Chromium download. | **Use `Channel = "chromium"` for headless operation.** Keep the shell only for throwaway tests. |
| `Channel = "chrome"`, `Headless = false` (headed) | Uses installed Google Chrome in a visible window (desktop session, or virtual display on Linux). | Normal `Chrome/...` UA and client hints, real window size, real GPU, real plugins, no `HeadlessChrome` token. | Does not work in Windows Session 0 (service) or on a Linux host without a display. Needs a desktop session for the service account. | Use for the interactive/headed mode (first login, MFA, any challenge) and, if the maintainer wants a non-headless identity for continuous sync, for the service too (documented deployment constraint). |
| `ChromiumSandbox = false` (default) and `--no-sandbox` | Playwright adds `--no-sandbox` whenever `ChromiumSandbox` is not `true`; the .NET default is `false`. | Not exposed to page JavaScript (INFERRED from Chromium architecture); no known fingerprint difference. | Security: renderer and GPU processes are unsandboxed while rendering untrusted email HTML and attachments. Stability: sandboxed Chromium can fail to start in containers or under some service accounts. | Try `ChromiumSandbox = true` on both targets and keep it if launch and mail.com flows succeed; otherwise accept the default and document it. Do not pass `--no-sandbox` manually in `Args`. |
| `LaunchPersistentContextAsync(userDataDir)` vs fresh context | Persistent context stores cookies, localStorage, IndexedDB, service workers and cache in `userDataDir`, and starts with the previous session. | Closer to a returning user: stable cookies, storage and cache. Does not change fingerprint values (canvas, WebGL, fonts come from the machine and the binary). A profile created by a fresh login and reused on the same machine is internally consistent; a copied profile on a different machine is not. | Profile directory is credential material; grows over time (cache can be hundreds of MB); one Chromium per directory (lock); Chrome 136+ refuses the default Chrome profile directory for automation, so use a dedicated directory. | **Keep the existing design**: one persistent profile per account, absolute path, never copied between machines. Optionally clear `Cache`/`Code Cache` subdirectories on idle, never cookies or storage. |
| Spoofing `UserAgent` via `BrowserNewContextOptions.UserAgent` | Replaces the `User-Agent` header and `navigator.userAgent`. | Counterproductive in headless: `Sec-CH-UA` and `navigator.userAgentData.brands` still say `HeadlessChrome`, and a `Chrome` UA with `HeadlessChrome` client hints, or a UA that disagrees with platform, locale or viewport, is a stronger bot signal than the honest value. | Medium to high. Also conflicts with ADR-0008 ("honest User-Agent") and with the project's verification tests. | Do not set `UserAgent`. Choose `Channel = "chromium"` or headed `chrome` instead. |
| `Locale`, `TimezoneId`, `ViewportSize` | Context options that Playwright applies through CDP emulation. | A locale or timezone that disagrees with the egress IP, the `Accept-Language` header or the host clock is a signal. Defaults are `en-US` and the system timezone, which on the operator's own machine are usually honest. | Low if set to match the machine; medium if set to fake a region. | Leave defaults unless the machine and the account region differ; if set, derive from the host (for example `de-DE` + `Europe/Berlin` on a German host) and keep them identical in every context for that account. |
| `SetExtraHTTPHeadersAsync` / custom `Sec-CH-UA` | Adds headers to every request. | Forging client hints that disagree with the binary is a signal; the `Sec-` headers are also checked by the server against the UA and TLS fingerprint. | Medium to high. | Do not set custom headers. |
| Proxy / VPN / IP rotation | `Proxy` option or host VPN. | New IP per session is a signal; mail.com blocks VPNs and some IP ranges at registration and the terms forbid circumvention. | High for account safety. | Do not use. One stable egress IP per account. |
| Behavioural pacing (delays, jitter, single operation at a time) | Application-level scheduling, not a Playwright option. | Reduces rate-based and behavioural scoring; does not change any fingerprint. | Low. | **Do this** (section 6). It is the control that matches mail.com's documented defences. |

---

## 4. Recommended browser configuration for mail.com

### 4.1 Baseline: stock Microsoft.Playwright 1.66.1, compliant with current ADR-0008

```csharp
using Microsoft.Playwright;

var playwright = await Playwright.CreateAsync();
var context = await playwright.Chromium.LaunchPersistentContextAsync(
    userDataDir: absoluteProfileDir,          // <profiles-root>/<accountId>/chromium
    new BrowserTypeLaunchPersistentContextOptions
    {
        Channel = "chromium",                 // new headless mode (full Chromium), not chromium-headless-shell
        Headless = true,                      // false in interactive mode, with Channel = "chrome"
        ChromiumSandbox = true,               // fall back to false only if the service cannot launch sandboxed
        ViewportSize = new ViewportSize { Width = 1920, Height = 1080 }, // headless; use ViewportSize.NoViewport when Headless = false
        Locale = null,                        // leave Playwright default (en-US) unless host/account region differ
        TimezoneId = null,                    // leave system timezone
        UserAgent = null,                     // honest UA; never override while headless
        AcceptDownloads = true,
        DownloadsPath = absolutePerAccountDownloadDir,
        Args = Array.Empty<string>()          // no custom flags
    });
```

Concrete values and why:

| Setting | Value | Why |
|---|---|---|
| Channel (headless) | `"chromium"` | Full Chromium in new headless mode. Removes the shell-only tells listed in section 3. Requires full Chromium: `pwsh playwright.ps1 install --no-shell` (or a full install). |
| Channel (interactive / headed) | `"chrome"` | Real Google Chrome, normal `Chrome/...` UA. Playwright installs Chrome with `pwsh playwright.ps1 install chrome`, or use the system install. |
| Headless | `true` for continuous sync; `false` only in the interactive session | Headed is the only way to get a non-`HeadlessChrome` identity without spoofing. In a Windows Service (Session 0) or headless Linux host, headed requires a desktop session or a virtual display. |
| User-Agent | unset | Do not override. Both headless modes report `HeadlessChrome`; that is the honest value. |
| ViewportSize | 1920x1080 headless; `ViewportSize.NoViewport` headed | A common desktop resolution when headless; the real window size when headed. |
| Locale / TimezoneId | unset unless host and account region differ | Defaults match the machine. If the operator runs on a host whose timezone or locale differs from the account's usual region, set both to the host's values consistently. |
| Args | none | No `--disable-blink-features=AutomationControlled`, no `--no-sandbox`, no `--headless=new` (the channel option selects new headless; passing the flag in `Args` duplicates Playwright's own `--headless`). |
| ChromiumSandbox | `true` if it launches; else default (`false` adds `--no-sandbox`) | Untrusted email HTML is rendered in this browser. |
| IgnoreDefaultArgs | not used | `--enable-automation` is not in Playwright 1.66.1 defaults. |
| Persistent profile | one absolute directory per account | Already specified in `docs/architecture/browser-management.md` section 4. |
| Downloads | `AcceptDownloads = true`, per-account `DownloadsPath` | Playwright deletes downloaded files when the context closes; use `page.WaitForDownloadAsync()` + `download.SaveAsAsync(path)` (or `download.CreateReadStreamAsync()` to stream) before the context closes. |
| Response interception | `page.OnResponse` for read-only capture; `page.RouteAsync` only where needed | `OnResponse` does not alter requests. `RouteAsync` adds latency and, under Patchright, shares the route pipeline with init-script injection. |

### 4.2 Anti-detection variant (only if the maintainer amends ADR-0008)

Two implementations, both already described above:

- **Patchright NuGet package.** Replace the `Microsoft.Playwright` package reference with `Patchright` 1.66.0 (pinned), keep the same namespace and code, and add `using Microsoft.Playwright;`. Per the Patchright .NET README, the recommended configuration is `Channel = "chrome"`, `Headless = false`, `ViewportSize = ViewportSize.NoViewport`, persistent context, and no custom headers or User-Agent. In headless mode the patched driver forces `--headless=new` and adds `--disable-blink-features=AutomationControlled` itself. Expect console events to stop working, expect the `isolatedContext` parameter on evaluate calls, and pin the version: 1.66.0 is on NuGet, 1.66.1 is not.
- **Stock Microsoft.Playwright plus one flag.** Add `Args = new[] { "--disable-blink-features=AutomationControlled" }` and keep everything else as in 4.1. This reproduces the `navigator.webdriver` change but not the `Runtime.enable` or `Console.enable` changes.

Neither variant changes request rate, IP reputation, 429 responses or account blocks. Do not expect either to make a difference on mail.com unless a challenge or block is actually observed and shown to be fingerprint-based.

### 4.3 What not to do

- No CAPTCHA or second-factor automation of any kind. If a challenge appears, stop the automated flow and open a headed browser on the same profile for the human to complete it (this is the existing interactive mode in `docs/architecture/browser-management.md` section 8).
- No `AddInitScriptAsync` overrides of `navigator.*` or `window.chrome`.
- No User-Agent, client-hint or `Sec-` header overrides.
- No `IgnoreAllDefaultArgs`, no `--no-sandbox` in `Args`, no `--disable-web-security`, no proxy rotation, no VPN.
- No copying a profile between machines or between accounts.

### 4.4 Compatibility with the features MailBridge needs

- Persistent profile: `LaunchPersistentContextAsync` is unchanged in Patchright .NET; the patch only adds options. One Chromium per `userDataDir` in both packages.
- Response interception: `RouteAsync`, `OnResponse`, `IResponse.BodyAsync()` are unchanged. Under Patchright, init scripts are delivered through routes, so application routes must call `RouteAsync.ContinueAsync()`/`FulfillAsync()` correctly and must not swallow document requests.
- Streaming downloads: `WaitForDownloadAsync`, `Download.SaveAsAsync`, `CreateReadStreamAsync`, `PathAsync`, `FailureAsync` are unchanged. Downloads are deleted on context close unless saved or `ArtifactsDir` is set.

---

## 5. What mail.com deploys

### 5.1 Evidence table (first-hand probes on 2026-12-20 unless labelled)

| Surface | Observation | Finding | Confidence |
|---|---|---|---|
| `www.mail.com/` (landing page with login form) | 200, 145,681 bytes HTML. Headers: `server: nginx`, `x-request-id`, `set-cookie: GDNA=true`, CSP-Report-Only whose report-uri is `trace-proxy.mam.dev` (a Sentry relay). Zero matches for captcha, recaptcha, hcaptcha, turnstile, datadome, cloudflare, akamai, perimeterx, kasada in the HTML. No vendor cookies. | No bot-management product and no CAPTCHA on the login form. | VERIFIED |
| `www.mail.com/premiumlogin` | 200, 110,876 bytes. No captcha or vendor markers. | Same. | VERIFIED |
| `www.mail.com/logout?ls=wd` and `?ls=te` (the form's `loginFailedURL` and `loginErrorURL`) | 200, about 146 KB each, the same landing page shell. No captcha or vendor markers. | Failure targets are the normal landing page; no static challenge. | VERIFIED (GET only) |
| `login.mail.com/login` (GET) | 303 to `https://support.mail.com/`. CSP `default-src 'self'; form-action 'self'; frame-ancestors 'none'`. Cookie `__Host-ls.rec` (6 months). | No captcha host is allowed by this CSP. The POST target was not exercised (out of scope). | VERIFIED for GET; POST behaviour UNKNOWN |
| `navigator-lxa.mail.com/login` | 200, 4,713 bytes, `server: platform-mesh`, `x-app-dc: lxa`, `x-app-version: 28.69.2`. CSP `script-src 'self' 'unsafe-inline' 'unsafe-eval' *.ui-portal.de *.uicdn.com *.mail.com` (no captchafox.com, no google.com). Contains a `<noscript>` fallback to `/login/lightmailer_fallback?device=desktop&hint=nojs`. No captcha markers. | The SPA login handoff page loads no CAPTCHA and its CSP would block CaptchaFox or reCAPTCHA unless changed. A no-JS fallback route still exists on this host (content UNVERIFIED). | VERIFIED (page and CSP) |
| `account.mail.com/ciss/login` (Wicket account portal) | 200, 8,729 bytes, Apache, jQuery + tracklib only. No captcha or vendor markers. | No CAPTCHA. | VERIFIED |
| `signup.mail.com/` | 200, 92 KB. CSP allows `https://*.captchafox.com` in script-src, connect-src, frame-src, img-src, style-src, media-src. Embedded JSON: `"captcha": { "recaptcha": { "baseUrl": "https://www.google.com/recaptcha/api.js", "siteKey": "6LdtoG0bAAAAAND2osbT1eeD4iiwefdt5pP42WyA" }, "captchaFox": { "url": "https://s.uicdn.com/mampkg/@mamdev/core.frontend.libs.captchafox/api.js", "siteKey": "sk_ILKWNruBBVKDOM7dZs50WPNUuCUKR" } }`. | Registration is protected by CaptchaFox (1&1's own build of the widget) with a legacy reCAPTCHA configuration still present. | VERIFIED |
| `www.mail.com/company/contact/` | Contains `<div id="form_captcha_widget" class="captchafox-widget" data-captchafox="true" data-sitekey="sk_FE9qdxoDf7yd8pDKFr3q0rgQPJ6Uy">` and loads `https://s.uicdn.com/mampkg/@mamdev/core.frontend.libs.captchafox/api.js?render=explicit&onload=initCaptchaFox`. | Contact form uses CaptchaFox. | VERIFIED |
| `register.gmx.net/` (GMX, same 1&1 Mail & Media platform family) | 200, 143,904 bytes. CSP allows `https://*.captchafox.com`; page contains `captchafox`. | CaptchaFox on GMX registration too. | VERIFIED |
| `login.gmx.net/login` (GET) | 303, CSP `default-src 'self'`, no captcha hosts. | Same shape as `login.mail.com`. | VERIFIED (GET only) |
| mail.com blog, 2025-01-07 | "mail.com uses CAPTCHA tests to prevent bots from registering fake email accounts and spamming our online contact form. So, if you sign up for an email account with mail.com, the registration process includes a reCAPTCHA checkbox." | Official statement: CAPTCHA is for registration and the contact form. Login is not mentioned. | VERIFIED (official) |
| support.mail.com registration help | "Security verification: Click on I am human so we can make sure that you're not a program that automatically fills in forms on the internet. You may also be shown a task which you can solve by dragging and dropping the arrow button at the bottom." | Describes the CaptchaFox widget on registration. | VERIFIED (official) |
| support.mail.com password reset help | "Go to the page https://password.mail.com. Enter your mail.com email address, tick the reCAPTCHA box and click Continue." | Password reset uses reCAPTCHA. | VERIFIED (official) |
| support.mail.com, mail.com Search blocked page | Image CAPTCHA shown when mail.com Search temporarily blocks a visitor. | CAPTCHA also exists on mail.com Search. | VERIFIED (official) |
| `tavel.net` MailBot 17.8 release note (2025-04-23) | "GMX and Mail.com have replaced reCAPTCHA v2 with the new CaptchaFox CAPTCHA." | Corroborates the switch from reCAPTCHA to CaptchaFox on registration. | CROSS-REFERENCE |
| 2Captcha guide (2026-08-29) | GMX registration loads CaptchaFox from `s.uicdn.com/mampkg/@mamdev/core.frontend.libs.captchafox/`; tokens start with `MAM_`. | Corroborates the 1&1-hosted CaptchaFox build. | CROSS-REFERENCE |
| `www.mail.com/robots.txt` | Disallows `/*?ls=*`, `/*?localePreference=*`, `/*;jsessionid=*`, `/*;kid=*`, `/Site/`, `/ajax/`, and many named bots including `Python-urllib`. No rule mentions `/login`. | robots.txt is advisory and does not address the POST login target. | VERIFIED |
| `lightmailer.mail.com`, `navigator-bs.mail.com`, `captcha.mail.com` | NXDOMAIN (Cloudflare DoH, status 3). | The old Lightmailer host no longer resolves; the backup navigator host and a captcha hostname do not exist. | VERIFIED |
| `mlogin.mail.com` | DNS resolves to 74.208.232.8; HTTPS connection refused from the research machine. | Not reachable from here; content UNKNOWN. | VERIFIED (DNS and connect failure) |
| Community reports of login failures | Users report `{"error":{"status-code":"429","message":"Too Many Requests","request-id":"..."}}` on mail.com login (sitedown.co.uk comments, JustAnswer question). | Server-side rate limiting returns HTTP 429 JSON on login under load or repeated attempts. | CROSS-REFERENCE |
| mail.com blog, "Why can't I log in" | "If you have just entered an incorrect email login multiple times, you might receive an error message stating that the current IP address has been temporarily blocked (usually for a few hours)." | IP block after repeated wrong passwords. | VERIFIED (official) |
| support.mail.com, "Why is my account blocked?" | "Irregular activity" means the security department detects spam or phishing emails being sent from an account, sometimes after a hack. Blocks also follow VPN use at registration and certain IP ranges or countries. | Account blocks are about sending behaviour, not browsing fingerprints. | VERIFIED (official) |

### 5.2 Interpretation

- **Not found on any login or webmail surface**: DataDome, Cloudflare Bot Management, Cloudflare Turnstile, Akamai, PerimeterX/HUMAN, Kasada, Shape/F5, hCaptcha, or a custom JS challenge. There are no vendor headers (`cf-ray`, `x-datadome`, `akamai-grn`, `x-px`, `x-cdn`), no vendor cookies, and no vendor scripts on the pages probed. Infrastructure is 1&1's own (`74.208.x.x`, `nginx`, `platform-mesh`).
- **Found and verified**: CaptchaFox on registration, the contact form, and GMX registration; reCAPTCHA as the password-reset challenge and as a legacy registration configuration; an image CAPTCHA on mail.com Search.
- **Not observed and not documented**: a CAPTCHA on the password login form, or after repeated failed logins. mail.com's own help describes an IP-block error message for that case, not a challenge. Whether mail.com can inject a CaptchaFox or reCAPTCHA challenge into the login flow after suspicious attempts is UNKNOWN; the CSP of `login.mail.com` and `navigator-lxa.mail.com/login` does not currently allow either provider's scripts, which makes an in-flow challenge unlikely without a server-side change (INFERRED).
- **Authenticated SPA**: not observed (no login attempted). Whether the webmail SPA loads a challenge or bot script after login is UNKNOWN.

---

## 6. Operational safety limits

### 6.1 What the provider documents

| Behaviour | What mail.com says | Source | Confidence |
|---|---|---|---|
| Wrong-password IP block | "the current IP address has been temporarily blocked (usually for a few hours)" after an incorrect login entered multiple times. | www.mail.com/blog/posts/cannot-sign-in/106 | VERIFIED |
| Rate limiting on login | HTTP 429 JSON `Too Many Requests` with a `request-id`, reported by users during login storms and outages. | sitedown.co.uk, justanswer.com | CROSS-REFERENCE |
| "Irregular activity" block | Security department detects spam or phishing sent from the account; may also block a hacked account. Removal via customer support. | support.mail.com/security/why-account-blocked.html | VERIFIED |
| VPN and IP-range blocks | VPN use during registration can block the new account immediately; some IP ranges and countries are not allowed. | support.mail.com/security/why-account-blocked.html | VERIFIED |
| Session auto-termination | "After some time, each login session is automatically terminated for security reasons." | support.mail.com/security/general/view-and-terminate-sessions.html | VERIFIED |
| Manage Sessions | Lists active sessions; single sessions can be terminated with the trash icon; "Terminate all sessions" also ends the current session; mobile sessions via "Reset auto-login" may take up to 35 minutes to drop. | same page | VERIFIED |
| Password change | Recommended "to prevent the unwanted session from being restarted later" and "to prevent a new login session from the listed IP address"; a password change invalidates existing sessions (webmail invalidation INFERRED; account portal flow CROSS-REFERENCE in mailcom.md). | same page; mailcom.md | VERIFIED / CROSS-REFERENCE |
| Inactivity | Free accounts must log in at least once every six months or may be terminated with data erased. | Terms 2.4; mail.com blog | VERIFIED |
| Excess usage | mail.com may return mail, deny uploads, delete data or terminate for usage over limits; 8.7 forbids scripts and overburdening the service. | Terms 4.1.4, 8.7 | VERIFIED |
| Sending | No published free-tier sending limit was found. "Irregular activity" blocks are triggered by spam or phishing sent from the account. | support page; no limit page found | UNKNOWN limit; VERIFIED trigger |

### 6.2 Recommended defaults

These are engineering defaults (INFERRED from the documented behaviour above and from human browsing pace); none is a published mail.com number. They are deliberately conservative because the cost of a block is hours to days of lost sync and, in the worst case, a support-only account recovery.

| Control | Default | Reasoning |
|---|---|---|
| Automatic login attempts per expiry | 1 attempt per operator-initiated login; 0 automatic retries after a failed login | Repeated wrong passwords cause the IP block. A failed login means credentials, 2FA or a challenge need a human. |
| Login concurrency | 1 at a time per account; 1 per egress IP | Multiple simultaneous logins look like credential stuffing and can trip the 429 path. |
| Live browsers per account | 1 (already the design) | One persistent profile, one Chromium per `userDataDir`. |
| Operations in flight per account | 1 | No parallel tabs or parallel API calls against the SPA. |
| Steady-state request rate (sync, flag updates, body fetch) | <= 6 requests/min sustained; >= 1.5 to 4 s random delay between requests; <= 15 requests in any 30 s window | Below human browsing pace of a webmail SPA; avoids burst-shaped traffic. |
| Initial backfill of an existing mailbox | <= 1,000 requests/hour; 30 to 60 s pause after every 50 to 100 requests | Long archives are the main burst risk. Spread the backfill over days. |
| Inbox polling | 1 to 3 requests every 5 to 15 minutes, jittered; do not poll while idle overnight | A returning user checks mail periodically, not continuously. |
| HTTP 429 | Honour `Retry-After` if present; otherwise wait at least 15 minutes, then double per consecutive 429, capped at 6 hours. Pause the account after 2 consecutive 429s until the operator resumes it. | The server is explicitly saying "too many requests"; retrying sooner extends the penalty. |
| HTTP 5xx / network error | Exponential backoff with jitter: 30 s, 1 m, 2 m, 4 m, 8 m, cap 30 m | Transient failures; avoids retry storms during provider outages. |
| IP-block message or "blocked" wording | Stop the account for at least 6 hours, notify the operator, do not change IP or VPN | The documented block is "usually a few hours"; switching IP is circumvention and is forbidden by the terms and ADR-0008. |
| CAPTCHA or any challenge page | Stop immediately, mark the account as needing interactive authentication, open a headed browser for the human. Never retry automatically. | Challenges are completed by a human in a headed browser. |
| Session expiry (redirect to login, 401, 403, login form in SPA) | Stop, mark `needs-interactive-auth`, no automatic re-login loop | Sessions die by design; a login loop is exactly what triggers the IP block. |
| Consecutive failures | Hard stop after 3 consecutive failures of any kind; account paused until the operator resumes it | Matches `docs/architecture/browser-management.md` crash-loop handling and ADR-0008 commitment 5. |
| Crash loop | 3 crashes in 30 minutes pauses the account | Existing design. |
| Sending | The research recommended disabled by default with per-message confirmation. The decision differs: sending is enabled by default, because sending and replying from the original address is a product requirement, and is bounded instead by &le; 10 messages/hour and &le; 50/day per account, with no bulk and no unattended automated replies | "Irregular activity" blocks are triggered by sent spam or phishing; the provider limit is unpublished. See ADR-0010. |
| Human login cadence | The operator logs in normally at least once a month, and before the 6-month inactivity limit | Keeps the account active under Terms 2.4 and gives the operator a chance to see any warning. |
| Network | One stable egress IP per account; no proxy, no VPN | VPN and IP ranges are blocked; IP changes look like account takeover. |
| Profile and machine | One profile per account, never copied to another machine | Device-bound session material and a stable fingerprint. |

### 6.3 Why an aggressive request rate is counterproductive for the user's goal

The user's goal is a complete local archive and an account that stays alive. An aggressive rate works against both:
- A 429 or IP block stops sync for hours, and every retry during the block extends the penalty. A long backfill that runs at 10x human pace finishes sooner only if it is not blocked; if it is blocked it finishes later or never.
- Repeated failed logins (for example an automatic re-login loop after session expiry) cause the documented multi-hour IP block. The block is keyed to the IP, so every account on the same connection suffers.
- Account blocks for "irregular activity" require customer support to lift and can require identity verification (Terms 8.19). Recovery time is days, and the archive stops updating in the meantime.
- Bursty request patterns and machine-like timing feed any behavioural scoring even when there is no fingerprint detection. Pacing is the one control that reduces that score without touching the browser.
- Terms 4.1.4 and 8.7 give mail.com the right to throttle, deny or terminate for overburdening. A bridge that behaves like a polite client keeps the account on the right side of that line.

### 6.4 Session termination and password changes

- Sessions end on their own ("After some time, each login session is automatically terminated"). The bridge must treat a redirect to the login page or a 401/403 as a normal end-of-session event, not as an error to retry.
- An operator who changes the password, or clicks "Terminate all sessions", invalidates the session the bridge is using. The next request fails with the login redirect; the bridge must stop and ask for an interactive login. Changing the password is mail.com's own recommended way to kill a session permanently, so the bridge cannot assume the old password still yields a session.
- "Keep me logged in" on the login form (present on `mlogin.mail.com` and the `www.mail.com` form) implies a longer-lived cookie, but the actual lifetime was not measured. The persistent profile preserves whatever cookies the server sets; session lifetime is still the server's decision.
- The bridge should record the last successful authenticated request and surface it in the dashboard, so an operator can see session age before it expires.

---

## 7. Unverified and open questions

1. **Does mail.com ever show a CAPTCHA on the password login form?** No marker on the form or its CSP; no public report found. Verify by a single manual login from a clean browser after 0, 1 and several failed attempts, watching the network for `captchafox.com`, `google.com/recaptcha`, or a `challenge` response, and by reading the HTML of the POST response (out of scope for this research).
2. **What does `login.mail.com/login` return on failure?** The 303 for a bare GET is verified; the failure page, its headers and CSP were not observed. Capture one failed login manually.
3. **Does the authenticated SPA load CaptchaFox or any other challenge for specific actions (send, alias changes, settings)?** UNKNOWN; requires a logged-in HAR capture (already a live-check item in `mailcom.md`).
4. **Does mail.com use a device-trust cookie?** UNKNOWN. Check cookies set after a successful "Keep me logged in" login and whether deleting them forces 2FA again.
5. **What is the actual rate-limit threshold behind the 429 and the IP block?** No published number. Estimate only from observed responses, and do not probe deliberately.
6. **What is the session lifetime?** Not published; measure the time from login to the first login redirect.
7. **Patchright .NET compatibility with MailBridge's exact workload** (persistent context + `RouteAsync`/`OnResponse` capture + `Download.SaveAsAsync` + long-running service) is untested here. Verify with a spike on a test account before adopting, including issue #9's `TargetClosedException`.
8. **Patchright .NET 1.66.0 against Microsoft.Playwright 1.66.1 API**: the .NET package is one patch version behind. Verify that every API MailBridge uses exists in 1.66.0 or wait for 1.66.1 to reach NuGet.
9. **Whether the `Runtime.enable` leak matters on the Chromium build Playwright 1.66.1 ships.** The classic `Error.stack` getter variant stopped firing after the May 2025 V8 change (CROSS-REFERENCE: Castle, cdpfleet); timing differences and other variants are reported. Verify against the actual bundled Chromium with a detector such as rebrowser-bot-detector if this becomes a decision input.
10. **Whether a headed Chrome session can run under the deployment targets** (Windows Service Session 0, headless Linux). Headed needs a desktop session or a virtual display; the existing `browser-management.md` section 11 already flags this.
11. **Whether CaptchaFox or reCAPTCHA is used by any other mail.com host** (for example `settings-cats.mail.com` or `oauth2.mail.com` beyond the pages probed). Not observed.

---

## 8. Sources

Patchright:
- https://github.com/Kaliiiiiiiiii-Vinyzu/patchright (README, patches, releases)
- https://github.com/Kaliiiiiiiiii-Vinyzu/patchright/blob/main/driver_patches/chromiumSwitchesPatch.ts
- https://github.com/Kaliiiiiiiiii-Vinyzu/patchright/blob/main/driver_patches/chromiumPatch.ts
- https://api.github.com/repos/Kaliiiiiiiiii-Vinyzu/patchright
- https://api.github.com/repos/Kaliiiiiiiiii-Vinyzu/patchright/releases
- https://github.com/Kaliiiiiiiiii-Vinyzu/patchright/issues/89 (.NET package recognised as official community package)
- https://github.com/Kaliiiiiiiiii-Vinyzu/patchright-python
- https://pypi.org/pypi/patchright/json (version 1.64.4)
- https://registry.npmjs.org/patchright/latest and https://registry.npmjs.org/patchright-core/latest (1.66.1)
- https://www.nuget.org/packages/Patchright
- https://api.nuget.org/v3-flatcontainer/patchright/index.json
- https://api.nuget.org/v3-flatcontainer/patchright/1.64.1/patchright.nuspec
- https://api.nuget.org/v3/registration5-semver1/patchright/index.json
- https://github.com/DevEnterpriseSoftware/patchright-dotnet (README, BUGS.md, Patchright.cs, build.ps1)
- https://github.com/DevEnterpriseSoftware/patchright-dotnet/releases/tag/v1.66.1
- https://github.com/DevEnterpriseSoftware/patchright-dotnet/releases/download/v1.66.1/patchright.patch
- https://github.com/DevEnterpriseSoftware/patchright-dotnet/issues/9
- https://api.github.com/repos/DevEnterpriseSoftware/patchright-dotnet

Playwright and Chromium:
- https://playwright.dev/dotnet/docs/browsers (headless shell, `channel: 'chromium'`, `--only-shell`, `--no-shell`)
- https://playwright.dev/dotnet/docs/api/class-browsertype (LaunchAsync and LaunchPersistentContextAsync options: Args, Channel, ChromiumSandbox, Headless, IgnoreDefaultArgs, IgnoreAllDefaultArgs, ViewportSize)
- https://playwright.dev/dotnet/docs/api/class-browsercontext (AddInitScriptAsync, permissions, emulation)
- https://playwright.dev/dotnet/docs/emulation (Locale, TimezoneId, UserAgent, ViewportSize)
- https://playwright.dev/dotnet/docs/network (RouteAsync, FulfillAsync)
- https://playwright.dev/dotnet/docs/downloads and https://playwright.dev/dotnet/docs/api/class-download (WaitForDownloadAsync, SaveAsAsync, CreateReadStreamAsync, PathAsync, FailureAsync)
- https://raw.githubusercontent.com/microsoft/playwright/v1.66.1/packages/playwright-core/src/server/chromium/chromium.ts (`--remote-debugging-pipe`, `--no-sandbox` unless `chromiumSandbox === true`, headless shell selection)
- https://raw.githubusercontent.com/microsoft/playwright/v1.66.1/packages/playwright-core/src/server/chromium/chromiumSwitches.ts (default switches; no `--enable-automation`)
- https://raw.githubusercontent.com/chromium/chromium/main/content/child/runtime_features.cc (AutomationControlled enabled by `--enable-automation`, `--headless`, `--remote-debugging-pipe`)
- https://github.com/microsoft/playwright/issues/33566 (headless shell vs new headless)
- https://github.com/microsoft/playwright/issues/23954 (Notification.permission in headless shell)
- https://github.com/microsoft/playwright/issues/33768 (permissions default)
- https://issues.chromium.org/issues/40674256 (Notification.permission in headless, won't fix)
- https://developer.mozilla.org/en-US/docs/Web/API/Navigator/webdriver
- https://developer.chrome.com/blog/chrome-headless-shell

Detection research (third party, CROSS-REFERENCE):
- https://github.com/rebrowser/rebrowser-bot-detector (runtimeEnableLeak, sourceUrlLeak)
- https://github.com/rebrowser/rebrowser-patches (Runtime.enable fix; Node.js and Python drop-ins only)
- https://rebrowser.net/blog/how-to-fix-runtime-enable-cdp-detection-of-puppeteer-playwright-and-other-automation-libraries
- https://castle.io/blog/why-a-classic-cdp-bot-detection-signal-suddenly-stopped-working-and-nobody-noticed
- https://castle.io/blog/how-to-detect-headless-chrome-bots-instrumented-with-playwright
- https://clearcotelabs.com/blog/headless-chrome (new headless vs headless shell signal table)
- https://renderscreenshot.com/glossary/headless-chrome (Playwright default vs `channel: 'chromium'`)
- https://arcjet.com/learn/detect-headless-browsers (Sec-CH-UA HeadlessChrome brand)
- https://cdpfleet.com/docs/cases/cdp-detectability
- https://www.browserstack.com/guide/playwright-bot-detection (persistent context, coherent identity)
- https://shifttheculture.media/blog/playwright-real-chrome-profile (Chrome 136 default-profile restriction, real profile limits)

mail.com, GMX and WEB.DE:
- https://www.mail.com/ (first-hand, 2026-12-20)
- https://www.mail.com/premiumlogin (first-hand)
- https://www.mail.com/logout?ls=wd and https://www.mail.com/logout?ls=te (first-hand)
- https://www.mail.com/robots.txt (first-hand)
- https://www.mail.com/company/contact/ (first-hand: CaptchaFox widget)
- https://signup.mail.com/ (first-hand: CSP and captcha configuration)
- https://login.mail.com/login (first-hand GET)
- https://navigator-lxa.mail.com/login (first-hand: CSP, app version, noscript fallback)
- https://account.mail.com/ciss/login (first-hand)
- https://www.mail.com/company/terms (Terms 4.1.4, 8.7, 8.19, 2.4)
- https://www.mail.com/blog/posts/captcha-meaning/260/ (registration and contact form CAPTCHA)
- https://www.mail.com/blog/posts/cannot-sign-in/106/ (IP block after wrong passwords, account locks)
- https://support.mail.com/security/why-account-blocked.html ("irregular activity", VPN blocks)
- https://support.mail.com/security/general/view-and-terminate-sessions.html (Manage Sessions, auto-termination, 35 minutes)
- https://support.mail.com/account/login-details/register.html ("I am human" and drag-and-drop task)
- https://support.mail.com/account/account-details/reset-or-find-saved-password.html (reCAPTCHA on password reset)
- https://support.mail.com/websearch/blocked.html (image CAPTCHA on mail.com Search)
- https://register.gmx.net/ and https://www.gmx.net/ (first-hand)
- https://login.gmx.net/login (first-hand GET)
- https://www.web.de/ (first-hand; Apache, 301)
- https://captchafox.com/ (CaptchaFox vendor description)
- https://tavel.net/2025/04/15/mailbot-17-8-new-captchafox-funcaptcha-solvers (CROSS-REFERENCE: GMX and mail.com switched to CaptchaFox)
- https://2captcha.com/h/how-to-solve-captchafox-on-registergmxnet (CROSS-REFERENCE: 1&1-hosted CaptchaFox build)
- https://sursolver.com/blog/captchafox-solver-api (CROSS-REFERENCE: `mam-api.captchafox.com` for 1&1 properties)
- https://sitedown.co.uk/status/mail.com and https://www.justanswer.com/email/unx2h-mail-com-premium-login-too-many-requests.html (CROSS-REFERENCE: HTTP 429 JSON on login)
- Cloudflare DoH: https://cloudflare-dns.com/dns-query?name=lightmailer.mail.com&type=A (NXDOMAIN), and the same for navigator-bs.mail.com and captcha.mail.com

Project files consulted (not modified):
- docs/research/mailcom.md
- docs/research/dependency-evaluation.md
- docs/architecture/browser-management.md
- docs/decisions/ADR-0008-compliance-posture.md
- Directory.Packages.props
