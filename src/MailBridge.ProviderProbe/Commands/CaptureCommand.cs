using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using MailBridge.ProviderProbe.Capture;
using MailBridge.ProviderProbe.Logging;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;
using Microsoft.Playwright;

namespace MailBridge.ProviderProbe.Commands;

internal sealed record CaptureOptions(
    string Url,
    string ProfileDir,
    string? OutDir,
    string Label,
    bool Headed,
    string? User,
    int WaitSeconds,
    bool AllowSend,
    bool NoJavaScript,
    string? AfterLoginUrl,
    int DwellSeconds,
    bool ApiCheck,
    bool DumpDom);

/// <summary>
/// Implements <c>probe capture</c>: launches Chromium with a persistent profile, lets a human complete
/// authentication (including any MFA, CAPTCHA or device trust challenge manually), then runs a generic
/// exploration script and writes the sanitized HAR, endpoint inventory, captured bodies, reports and the
/// sensitive cookie file. It never attempts to solve or bypass a challenge and never sends mail unless the
/// human explicitly passed <c>--allow-send</c> and typed the confirmation.
/// </summary>
internal static class CaptureCommand
{
    public const string PasswordEnvironmentVariable = "MAILBRIDGE_PROBE_PASSWORD";

    private static readonly string[] _emailSelectors =
    [
        "input[type=\"email\"]",
        "input[name*=\"email\" i]",
        "input[id*=\"email\" i]",
        "input[name*=\"username\" i]",
        "input[id*=\"username\" i]",
        "input[name*=\"login\" i]",
        "input[autocomplete=\"username\"]",
        "input[type=\"text\"]",
    ];

    private static readonly string[] _passwordSelectors =
    [
        "input[type=\"password\"]",
        "input[autocomplete=\"current-password\"]",
    ];

    private static readonly string[] _composeSelectors =
    [
        "a[href*=\"compose\" i]",
        "button:has-text(\"Compose\")",
        "[role=\"button\"]:has-text(\"Compose\")",
        "[aria-label*=\"compose\" i]",
        "[data-testid*=\"compose\" i]",
    ];

    /// <summary>
    /// Finds the login form's fields in the page and describes them, so that the driver can address them
    /// without depending on the order of the elements. A provider's page usually contains several text
    /// inputs, and only the one that belongs to the login form matters. The strongest signal is a text
    /// field that sits in the same form as a password field.
    /// </summary>
    /// <summary>
    /// Finds the provider's login form and, if the page hides it behind a control, opens it.
    ///
    /// The field is identified by scoring, not by guessing a selector. The strongest signal is a visible
    /// text field that sits in the same form as a visible password field, because a provider's landing
    /// page usually contains other text inputs that have nothing to do with signing in.
    ///
    /// The click happens inside the page on purpose. Resolving an element index from the driver and
    /// clicking it afterwards is racy: the provider rebuilds its DOM during the consent flow, and a stale
    /// index clicks whatever moved into that position, which on mail.com is the sign up call to action.
    /// </summary>
    private const string LoginInteractionScript = """
        async () => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          const describe = (el, score) => ({
            score: score,
            id: el.getAttribute('id') || '',
            name: el.getAttribute('name') || '',
            type: (el.getAttribute('type') || 'text').toLowerCase(),
            autocomplete: (el.getAttribute('autocomplete') || '').toLowerCase(),
            placeholder: (el.getAttribute('placeholder') || '').slice(0, 60),
            hasPasswordSibling: score >= 20
          });
          const findFields = () => {
            let bestEmail = null;
            let bestPassword = null;
            for (const el of document.querySelectorAll('input')) {
              if (!isVisible(el) || el.disabled || el.readOnly) { continue; }
              const type = (el.getAttribute('type') || 'text').toLowerCase();
              const name = (el.getAttribute('name') || '').toLowerCase();
              const id = (el.getAttribute('id') || '').toLowerCase();
              const autocomplete = (el.getAttribute('autocomplete') || '').toLowerCase();
              const placeholder = (el.getAttribute('placeholder') || '').toLowerCase();
              const form = el.closest('form');
              const hasPassword = form !== null
                && Array.from(form.querySelectorAll('input[type="password"]')).some((p) => isVisible(p));
              if (type === 'password') {
                const passwordScore = hasPassword ? 10 : 1;
                if (bestPassword === null || passwordScore > bestPassword.score) {
                  bestPassword = describe(el, passwordScore);
                }
                continue;
              }
              // A candidate only qualifies if it looks like a login identity. A provider's landing page
              // usually has other text inputs, such as a newsletter field, and filling one of those with
              // the account address would be worse than not filling anything.
              const loginNamed = id.includes('login') || name.includes('login') || id.includes('signin') || name.includes('signin');
              const emailNamed = name.includes('email') || id.includes('email') || placeholder.includes('email') || placeholder.includes('e-mail');
              const userNamed = placeholder.includes('user') || placeholder.includes('benutzer') || placeholder.includes('usuario');
              const qualifies = hasPassword
                || name === 'username'
                || autocomplete === 'username'
                || type === 'email'
                || (loginNamed && (type === 'text' || type === 'email' || emailNamed))
                || (userNamed && loginNamed);
              if (!qualifies) { continue; }
              let score = 0;
              if (name === 'username' || autocomplete === 'username') { score += 10; }
              if (type === 'email') { score += 8; }
              if (emailNamed) { score += 6; }
              if (userNamed) { score += 5; }
              if (loginNamed) { score += 3; }
              if (hasPassword) { score += 20; }
              if (bestEmail === null || score > bestEmail.score) {
                bestEmail = describe(el, score);
              }
            }
            return { email: bestEmail, password: bestPassword };
          };

          let fields = findFields();
          let clicked = { label: '', href: '' };
          if (fields.email === null) {
            const excluded = /premiumlogin|signup|sign-up|register|password|logout|signout|forgot|unsubscribe|privacy|imprint|contact|jobs|help|support|search/i;
            const wanted = /(^|[^a-z])(log\s?in|login|sign\s?in|signin|anmelden|connexion|accedi)([^a-z]|$)/i;
            const exact = /^(log\s?in|login|sign\s?in|signin|anmelden)$/i;
            const query = 'a[href], button, [role="button"]';
            const all = Array.from(document.querySelectorAll(query));
            const startUrl = window.location.href;
            const candidates = [];
            all.forEach((el, index) => {
              if (!isVisible(el) || el.disabled) { return; }
              const tag = (el.tagName || '').toLowerCase();
              if (tag === 'input') { return; }
              const text = ((el.innerText || '') + '').replace(/\s+/g, ' ').trim();
              const href = (el.getAttribute('href') || '').trim();
              const label = ((el.getAttribute('aria-label') || '') + ' ' + (el.getAttribute('title') || '')).trim();
              if (!wanted.test(text + ' ' + label)) { return; }
              if (excluded.test(href) || excluded.test(text)) { return; }
              candidates.push({ index: index, href: href.slice(0, 120), text: text.slice(0, 60), label: label.slice(0, 60), exact: exact.test(label.trim()) || exact.test(text) });
            });
            candidates.sort((a, b) => (b.exact - a.exact));
            for (const candidate of candidates) {
              const el = all[candidate.index];
              if (!el || !isVisible(el)) { continue; }
              el.click();
              await new Promise((resolve) => setTimeout(resolve, 900));
              clicked = { label: candidate.label, href: candidate.href };
              fields = findFields();
              if (fields.email !== null) { break; }
              if (window.location.href !== startUrl) {
                return JSON.stringify({ email: null, password: null, opened: false, navigated: true, to: window.location.href, label: candidate.label, href: candidate.href });
              }
            }
          }

          return JSON.stringify({
            email: fields.email,
            password: fields.password,
            opened: fields.email !== null,
            navigated: false,
            to: window.location.href,
            label: clicked.label,
            href: clicked.href
          });
        }
        """;

