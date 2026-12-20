using System.Globalization;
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
    bool AllowSend);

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

        using IPlaywright playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        IBrowserContext? context = null;
        NetworkRecorder recorder = new();

        try
        {
            BrowserTypeLaunchPersistentContextOptions launchOptions = new()
            {
                Headless = !options.Headed,
                AcceptDownloads = true,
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

                (bool loggedIn, bool challengeDetected, List<string> detectedChallengeDetails) = await WaitForLoginAsync(
                    page,
                    loginUrl,
                    options.WaitSeconds,
                    cancellationToken).ConfigureAwait(false);
                authenticated = loggedIn;
                authChallengeDetected = challengeDetected;
                challengeDetails = detectedChallengeDetails;

                if (authenticated)
                {
                    ProbeLog.Info("Probe", "Login completed. Current URL: " + PageSignals.SafeUrl(page));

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
                exchanges = (await recorder.DrainAsync(CancellationToken.None).ConfigureAwait(false)).ToList();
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
            ILocator? emailField = await FindFirstVisibleAsync(page, _emailSelectors).ConfigureAwait(false);
            if (emailField is null)
            {
                ProbeLog.Warn("Probe", "No visible email or username field matched the generic selectors; leaving the form to the human.");
                return (info, "No visible email or username field was found; the human completes the login form.");
            }

            await emailField.FillAsync(user, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);
            ProbeLog.Info("Probe", "Filled the email or username field from --user (value not logged).");
            info = info with
            {
                EmailFilled = true,
                PathTaken = "assisted-email",
                Note = "Email field filled from --user; password left to the human.",
            };

            ILocator? passwordField = await FindFirstVisibleAsync(page, _passwordSelectors).ConfigureAwait(false);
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
            info = info with
            {
                PasswordFilledFromEnv = true,
                PathTaken = "assisted-email-and-password",
                Note = "Email filled from --user and password filled from " + PasswordEnvironmentVariable + "; form submission is left to the human.",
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

    private static async Task<(bool Authenticated, bool ChallengeDetected, List<string> ChallengeDetails)> WaitForLoginAsync(
        IPage page,
        string loginUrl,
        int waitSeconds,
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

            LoginState state = await PageSignals.GetLoginStateAsync(page, loginUrl, cancellationToken).ConfigureAwait(false);
            if (state.LoggedIn)
            {
                return (true, challengeDetected, challengeDetails);
            }

            if (DateTimeOffset.UtcNow >= nextProgressLog)
            {
                nextProgressLog = DateTimeOffset.UtcNow.AddSeconds(10);
                int remaining = Math.Max(0, (int)Math.Ceiling((deadline - DateTimeOffset.UtcNow).TotalSeconds));
                ProbeLog.Info("Probe", "Still waiting for login (" + remaining.ToString(CultureInfo.InvariantCulture) + " seconds remaining). Current URL: " + PageSignals.SafeUrl(page));
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        return (false, challengeDetected, challengeDetails);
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
            ILocator all = page.Locator(selector);
            try
            {
                if (await all.CountAsync().ConfigureAwait(false) == 0)
                {
                    continue;
                }

                ILocator first = all.First;
                if (await first.IsVisibleAsync().ConfigureAwait(false))
                {
                    return first;
                }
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