    public static async Task<int> RunAsync(CaptureOptions options, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        string label = string.IsNullOrWhiteSpace(options.Label) ? "mail.com" : options.Label.Trim();
        string profileDir = Path.GetFullPath(options.ProfileDir);
        string outDir = string.IsNullOrWhiteSpace(options.OutDir)
            ? Path.Combine(Environment.CurrentDirectory, "artifacts", "probe", SafeName(label) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture))
            : Path.GetFullPath(options.OutDir);
        string loginUrl = options.Url.Trim();

        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Path.Combine(outDir, "captured-bodies"));
        Directory.CreateDirectory(Path.Combine(outDir, "secrets"));

        ProbeLog.Info("Probe", "Provider label: " + label);
        ProbeLog.Info("Probe", "Output directory: " + outDir);
        ProbeLog.Info("Probe", "Persistent profile directory (sensitive, never commit or share): " + profileDir);
        ProbeLog.Info("Probe", "Target URL: " + new Redactor().RedactUrl(loginUrl, "probe-report.targetUrl"));
        ProbeLog.Info(
            "Probe",
            "Headed: " + (options.Headed ? "yes" : "no") + ", wait seconds: " + options.WaitSeconds.ToString(CultureInfo.InvariantCulture)
            + ", credential assistance: " + (string.IsNullOrWhiteSpace(options.User) ? "none" : "email from --user") + ".");

        if (!options.Headed)
        {
            ProbeLog.Warn("Probe", "Running headless. Interactive MFA, CAPTCHA or device trust prompts cannot be completed manually without --headed.");
        }

        bool authenticated = false;
        bool authChallengeDetected = false;
        List<string> challengeDetails = [];
        List<string> notes = [];
        bool canceled = false;
        string? fatalFailure = null;
        string? navigationFailure = null;
        LoginAssistInfo loginAssist = new(!string.IsNullOrWhiteSpace(options.User), false, false, false, "human", "The human completes the login form.");
        ExplorationSummary exploration = new(0, false, 0, []);
        SendInfo sendInfo = new(
            options.AllowSend,
            false,
            false,
            false,
            options.AllowSend ? "Send step was requested but did not run." : "Send step not requested (pass --allow-send to enable a confirmed, human submitted send step).");
        List<CapturedExchange> exchanges = [];
        List<CapturedCookie> cookies = [];
        string browserVersion = "unknown";
        IReadOnlyList<SessionExpiryIndicator> pageExpiryIndicators = [];
        IReadOnlyList<SessionExpiryIndicator> expiryIndicators = [];
        bool sessionExpired = false;
        LoginState observedLoginState = new(false, false, false, string.Empty, []);

        using IPlaywright playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        IBrowserContext? context = null;
        NetworkRecorder recorder = new();

        try
        {
            BrowserTypeLaunchPersistentContextOptions launchOptions = new()
            {
                Headless = !options.Headed,
                AcceptDownloads = true,

                // Some providers serve a server rendered fallback only to browsers without JavaScript, so
                // the fallback is never fetched with JavaScript enabled. Disabling it is the only way to
                // observe that surface.
                JavaScriptEnabled = !options.NoJavaScript,
            };
            if (!options.Headed)
            {
                launchOptions.ViewportSize = new ViewportSize { Width = 1280, Height = 900 };
            }

            context = await playwright.Chromium.LaunchPersistentContextAsync(profileDir, launchOptions).ConfigureAwait(false);
            browserVersion = context.Browser?.Version ?? "unknown";
            ProbeLog.Info("Browser", "Persistent Chromium context launched (version " + browserVersion + ").");
            recorder.Attach(context);

            IPage page = context.Pages.Count > 0 ? context.Pages[0] : await context.NewPageAsync().ConfigureAwait(false);
            page.Download += (_, download) => ProbeLog.Info("Capture", "Browser download triggered: " + download.SuggestedFilename);

            try
            {
                IResponse? navigationResponse = await page.GotoAsync(
                    loginUrl,
                    new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60000 }).ConfigureAwait(false);
                if (navigationResponse is null)
                {
                    navigationFailure = "Navigation to the target URL returned no response.";
                }
                else if (navigationResponse.Status >= 400)
                {
                    navigationFailure = "Navigation to the target URL returned HTTP " + navigationResponse.Status.ToString(CultureInfo.InvariantCulture) + ".";
                }
            }
            catch (PlaywrightException ex)
            {
                navigationFailure = "Navigation to the target URL failed: " + ex.Message;
            }
            catch (TimeoutException ex)
            {
                navigationFailure = "Navigation to the target URL timed out: " + ex.Message;
            }

            if (navigationFailure is not null)
            {
                ProbeLog.Error("Probe", navigationFailure);
                notes.Add(navigationFailure);
            }
            else
            {
                (LoginAssistInfo assistInfo, string? assistNote) = await AssistCredentialsAsync(page, options, cancellationToken).ConfigureAwait(false);
                loginAssist = assistInfo;
                if (assistNote is not null)
                {
                    notes.Add(assistNote);
                }

                // The cookie baseline is taken once the page has settled, so that the consent cookies the
                // provider sets on the landing page are not mistaken for a session issued by a login.
                IReadOnlySet<string> baselineCookieKeys = await ReadCookieKeysAsync(context).ConfigureAwait(false);
                (LoginState loginState, bool challengeDetected, List<string> detectedChallengeDetails) = await WaitForLoginAsync(
                    page,
                    loginUrl,
                    options.WaitSeconds,
                    baselineCookieKeys,
                    cancellationToken).ConfigureAwait(false);
                authenticated = loginState.LoggedIn;
                observedLoginState = loginState;
                authChallengeDetected = challengeDetected;
                challengeDetails = detectedChallengeDetails;

                if (authenticated)
                {
                    ProbeLog.Info("Probe", "Login completed. Current URL: " + PageSignals.SafeUrl(page));

                    // The provider's application loads its data through its own API. If the session
                    // identifier is in the URL, the mailbox can be opened directly, and then the
                    // application does its normal work while the recorder watches it. That is how the
                    // remaining endpoints are discovered.
                    if (!string.IsNullOrWhiteSpace(options.AfterLoginUrl))
                    {
                        string current = PageSignals.SafeUrl(page);
                        string sid = ReadQueryValue(current, "sid") ?? ReadQueryValue(current, "session") ?? string.Empty;
                        string target = options.AfterLoginUrl.Replace("{sid}", sid, StringComparison.Ordinal);
                        ProbeLog.Info("Probe", "Opening the application at the after-login URL.");
                        try
                        {
                            await page.GotoAsync(target, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60000 }).ConfigureAwait(false);
                        }
                        catch (PlaywrightException ex)
                        {
                            ProbeLog.Warn("Probe", "The after-login URL could not be opened: " + ex.Message);
                        }

                        if (options.DwellSeconds > 0)
                        {
                            ProbeLog.Info("Probe", "Letting the application work for " + options.DwellSeconds.ToString(CultureInfo.InvariantCulture) + " seconds while the recorder watches.");
                            await Task.Delay(TimeSpan.FromSeconds(options.DwellSeconds), cancellationToken).ConfigureAwait(false);
                        }

                        if (options.ApiCheck)
                        {
                            await RunApiCheckAsync(page, recorder, exchanges, cancellationToken).ConfigureAwait(false);
                        }


                    }

                    try
                    {
                        string inboxUrl = PageSignals.SafeUrl(page);
                        if (string.IsNullOrEmpty(inboxUrl))
                        {
                            inboxUrl = loginUrl;
                        }

                        GenericExplorer explorer = new();
                        exploration = await explorer.ExploreAsync(page, inboxUrl, cancellationToken).ConfigureAwait(false);
                        ProbeLog.Info(
                            "Capture",
                            "Exploration finished: " + exploration.CandidateActionsVisited.ToString(CultureInfo.InvariantCulture)
                            + " navigation actions, message row opened: " + exploration.MessageRowOpened.ToString(CultureInfo.InvariantCulture)
                            + ", " + exploration.DetailActionsVisited.ToString(CultureInfo.InvariantCulture) + " detail actions.");
                    }
                    catch (PlaywrightException ex)
                    {
                        ProbeLog.Warn("Capture", "Exploration stopped early: " + ex.Message);
                        notes.Add("Exploration stopped early: " + ex.Message);
                    }
                    catch (TimeoutException ex)
                    {
                        ProbeLog.Warn("Capture", "Exploration stopped early: " + ex.Message);
                        notes.Add("Exploration stopped early: " + ex.Message);
                    }

                    if (!cancellationToken.IsCancellationRequested)
                    {
                        bool passwordVisible = await PageSignals.IsLoginFormVisibleAsync(page, cancellationToken).ConfigureAwait(false);
                        pageExpiryIndicators = ExpiredAuthDetector.FromPage(passwordVisible, PageSignals.SafeUrl(page), DateTimeOffset.UtcNow);
                        if (pageExpiryIndicators.Count > 0)
                        {
                            ProbeLog.Warn("Probe", "The page returned to a login form or login URL after authentication; the session is marked expired.");
                        }

                        if (options.DumpDom)
                        {
                            await DumpDomVocabularyAsync(page, outDir, cancellationToken).ConfigureAwait(false);
                        }

                        if (options.AllowSend)
                        {
                            sendInfo = await RunSendFlowAsync(page, options.WaitSeconds, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    ProbeLog.Error("Probe", "Login was not completed within " + options.WaitSeconds.ToString(CultureInfo.InvariantCulture) + " seconds. Capturing what was observed so far.");
                    notes.Add("Login was not completed within the wait window of " + options.WaitSeconds.ToString(CultureInfo.InvariantCulture) + " seconds.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            ProbeLog.Warn("Probe", "Cancellation requested. Closing the browser and writing partial artifacts.");
            notes.Add("The capture was canceled with Ctrl+C; artifacts contain the traffic observed before cancellation.");
        }
        catch (PlaywrightException ex)
        {
            fatalFailure = "Browser session failed: " + ex.Message;
            ProbeLog.Error("Probe", fatalFailure);
            notes.Add(fatalFailure);
        }
        catch (TimeoutException ex)
        {
            fatalFailure = "Browser session timed out: " + ex.Message;
            ProbeLog.Error("Probe", fatalFailure);
            notes.Add(fatalFailure);
        }
        finally
        {
            if (context is not null)
            {
                try
                {
                    cookies = (await context.CookiesAsync().ConfigureAwait(false)).Select(CookieMapper.ToCapturedCookie).ToList();
                }
                catch (PlaywrightException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }

            try
            {
                exchanges.AddRange(await recorder.DrainAsync(CancellationToken.None).ConfigureAwait(false));
            }
            catch (PlaywrightException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (OperationCanceledException)
            {
            }

            if (context is not null)
            {
                try
                {
                    await context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
                catch (PlaywrightException)
                {
                }
                catch (ObjectDisposedException)
                {
                }

                context = null;
            }
        }

        IReadOnlyList<SessionExpiryIndicator> httpExpiryIndicators = ExpiredAuthDetector.FromExchanges(exchanges);
        if (authenticated)
        {
            expiryIndicators = [.. pageExpiryIndicators, .. httpExpiryIndicators];
            sessionExpired = expiryIndicators.Count > 0;
            if (sessionExpired)
            {
                ProbeLog.Warn("Probe", "Expired session detected: " + expiryIndicators.Count.ToString(CultureInfo.InvariantCulture) + " indicator(s) recorded in probe-report.json.");
            }
        }

        DateTimeOffset finishedAtUtc = DateTimeOffset.UtcNow;
        ProbeArtifactsResult artifacts = await ProbeArtifactWriter.WriteAsync(
            outDir,
            label,
            "capture",
            exchanges,
            finishedAtUtc,
            CancellationToken.None).ConfigureAwait(false);

        string cookiesPath = Path.Combine(outDir, "secrets", "cookies.json");
        await ProbeJson.WriteFileAsync(
            cookiesPath,
            new
            {
                sensitive = true,
                warning = "Contains live browser cookie values for the probe session. Treat as credentials. Never commit, copy or share.",
                generatedAtUtc = finishedAtUtc,
                provider = label,
                cookies = cookies.Select(static cookie => new
                {
                    cookie.Name,
                    cookie.Value,
                    cookie.Domain,
                    cookie.Path,
                    cookie.ExpiresUtc,
                    cookie.HttpOnly,
                    cookie.Secure,
                    cookie.SameSite,
                }).ToList(),
            },
            CancellationToken.None).ConfigureAwait(false);

        List<string> reportNotes = [.. notes];
        reportNotes.Add("The probe never attempts to solve or bypass MFA, CAPTCHA or device trust challenges.");
        reportNotes.Add("Captured artifacts can still contain personal message content, subjects and attachments even after credential redaction; treat the output directory as confidential.");
        if (options.AllowSend)
        {
            reportNotes.Add("Send step: --allow-send was passed; sending required the typed SEND confirmation and the human submitted the message manually.");
        }
        else
        {
            reportNotes.Add("Send step: not requested. No message was sent by the probe.");
        }

        ProbeReportDocument report = new()
        {
            Provider = label,
            Mode = "capture",
            StartedAtUtc = startedAtUtc,
            FinishedAtUtc = finishedAtUtc,
            TargetUrl = new Redactor().RedactUrl(loginUrl, "probe-report.targetUrl"),
            ProfileDirectory = new ProfileDirectoryInfo(profileDir, true),
            Headed = options.Headed,
            BrowserVersion = browserVersion,
            Authenticated = authenticated,
            AuthChallengeDetected = authChallengeDetected,
            AuthChallengeDetails = challengeDetails,
            LoginAssist = loginAssist,
            LoginState = new LoginStateSummary(
                observedLoginState.LoggedIn,
                observedLoginState.PasswordFieldVisible,
                observedLoginState.Url,
                observedLoginState.Markers),
            SessionExpired = sessionExpired,
            SessionExpiryIndicators = expiryIndicators,
            Cookies = cookies.Select(static cookie => new CookieSummary(
                cookie.Name,
                cookie.Domain,
                cookie.Path,
                cookie.ExpiresUtc,
                cookie.HttpOnly,
                cookie.Secure,
                cookie.SameSite)).ToList(),
            SensitiveArtifacts =
            [
                new SensitiveArtifact("captured-bodies", "message-content", "Captured response bodies including raw MIME and attachments. Contains personal data. Never commit or share."),
                new SensitiveArtifact("secrets/cookies.json", "cookie-values", "Live session cookie values. Treat as credentials. Never commit or share."),
                new SensitiveArtifact("network.har", "browser-traffic", "Redacted credentials, but still contains message subjects, folder names and captured text bodies. Confidential."),
                new SensitiveArtifact(profileDir, "browser-profile", "Persistent Chromium user data directory holding authenticated session state. Keep it outside version control."),
            ],
            Network = new NetworkSummary(
                exchanges.Count,
                exchanges.Count(static exchange => exchange.Response is not null),
                artifacts.StoredBodyCount,
                artifacts.MimeLikeCount,
                exchanges.Count(static exchange => exchange.Response is null)),
            Artifacts = new ArtifactPaths(
                "network.har",
                "endpoint-inventory.json",
                "endpoint-inventory.md",
                "redaction-report.json",
                "secrets/cookies.json",
                "captured-bodies"),
            Exploration = exploration,
            Send = sendInfo,
            Canceled = canceled,
            Notes = reportNotes,
        };
        await ProbeJson.WriteFileAsync(Path.Combine(outDir, "probe-report.json"), report, CancellationToken.None).ConfigureAwait(false);

        ProbeLog.Info(
            "Probe",
            "Capture finished. HAR entries: " + exchanges.Count.ToString(CultureInfo.InvariantCulture)
            + ", inventory endpoints: " + artifacts.Inventory.Entries.Count.ToString(CultureInfo.InvariantCulture)
            + ", stored bodies: " + artifacts.StoredBodyCount.ToString(CultureInfo.InvariantCulture)
            + ", authenticated: " + authenticated.ToString(CultureInfo.InvariantCulture)
            + ", challenge detected: " + authChallengeDetected.ToString(CultureInfo.InvariantCulture)
            + ", session expired: " + sessionExpired.ToString(CultureInfo.InvariantCulture) + ".");
        ProbeLog.Info("Probe", "Artifacts written to " + outDir + " (treat as confidential; secrets/ holds cookie values).");

        if (canceled)
        {
            return 130;
        }

        if (fatalFailure is not null || navigationFailure is not null)
        {
            return 1;
        }

        return authenticated ? 0 : 2;
    }

    /// <summary>
    /// The outcome of trying to reveal a login form that the provider hides behind a control.
    /// </summary>
    internal sealed record LoginFieldDescriptor(
        [property: System.Text.Json.Serialization.JsonPropertyName("score")] int Score,
        [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
        [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("type")] string Type,
        [property: System.Text.Json.Serialization.JsonPropertyName("autocomplete")] string Autocomplete,
        [property: System.Text.Json.Serialization.JsonPropertyName("placeholder")] string Placeholder,
        [property: System.Text.Json.Serialization.JsonPropertyName("hasPasswordSibling")] bool HasPasswordSibling);

    internal sealed record LoginInteractionOutcome(
        [property: System.Text.Json.Serialization.JsonPropertyName("email")] LoginFieldDescriptor? Email,
        [property: System.Text.Json.Serialization.JsonPropertyName("password")] LoginFieldDescriptor? Password,
        [property: System.Text.Json.Serialization.JsonPropertyName("opened")] bool Opened,
        [property: System.Text.Json.Serialization.JsonPropertyName("navigated")] bool Navigated,
        [property: System.Text.Json.Serialization.JsonPropertyName("to")] string To,
        [property: System.Text.Json.Serialization.JsonPropertyName("label")] string Label,
        [property: System.Text.Json.Serialization.JsonPropertyName("href")] string Href);

    private sealed record LoginTriggerOutcome(
        [property: System.Text.Json.Serialization.JsonPropertyName("ok")] bool Ok,
        [property: System.Text.Json.Serialization.JsonPropertyName("alreadyVisible")] bool AlreadyVisible,
        [property: System.Text.Json.Serialization.JsonPropertyName("navigated")] bool Navigated,
        [property: System.Text.Json.Serialization.JsonPropertyName("to")] string To,
        [property: System.Text.Json.Serialization.JsonPropertyName("label")] string Label,
        [property: System.Text.Json.Serialization.JsonPropertyName("href")] string Href);

    /// <summary>
    /// Tries to reveal a login form that the provider hides behind a header control. Returns true when a
    /// visible email or username field is present afterwards.
    /// </summary>
    /// <summary>
    /// Waits until the page stops navigating. Providers often run a consent or cookie flow that reloads
    /// the page once or twice, and interacting with a page that is about to be rebuilt loses the element
    /// that was just found.
    /// </summary>
    private static async Task WaitForStablePageAsync(IPage page, CancellationToken cancellationToken)
    {
        string lastUrl = PageSignals.SafeUrl(page);
        DateTimeOffset stableSince = DateTimeOffset.UtcNow;
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            string current = PageSignals.SafeUrl(page);
            if (!string.Equals(current, lastUrl, StringComparison.Ordinal))
            {
                lastUrl = current;
                stableSince = DateTimeOffset.UtcNow;
                ProbeLog.Info("Probe", "The page navigated to " + current + "; waiting for it to settle.");
                continue;
            }

            if (DateTimeOffset.UtcNow - stableSince > TimeSpan.FromMilliseconds(1500))
            {
                return;
            }
        }
    }
    /// <summary>
    /// Runs the login interaction in the page: finds the login form, opens it if the provider hides it
    /// behind a control, and returns a description of the fields.
    /// </summary>
    /// <summary>
    /// Takes the cookies that exist now, as domain, path and name triples, so that a later snapshot can
    /// tell which cookies are new.
    /// </summary>
    internal static async Task<IReadOnlySet<string>> ReadCookieKeysAsync(IBrowserContext? context)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        if (context is null)
        {
            return keys;
        }

        try
        {
            foreach (BrowserContextCookiesResult cookie in await context.CookiesAsync().ConfigureAwait(false))
            {
                keys.Add(cookie.Domain + "|" + cookie.Path + "|" + cookie.Name);
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (TimeoutException)
        {
        }

        return keys;
    }
    /// <summary>
    /// Presses the submit control of the form that holds the password field.
    /// </summary>
    private static async Task<bool> SubmitLoginFormAsync(ILocator passwordField)
    {
        try
        {
            ILocator form = passwordField.Locator("xpath=ancestor::form");
            ILocator submit = form.Locator("button[type=\"submit\"], input[type=\"submit\"], button:not([type])");
            if (await submit.CountAsync().ConfigureAwait(false) == 0)
            {
                return false;
            }

            await submit.First.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
            return true;
        }
        catch (PlaywrightException)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
    /// <summary>
    /// Reads a value out of a URL's query string.
    /// </summary>
    private static string? ReadQueryValue(string url, string name)
    {
        try
        {
            Uri uri = new(url);
            foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = part.IndexOf('=', StringComparison.Ordinal);
                if (equals <= 0)
                {
                    continue;
                }

                if (string.Equals(part[..equals], name, StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.UnescapeDataString(part[(equals + 1)..]);
                }
            }
        }
        catch (UriFormatException)
        {
        }

        return null;
    }
    /// <summary>
    /// Answers one question that decides the transport design: can a plain HTTP client use the token the
    /// application obtained, or is the token bound to the live browser session?
    ///
    /// The same request is made twice, once from this process and once from inside the page, while the
    /// browser is still open. If only the in-page call succeeds, the session has to stay alive and the
    /// browser stays in the data path. If both succeed, the transport can be a plain HTTP client.
    /// </summary>
    private static async Task RunApiCheckAsync(
        IPage page,
        NetworkRecorder recorder,
        List<CapturedExchange> exchanges,
        CancellationToken cancellationToken)
    {
        List<CapturedExchange> drained;
        try
        {
            drained = (await recorder.DrainAsync(cancellationToken).ConfigureAwait(false)).ToList();
        }
        catch (PlaywrightException)
        {
            return;
        }

        exchanges.AddRange(drained);

        string? token = null;
        foreach (CapturedExchange exchange in drained)
        {
            if (!exchange.Request.Url.Contains("/navigator/oauth2/token", StringComparison.Ordinal) || exchange.Response?.BodyBytes is null)
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(exchange.Response.BodyBytes);
                if (document.RootElement.TryGetProperty("scope", out JsonElement scope)
                    && scope.GetString() == "mail_mailbox_r"
                    && document.RootElement.TryGetProperty("access_token", out JsonElement access))
                {
                    token = access.GetString();
                }
            }
            catch (JsonException)
            {
            }
        }

        if (token is null)
        {
            ProbeLog.Warn("Probe", "The API check found no mail_mailbox_r token to test.");
            return;
        }

        const string FoldersUrl = "https://webmail-cats-live.mail.com/mailbox/primary/folders";
        const string Accept = "application/vnd.ui.trinity.folders-v4+json; charset=utf-8";
        const string XuiApp = "mailcom.webmailer.mail-sidebar/5.3.9";

        // (a) from this process, replaying the application's own captured request with only the bearer
        // substituted, so that nothing else can be the reason for a refusal
        CapturedExchange? template = null;
        foreach (CapturedExchange exchange in drained)
        {
            if (exchange.Request.Url.Contains("/mailbox/primary/folders", StringComparison.Ordinal))
            {
                template = exchange;
                break;
            }
        }

        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            using HttpRequestMessage request = new(
                template is null ? HttpMethod.Get : new HttpMethod(template.Request.Method),
                template?.Request.Url ?? FoldersUrl);
            foreach (HeaderPair header in template?.Request.Headers ?? [])
            {
                if (header.Name.StartsWith(":", StringComparison.Ordinal) || header.Name.Equals("cookie", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (header.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                    continue;
                }

                if (header.Name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                request.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }

            if (template is not null && !string.IsNullOrEmpty(template.Request.PostData))
            {
                byte[] body = System.Text.Encoding.UTF8.GetBytes(template.Request.PostData);
                request.Content = new ByteArrayContent(body);
                if (!string.IsNullOrEmpty(template.Request.PostDataContentType))
                {
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", template.Request.PostDataContentType);
                }
            }

            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            string text = System.Text.Encoding.UTF8.GetString(payload);
            ProbeLog.Info("ApiCheck", "Replayed from the probe process: status " + response.StatusCode.ToString() + ", " + payload.Length.ToString(CultureInfo.InvariantCulture) + " bytes.");
            ProbeLog.Info("ApiCheck", "Replayed body: " + (text.Length > 400 ? text[..400] : text));
        }
        catch (HttpRequestException ex)
        {
            ProbeLog.Warn("ApiCheck", "Replayed from the probe process: " + ex.Message);
        }

        // (b) from inside the page, with the browser's own session
        try
        {
            string result = await page.EvaluateAsync<string>(
                "async ({ url, token, accept, xui }) => { try { const r = await fetch(url, { headers: { 'Accept': accept, 'Authorization': 'Bearer ' + token, 'X-UI-App': xui } }); const t = await r.text(); return 'status ' + r.status + ', ' + t.length + ' bytes'; } catch (e) { return 'error: ' + e.message; } }",
                new { url = FoldersUrl, token, accept = Accept, xui = XuiApp }).ConfigureAwait(false);
            ProbeLog.Info("ApiCheck", "From inside the page: " + result);
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Warn("ApiCheck", "From inside the page: " + ex.Message);
        }

        await ExploreTheApiAsync(drained, exchanges, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replays the application's own captured requests for the message list, a message body, a message
    /// source and an attachment, and reports the shape of each answer. It also checks whether reading a
    /// body changes the message's read state, which decides whether the archive can be built without
    /// marking the mailbox read.
    /// </summary>
    private static async Task ExploreTheApiAsync(
        List<CapturedExchange> drained,
        List<CapturedExchange> exchanges,
        CancellationToken cancellationToken)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

        Dictionary<string, string> tokens = [];
        foreach (CapturedExchange exchange in drained)
        {
            if (!exchange.Request.Url.Contains("/navigator/oauth2/token", StringComparison.Ordinal) || exchange.Response?.BodyBytes is null)
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(exchange.Response.BodyBytes);
                if (document.RootElement.TryGetProperty("scope", out JsonElement scope)
                    && document.RootElement.TryGetProperty("access_token", out JsonElement access))
                {
                    tokens[scope.GetString() ?? string.Empty] = access.GetString() ?? string.Empty;
                }
            }
            catch (JsonException)
            {
            }
        }

        CapturedExchange? listTemplate = null;
        foreach (CapturedExchange exchange in drained)
        {
            if (exchange.Request.Url.Contains("/Mailbox/Mail", StringComparison.Ordinal))
            {
                listTemplate = exchange;
                break;
            }
        }

        if (listTemplate is null)
        {
            ProbeLog.Warn("ApiCheck", "No message list request was captured, so the message API cannot be explored.");
            return;
        }

        string listToken = tokens.GetValueOrDefault("mail_mailbox_r", string.Empty);
        (int status, string body) = await ReplayAsync(http, listTemplate, listToken, cancellationToken).ConfigureAwait(false);
        ProbeLog.Info("ApiCheck", "Message list replay: status " + status.ToString(CultureInfo.InvariantCulture) + ", " + body.Length.ToString(CultureInfo.InvariantCulture) + " bytes.");
        if (status != 200)
        {
            ProbeLog.Info("ApiCheck", "Message list body: " + (body.Length > 300 ? body[..300] : body));
            return;
        }

        JsonDocument listDocument;
        try
        {
            listDocument = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return;
        }

        using (listDocument)
        {
            JsonElement list = listDocument.RootElement;
            ProbeLog.Info("ApiCheck", "totalCount " + list.GetProperty("totalCount").GetInt64().ToString(CultureInfo.InvariantCulture)
                + ", unreadCount " + list.GetProperty("unreadCount").GetInt64().ToString(CultureInfo.InvariantCulture)
                + ", elements " + list.GetProperty("mailListElements").GetArrayLength().ToString(CultureInfo.InvariantCulture));

            if (!list.TryGetProperty("mailListElements", out JsonElement elements) || elements.GetArrayLength() == 0)
            {
                return;
            }

            JsonElement first = elements[0].GetProperty("rawData");
            JsonElement attribute = first.GetProperty("attribute");
            string mailIdentifier = attribute.GetProperty("mailIdentifier").GetString() ?? string.Empty;
            ProbeLog.Info("ApiCheck", "First message: mailIdentifier present (" + (mailIdentifier.Length > 0).ToString(CultureInfo.InvariantCulture)
                + "), new=" + attribute.GetProperty("new").GetBoolean().ToString(CultureInfo.InvariantCulture)
                + ", flagged=" + attribute.GetProperty("flagged").GetBoolean().ToString(CultureInfo.InvariantCulture)
                + ", hasHtmlDisplayPart=" + attribute.GetProperty("hasHtmlDisplayPart").GetBoolean().ToString(CultureInfo.InvariantCulture)
                + ", hasDownloadableAttachments=" + attribute.GetProperty("hasDownloadableAttachments").GetBoolean().ToString(CultureInfo.InvariantCulture)
                + ", attachments=" + first.GetProperty("attachments").GetProperty("attachment").GetArrayLength().ToString(CultureInfo.InvariantCulture));

            string bodyUri = first.GetProperty("mailBodyURI").GetString() ?? string.Empty;
            string mailUri = first.GetProperty("mailURI").GetString() ?? string.Empty;
            ProbeLog.Info("ApiCheck", "mailBodyURI host/path: " + DescribeUri(bodyUri));
            ProbeLog.Info("ApiCheck", "mailURI host/path: " + DescribeUri(mailUri));

            // The body and the message resource, using the request templates the application used.
            foreach (string uri in new[] { bodyUri, mailUri })
            {
                if (uri.Length == 0)
                {
                    continue;
                }

                (int code, string payload) = await ReplayUriAsync(http, uri, tokens, drained, cancellationToken).ConfigureAwait(false);
                ProbeLog.Info("ApiCheck", "Fetch " + DescribeUri(uri) + ": status " + code.ToString(CultureInfo.InvariantCulture)
                    + ", " + payload.Length.ToString(CultureInfo.InvariantCulture) + " bytes, looks like " + DescribePayload(payload));
            }
        }
    }

    /// <summary>
    /// Replays a captured request with its own headers, substituting the bearer token.
    /// </summary>
    private static async Task<(int Status, string Body)> ReplayAsync(
        HttpClient http,
        CapturedExchange template,
        string token,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(new HttpMethod(template.Request.Method), template.Request.Url);
        foreach (HeaderPair header in template.Request.Headers)
        {
            if (header.Name.StartsWith(":", StringComparison.Ordinal) || header.Name.Equals("cookie", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (header.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                continue;
            }

            if (header.Name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(header.Name, header.Value);
        }

        if (!string.IsNullOrEmpty(template.Request.PostData))
        {
            byte[] body = System.Text.Encoding.UTF8.GetBytes(template.Request.PostData);
            request.Content = new ByteArrayContent(body);
            if (!string.IsNullOrEmpty(template.Request.PostDataContentType))
            {
                request.Content.Headers.TryAddWithoutValidation("Content-Type", template.Request.PostDataContentType);
            }
        }

        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return ((int)response.StatusCode, System.Text.Encoding.UTF8.GetString(payload));
        }
        catch (HttpRequestException ex)
        {
            return (0, ex.Message);
        }
    }

    /// <summary>
    /// Fetches a URI that the provider's own response pointed at, using the header set of the captured
    /// request that is closest to it, and the token whose scope matches the capability it needs.
    /// </summary>
    private static async Task<(int Status, string Body)> ReplayUriAsync(
        HttpClient http,
        string uri,
        Dictionary<string, string> tokens,
        List<CapturedExchange> drained,
        CancellationToken cancellationToken)
    {
        CapturedExchange? template = null;
        string bestMatch = string.Empty;
        foreach (CapturedExchange exchange in drained)
        {
            string url = exchange.Request.Url;
            string path = url.Split('?')[0];
            string target = uri.Split('?')[0];
            int common = CommonPrefixLength(path, target);
            if (common > bestMatch.Length)
            {
                bestMatch = path[..common];
                template = exchange;
            }
        }

        string token = tokens.GetValueOrDefault("mail_mailbox_r", string.Empty);
        if (template is not null && template.Request.Headers.Any(static h => h.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
        {
            token = tokens.GetValueOrDefault("mail_mailbox_r", token);
        }

        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        if (template is not null)
        {
            foreach (HeaderPair header in template.Request.Headers)
            {
                if (header.Name.StartsWith(":", StringComparison.Ordinal) || header.Name.Equals("cookie", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (header.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                    continue;
                }

                if (header.Name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                request.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }
        }
        else
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
        }

        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return ((int)response.StatusCode, System.Text.Encoding.UTF8.GetString(payload));
        }
        catch (HttpRequestException ex)
        {
            return (0, ex.Message);
        }
    }

    private static int CommonPrefixLength(string a, string b)
    {
        int length = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < length && a[i] == b[i])
        {
            i++;
        }

        return i;
    }
    private static string DescribeUri(string uri)
    {
        try
        {
            Uri parsed = new(uri);
            return parsed.Host + parsed.AbsolutePath;
        }
        catch (UriFormatException)
        {
            return uri.Length > 80 ? uri[..80] : uri;
        }
    }

    /// <summary>
    /// Describes a response without printing the operator's mail content: whether it looks like a MIME
    /// document, like HTML, or like JSON, and whether it begins with a header block.
    /// </summary>
    private static string DescribePayload(string payload)
    {
        string head = payload.Length > 200 ? payload[..200] : payload;
        if (head.TrimStart().StartsWith('{') || head.TrimStart().StartsWith('['))
        {
            return "JSON";
        }

        if (head.Contains("<html", StringComparison.OrdinalIgnoreCase) || head.Contains("<!doctype html", StringComparison.OrdinalIgnoreCase))
        {
            return "HTML";
        }

        bool headerBlock = head.Contains("Message-ID", StringComparison.OrdinalIgnoreCase)
            || head.Contains("Subject:", StringComparison.OrdinalIgnoreCase)
            || head.Contains("From:", StringComparison.OrdinalIgnoreCase)
            || head.Contains("MIME-Version", StringComparison.OrdinalIgnoreCase);
        return headerBlock ? "a MIME header block" : "unrecognised";
    }
    /// <summary>
    /// Writes a summary of the element vocabulary the application uses, including the elements inside shadow
    /// roots. This is how the selectors for an application that cannot be queried with a plain document
    /// query are discovered, rather than guessed.
    /// </summary>
    private static async Task DumpDomVocabularyAsync(IPage page, string outDir, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? summary;
        try
        {
            summary = await page.EvaluateAsync<string>(DomVocabularyScript).ConfigureAwait(false);
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Warn("Probe", "The DOM vocabulary could not be read: " + ex.Message);
            return;
        }
        catch (TimeoutException)
        {
            ProbeLog.Warn("Probe", "The DOM vocabulary read timed out.");
            return;
        }

        string path = Path.Combine(outDir, "dom-vocabulary.txt");
        await File.WriteAllTextAsync(path, summary ?? string.Empty, cancellationToken).ConfigureAwait(false);
        ProbeLog.Info("Probe", "Element vocabulary written to " + path);

        string[] lines = (summary ?? string.Empty).Split('\n');
        foreach (string line in lines.Take(40))
        {
            ProbeLog.Info("Probe", "  " + line);
        }
    }

    private const string DomVocabularyScript = """
        () => {
          const counts = new Map();
          const samples = new Map();
          const walk = (root) => {
            for (const el of root.querySelectorAll('*')) {
              const tag = el.tagName.toLowerCase();
              const cls = (el.getAttribute('class') || '').trim();
              const id = el.getAttribute('id') || '';
              const role = el.getAttribute('role') || '';
              const key = tag + (id ? '#' + id : '') + (cls ? '.' + cls.split(/\s+/).join('.') : '') + (role ? '[' + role + ']' : '');
              counts.set(key, (counts.get(key) || 0) + 1);
              if (!samples.has(key)) {
                const own = ((el.innerText || el.getAttribute('aria-label') || el.getAttribute('title') || el.getAttribute('placeholder') || '') + '').replace(/\s+/g, ' ').trim().slice(0, 70);
                const label = ((el.getAttribute('aria-label') || '') + ' ' + (el.getAttribute('title') || '')).trim();
                samples.set(key, (own.length ? own : label).slice(0, 70));
              }
              if (el.shadowRoot) { walk(el.shadowRoot); }
            }
          };
          walk(document);
          const lines = [...counts.entries()].sort((a, b) => b[1] - a[1]).map(([k, v]) => v + '  ' + k + '   | ' + (samples.get(k) || ''));
          return lines.join('\n');
        }
        """;    internal static async Task<LoginInteractionOutcome> RunLoginInteractionAsync(IPage page)
    {
        try
        {
            string? json = await page.EvaluateAsync<string>(LoginInteractionScript).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new LoginInteractionOutcome(null, null, false, false, PageSignals.SafeUrl(page), string.Empty, string.Empty);
            }

            return System.Text.Json.JsonSerializer.Deserialize<LoginInteractionOutcome>(json)
                ?? new LoginInteractionOutcome(null, null, false, false, PageSignals.SafeUrl(page), string.Empty, string.Empty);
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Info("Probe", "The login interaction was interrupted: " + ex.Message);
            return new LoginInteractionOutcome(null, null, false, false, PageSignals.SafeUrl(page), string.Empty, string.Empty);
        }
        catch (TimeoutException)
        {
            ProbeLog.Info("Probe", "The login interaction timed out.");
            return new LoginInteractionOutcome(null, null, false, false, PageSignals.SafeUrl(page), string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// Builds a locator for a described field. The element is addressed by its own attributes and
    /// restricted to visible elements, so the locator does not depend on the order of the inputs.
    /// </summary>
    private static ILocator? BuildFieldLocator(IPage page, LoginFieldDescriptor descriptor)
    {
        string id = descriptor.Id.Trim();
        if (id.Length > 0)
        {
            return page.Locator("[id=\"" + id.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"]:visible").First;
        }

        string name = descriptor.Name.Trim();
        if (name.Length > 0)
        {
            return page.Locator("input[name=\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"]:visible").First;
        }

        string type = descriptor.Type.Trim();
        if (type.Length > 0)
        {
            return page.Locator("input[type=\"" + type.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"]:visible").First;
        }

        return null;
    }
    private static async Task<(LoginAssistInfo Info, string? Note)> AssistCredentialsAsync(
        IPage page,
        CaptureOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string user = options.User?.Trim() ?? string.Empty;
        if (user.Length == 0)
        {
            ProbeLog.Info("Probe", "No --user supplied. Complete the login in the browser window (use --headed for manual MFA, CAPTCHA or device trust prompts).");
            return (new LoginAssistInfo(false, false, false, false, "human", "No --user supplied; the human completes the login form."), null);
        }

        LoginAssistInfo info = new(true, false, false, false, "human", "The email or password field could not be located; the human completes the login form.");
        try
        {
            // The provider may still be running a consent or cookie flow that reloads the page. Interacting
            // with a page that is about to be rebuilt is a race, so wait for the URL to settle first.
            await WaitForStablePageAsync(page, cancellationToken).ConfigureAwait(false);

            LoginInteractionOutcome interaction = await RunLoginInteractionAsync(page).ConfigureAwait(false);
            if (interaction.Navigated)
            {
                ProbeLog.Warn("Probe", "The login control navigated to " + interaction.To + " instead of opening a login form.");
                try
                {
                    await page.GoBackAsync(new PageGoBackOptions { Timeout = 15000 }).ConfigureAwait(false);
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    interaction = await RunLoginInteractionAsync(page).ConfigureAwait(false);
                }
                catch (PlaywrightException ex)
                {
                    ProbeLog.Info("Probe", "The page could not be restored after the login control navigated: " + ex.Message);
                }
            }

            if (interaction.Opened && interaction.Email is not null)
            {
                ProbeLog.Info("Probe", "The provider's login form is visible (control '" + interaction.Label + "').");
                info = info with { Note = "The provider's login form was located and opened by the probe." };
            }

            if (interaction.Email is null)
            {
                ProbeLog.Warn("Probe", "No visible email or username field belonging to a login form was found; leaving the form to the human.");
                return (info, "No visible email or username field was found; the human completes the login form.");
            }

            ILocator? emailField = BuildFieldLocator(page, interaction.Email);
            if (emailField is null)
            {
                ProbeLog.Warn("Probe", "The login email field could not be addressed; leaving the form to the human.");
                return (info, "The login email field could not be addressed; the human completes the login form.");
            }

            await emailField.FillAsync(user, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);
            ProbeLog.Info("Probe", "Filled the email or username field from --user (value not logged).");
            info = info with
            {
                EmailFilled = true,
                PathTaken = "assisted-email",
                Note = "Email field filled from --user; password left to the human.",
            };

            ILocator? passwordField = interaction.Password is null ? null : BuildFieldLocator(page, interaction.Password);
            if (passwordField is null)
            {
                ProbeLog.Info("Probe", "No visible password field found yet; leaving password entry to the human.");
                return (info, "Email filled from --user; no password field was visible so password entry is left to the human.");
            }

            info = info with { PasswordFieldFound = true };
            string? password = Environment.GetEnvironmentVariable(PasswordEnvironmentVariable);
            if (string.IsNullOrEmpty(password))
            {
                ProbeLog.Info("Probe", PasswordEnvironmentVariable + " is not set; leaving password entry to the human.");
                return (
                    info with { Note = "Email filled from --user; password field left to the human because " + PasswordEnvironmentVariable + " is not set." },
                    "Email filled from --user; password not filled because " + PasswordEnvironmentVariable + " is not set.");
            }

            await passwordField.FillAsync(password, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);
            ProbeLog.Info("Probe", "Filled the password field from " + PasswordEnvironmentVariable + " (value not logged).");

            // Submit the login. This is a credential submission, which is what any mail client does on the
            // operator's behalf. It is not the circumvention of a challenge. If a challenge appears, the
            // wait loop detects it, reports it, and waits for the human to complete it.
            bool submitted = await SubmitLoginFormAsync(passwordField).ConfigureAwait(false);
            if (submitted)
            {
                ProbeLog.Info("Probe", "Submitted the login form. If a challenge appears it will be reported and left to the human.");
            }
            else
            {
                ProbeLog.Warn("Probe", "The login form submit control was not found; the human presses Log in.");
            }

            info = info with
            {
                PasswordFilledFromEnv = true,
                PathTaken = submitted ? "assisted-email-password-and-submit" : "assisted-email-and-password",
                Note = "Email filled from --user and password filled from " + PasswordEnvironmentVariable
                    + (submitted ? "; the login form was submitted by the probe." : "; form submission is left to the human."),
            };
            return (info, null);
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Warn("Probe", "Credential assistance stopped: " + ex.Message);
            return (info, "Credential assistance stopped early before the form was completely filled.");
        }
        catch (TimeoutException)
        {
            ProbeLog.Warn("Probe", "Credential assistance timed out.");
            return (info, "Credential assistance timed out before the form was completely filled.");
        }
    }

    private static async Task<(LoginState State, bool ChallengeDetected, List<string> ChallengeDetails)> WaitForLoginAsync(
        IPage page,
        string loginUrl,
        int waitSeconds,
        IReadOnlySet<string> baselineCookieKeys,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(waitSeconds);
        bool challengeDetected = false;
        List<string> challengeDetails = [];
        string lastReasonSet = string.Empty;
        DateTimeOffset nextProgressLog = DateTimeOffset.UtcNow.AddSeconds(10);

        ProbeLog.Info(
            "Probe",
            "Waiting up to " + waitSeconds.ToString(CultureInfo.InvariantCulture)
            + " seconds for login to complete. Complete sign-in, including any MFA, CAPTCHA or device trust prompt, manually in the browser window. The probe never attempts to solve challenges.");

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ChallengeDetection challenge = await PageSignals.DetectChallengeAsync(page, cancellationToken).ConfigureAwait(false);
            if (challenge.Detected)
            {
                challengeDetected = true;
                string joined = string.Join(", ", challenge.Reasons);
                if (!string.Equals(joined, lastReasonSet, StringComparison.Ordinal))
                {
                    lastReasonSet = joined;
                    foreach (string reason in challenge.Reasons)
                    {
                        if (!challengeDetails.Contains(reason, StringComparer.Ordinal))
                        {
                            challengeDetails.Add(reason);
                        }
                    }

                    ProbeLog.Warn("Probe", "AUTH_CHALLENGE_DETECTED: " + joined + ". Complete the challenge manually in the browser window; the probe will keep waiting.");
                }
            }

            LoginState state = await PageSignals.GetLoginStateAsync(page, loginUrl, baselineCookieKeys, cancellationToken).ConfigureAwait(false);
            if (state.LoggedIn)
            {
                return (state, challengeDetected, challengeDetails);
            }

            if (DateTimeOffset.UtcNow >= nextProgressLog)
            {
                nextProgressLog = DateTimeOffset.UtcNow.AddSeconds(10);
                int remaining = Math.Max(0, (int)Math.Ceiling((deadline - DateTimeOffset.UtcNow).TotalSeconds));
                ProbeLog.Info("Probe", "Still waiting for login (" + remaining.ToString(CultureInfo.InvariantCulture) + " seconds remaining). Current URL: " + PageSignals.SafeUrl(page));
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        return (new LoginState(false, false, false, PageSignals.SafeUrl(page), []), challengeDetected, challengeDetails);
    }

    private static async Task<SendInfo> RunSendFlowAsync(IPage page, int waitSeconds, CancellationToken cancellationToken)
    {
        ProbeLog.Warn("Probe", "SEND CONFIRMATION REQUIRED: --allow-send was passed. Type SEND (exactly, uppercase) and press Enter to enable the send step. Any other input refuses sending.");
        Console.Out.Write("Type SEND to enable the send step: ");
        Console.Out.Flush();
        string? confirmation;
        try
        {
            confirmation = Console.In.ReadLine();
        }
        catch (IOException)
        {
            confirmation = null;
        }

        if (!string.Equals(confirmation?.Trim(), "SEND", StringComparison.Ordinal))
        {
            ProbeLog.Info("Probe", "Send step refused: confirmation did not match SEND.");
            return new SendInfo(true, false, false, false, "Send step was requested but refused because the typed confirmation did not match SEND.");
        }

        bool composeOpened = false;
        try
        {
            ILocator? composeTrigger = await FindFirstVisibleAsync(page, _composeSelectors).ConfigureAwait(false);
            if (composeTrigger is not null)
            {
                await composeTrigger.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                composeOpened = true;
                try
                {
                    await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 3000 }).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
                catch (PlaywrightException)
                {
                }

                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                ProbeLog.Warn("Probe", "No generic compose control was found; open the compose form manually in the browser window.");
            }
        }
        catch (PlaywrightException ex)
        {
            ProbeLog.Warn("Probe", "Could not click a compose control automatically: " + ex.Message);
        }

        Console.Out.WriteLine(composeOpened
            ? "The compose view was opened in the browser window."
            : "Please open the compose view in the browser window.");
        Console.Out.WriteLine("Fill in a recipient you are authorized to send to, review the message, and SEND IT YOURSELF in the browser window. The probe will not click send.");
        Console.Out.WriteLine("Press Enter here when you are done, or type SKIP and press Enter to skip the send step.");
        Console.Out.Flush();
        string? completion;
        try
        {
            completion = Console.In.ReadLine();
        }
        catch (IOException)
        {
            completion = null;
        }

        if (string.Equals(completion?.Trim(), "SKIP", StringComparison.OrdinalIgnoreCase))
        {
            return new SendInfo(true, true, true, false, "Confirmed with SEND, but the human skipped the send step.");
        }

        try
        {
            int settleSeconds = Math.Clamp(waitSeconds, 3, 30);
            await page.WaitForLoadStateAsync(
                LoadState.NetworkIdle,
                new PageWaitForLoadStateOptions { Timeout = settleSeconds * 1000 }).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (PlaywrightException)
        {
        }

        ProbeLog.Info("Probe", "Send step finished. Any traffic the human triggered has been recorded and redacted.");
        return new SendInfo(true, true, true, true, "The human confirmed with SEND and submitted any message manually in the browser window; the probe only recorded the traffic.");
    }

    private static async Task<ILocator?> FindFirstVisibleAsync(IPage page, string[] selectors)
    {
        foreach (string selector in selectors)
        {
            // The :visible pseudo class filters inside the locator, so every match is considered. Checking
            // only the first match of a selector misses the field when the first match is hidden, which is
            // exactly the case for a provider that hides its login form in a collapsed layer.
            ILocator all = page.Locator(selector + ":visible");
            try
            {
                if (await all.CountAsync().ConfigureAwait(false) == 0)
                {
                    continue;
                }

                return all.First;
            }
            catch (PlaywrightException)
            {
            }
            catch (TimeoutException)
            {
            }
        }

        return null;
    }

    private static string SafeName(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        char[] characters = value.ToCharArray();
        for (int i = 0; i < characters.Length; i++)
        {
            if (Array.IndexOf(invalid, characters[i]) >= 0 || char.IsWhiteSpace(characters[i]))
            {
                characters[i] = '-';
            }
        }

        string result = new string(characters).Trim('-');
        return result.Length == 0 ? "capture" : result;
    }
}
