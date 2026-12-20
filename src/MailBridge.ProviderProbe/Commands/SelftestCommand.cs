using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MailBridge.ProviderProbe.Capture;
using MailBridge.ProviderProbe.Fake;
using MailBridge.ProviderProbe.Logging;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;
using Microsoft.Playwright;

namespace MailBridge.ProviderProbe.Commands;

internal sealed record SelftestOptions(string? OutDir);

/// <summary>
/// Implements <c>probe selftest [--out &lt;dir&gt;]</c>. Runs unit level redactor and inventory checks,
/// starts the local fake webmail server, drives Chromium headless through login, challenge, folders,
/// message detail, raw download, attachment, incremental refresh, fake compose send, generic exploration
/// and a simulated 401, then verifies the emitted artifacts and that no browser process is left behind.
/// No real credentials and no internet access are used.
/// </summary>
internal static class SelftestCommand
{
    private const string FakeProviderLabel = "fake-webmail-selftest";

    public static async Task<int> RunAsync(SelftestOptions options, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        string outDir = string.IsNullOrWhiteSpace(options.OutDir)
            ? Path.Combine(Path.GetTempPath(), "mailbridge-probe-selftest-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture))
            : Path.GetFullPath(options.OutDir);
        Directory.CreateDirectory(outDir);

        ProbeLog.Info("Selftest", "Starting selftest. Output directory: " + outDir);
        List<SelfTestAssertion> assertions = [];
        object gate = new();

        void Check(string name, bool passed, string detail)
        {
            string safeDetail = detail ?? string.Empty;
            lock (gate)
            {
                assertions.Add(new SelfTestAssertion(name, passed, safeDetail));
            }

            Console.Out.WriteLine((passed ? "[PASS] " : "[FAIL] ") + name + ": " + safeDetail);
            Console.Out.Flush();
            if (passed)
            {
                ProbeLog.Info("Selftest", name + " passed");
            }
            else
            {
                ProbeLog.Warn("Selftest", name + " failed: " + safeDetail);
            }
        }

        SelftestState state = new();
        DateTimeOffset finishedAtUtc;

        try
        {
            await SelftestChecks.RunAllAsync(Check, outDir, cancellationToken).ConfigureAwait(false);
            await RunBrowserSelftestAsync(outDir, Check, state, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Check("selftest.completed", false, "Selftest was canceled before completion.");
        }
#pragma warning disable CA1031 // A selftest must turn any unexpected failure into a failed report instead of crashing without one.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Check("selftest.completed", false, "Unexpected failure: " + ex.GetType().Name + ": " + ex.Message);
        }

        finishedAtUtc = DateTimeOffset.UtcNow;
        int passedCount = assertions.Count(static item => item.Passed);
        int failedCount = assertions.Count - passedCount;
        string result = failedCount == 0 ? "PASS" : "FAIL";

        SelfTestReportDocument report = new()
        {
            Result = result,
            Passed = passedCount,
            Failed = failedCount,
            StartedAtUtc = startedAtUtc,
            FinishedAtUtc = finishedAtUtc,
            OutDir = outDir,
            ObservedEndpoints = state.ObservedEndpoints,
            InventoryEntryCount = state.InventoryEntryCount,
            Assertions = assertions,
        };
        await ProbeJson.WriteFileAsync(Path.Combine(outDir, "selftest-report.json"), report, CancellationToken.None).ConfigureAwait(false);

        Console.Out.WriteLine();
        Console.Out.WriteLine("SELFTEST RESULT: " + result + " (" + passedCount.ToString(CultureInfo.InvariantCulture) + " passed, " + failedCount.ToString(CultureInfo.InvariantCulture) + " failed)");
        Console.Out.WriteLine("Artifacts: " + outDir);
        if (failedCount > 0)
        {
            Console.Out.WriteLine("Failed assertions:");
            foreach (SelfTestAssertion assertion in assertions.Where(static item => !item.Passed))
            {
                Console.Out.WriteLine("  - " + assertion.Name + ": " + assertion.Detail);
            }
        }

        Console.Out.Flush();
        return failedCount == 0 ? 0 : 1;
    }

    private static async Task RunBrowserSelftestAsync(
        string outDir,
        Action<string, bool, string> check,
        SelftestState state,
        CancellationToken cancellationToken)
    {
        await using FakeWebmailServer server = FakeWebmailServer.Start();
        check(
            "server.fake-webmail-started",
            server.Port > 0,
            "Fake webmail listening on " + server.BaseUrl + " (loopback only, no credentials, no internet).");

        BrowserDriveResult? drive;
        IReadOnlySet<int> launchedProcessIds = new HashSet<int>();
        try
        {
            drive = await RunDriveAsync(server.BaseUrl, check, cancellationToken, launchedProcessIds).ConfigureAwait(false);
        }
        catch (PlaywrightException ex)
        {
            check("browser.drive", false, "Browser drive failed: " + ex.Message);
            drive = null;
        }
        catch (TimeoutException ex)
        {
            check("browser.drive", false, "Browser drive timed out: " + ex.Message);
            drive = null;
        }

        if (drive is null)
        {
            return;
        }

        IReadOnlySet<int> remaining = await BrowserProcessInspector.WaitForProbeBrowserExitAsync(
            launchedProcessIds,
            TimeSpan.FromSeconds(5),
            CancellationToken.None).ConfigureAwait(false);
        check(
            "browser.no-orphan-processes",
            remaining.Count == 0,
            remaining.Count == 0
                ? "No new Chromium or headless_shell processes remain after the browser closed."
                : "Lingering browser process ids: " + string.Join(", ", remaining.OrderBy(static id => id)));

        if (!drive.DriveCompleted || drive.Exchanges.Count == 0)
        {
            return;
        }

        await RunArtifactChecksAsync(drive, outDir, check, state).ConfigureAwait(false);
    }

    private static async Task<BrowserDriveResult> RunDriveAsync(
        string baseUrl,
        Action<string, bool, string> check,
        CancellationToken cancellationToken,
        IReadOnlySet<int> launchedProcessIds)
    {
        bool authenticated = false;
        bool authenticatedChallengeDetected = false;
        List<string> challengeReasons = [];
        string browserVersion = "unknown";
        bool driveCompleted = false;
        string? driveFailure = null;
        ExplorationSummary exploration = new(0, false, 0, []);
        IReadOnlyList<SessionExpiryIndicator> pageIndicators = [];
        List<CapturedExchange> exchanges = [];
        List<CapturedCookie> cookies = [];

        using IPlaywright playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        IBrowser? browser = null;
        IBrowserContext? context = null;
        NetworkRecorder recorder = new();

        try
        {
            // Snapshot the machine wide browser process list either side of the launch, so the orphan check
            // below only judges the processes this run started. A browser started by another program on the
            // same machine is not an orphan of this run.
            IReadOnlySet<int> processesBeforeLaunch = BrowserProcessInspector.FindProbeBrowserProcessIds();
            browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true }).ConfigureAwait(false);
            browserVersion = browser.Version;
            HashSet<int> launched = new(BrowserProcessInspector.FindProbeBrowserProcessIds());
            launched.ExceptWith(processesBeforeLaunch);
            launchedProcessIds = launched;
            check("browser.launched", true, "Chromium headless launched (version " + browserVersion + ").");

            context = await browser.NewContextAsync(new BrowserNewContextOptions { AcceptDownloads = true }).ConfigureAwait(false);
            recorder.Attach(context);
            IPage page = await context.NewPageAsync().ConfigureAwait(false);
            page.Download += (_, download) => ProbeLog.Debug("Selftest", "Browser download triggered: " + download.SuggestedFilename);

            await page.GotoAsync(
                baseUrl + "/login",
                new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 }).ConfigureAwait(false);

            await page.FillAsync("#email", FakeMail.TestEmail).ConfigureAwait(false);
            await page.FillAsync("#password", FakeMail.TestPassword).ConfigureAwait(false);
            await page.ClickAsync("#sign-in-button").ConfigureAwait(false);
            await page.WaitForSelectorAsync(
                "#challenge-step",
                new PageWaitForSelectorOptions { State = WaitForSelectorState.Visible, Timeout = 15000 }).ConfigureAwait(false);

            ChallengeDetection detection = await PageSignals.DetectChallengeAsync(page, cancellationToken).ConfigureAwait(false);
            authenticatedChallengeDetected = detection.Detected;
            challengeReasons.AddRange(detection.Reasons);
            check(
                "challenge.detector",
                detection.Detected && detection.Reasons.Count > 0,
                "Generic challenge detector recognized the fake verification step (" + string.Join(", ", detection.Reasons) + ").");

            await page.FillAsync("#challenge-code", FakeMail.ChallengeCode).ConfigureAwait(false);
            await page.ClickAsync("#challenge-verify").ConfigureAwait(false);
            await page.WaitForSelectorAsync(
                "#folder-list .folder-item",
                new PageWaitForSelectorOptions { State = WaitForSelectorState.Visible, Timeout = 15000 }).ConfigureAwait(false);
            authenticated = true;
            check("drive.authenticated", true, "Login, challenge verification and folder list rendering completed at " + PageSignals.SafeUrl(page) + ".");

            await page.Locator("#folder-list .folder-item[data-folder=\"INBOX\"]").First.ClickAsync().ConfigureAwait(false);
            await page.WaitForSelectorAsync(
                "#message-list .message-row",
                new PageWaitForSelectorOptions { State = WaitForSelectorState.Visible, Timeout = 15000 }).ConfigureAwait(false);

            await page.Locator("#message-list .message-row .open-message").First.ClickAsync().ConfigureAwait(false);
            await page.WaitForSelectorAsync(
                "#raw-download",
                new PageWaitForSelectorOptions { State = WaitForSelectorState.Visible, Timeout = 15000 }).ConfigureAwait(false);

            _ = await page.RunAndWaitForResponseAsync(
                () => page.ClickAsync("#raw-download"),
                response => response.Url.EndsWith("/raw", StringComparison.Ordinal),
                new PageRunAndWaitForResponseOptions { Timeout = 15000 }).ConfigureAwait(false);
            await page.WaitForTimeoutAsync(150).ConfigureAwait(false);

            _ = await page.RunAndWaitForResponseAsync(
                () => page.ClickAsync("#attachment-0"),
                response => response.Url.EndsWith("/attachment/0", StringComparison.Ordinal),
                new PageRunAndWaitForResponseOptions { Timeout = 15000 }).ConfigureAwait(false);
            await page.WaitForTimeoutAsync(150).ConfigureAwait(false);

            _ = await page.RunAndWaitForResponseAsync(
                () => page.ClickAsync("#refresh-button"),
                response => response.Url.Contains("since=", StringComparison.Ordinal),
                new PageRunAndWaitForResponseOptions { Timeout = 15000 }).ConfigureAwait(false);

            await page.ClickAsync("#compose-button").ConfigureAwait(false);
            await page.WaitForSelectorAsync(
                "#compose-form",
                new PageWaitForSelectorOptions { State = WaitForSelectorState.Visible, Timeout = 10000 }).ConfigureAwait(false);
            await page.FillAsync("#compose-to", "ada@example.test").ConfigureAwait(false);
            await page.FillAsync("#compose-subject", "Probe harness selftest").ConfigureAwait(false);
            await page.FillAsync("#compose-body", "This message is sent to the local fake webmail server only.").ConfigureAwait(false);
            _ = await page.RunAndWaitForResponseAsync(
                () => page.ClickAsync("#compose-send"),
                response => response.Url.EndsWith("/api/send", StringComparison.Ordinal),
                new PageRunAndWaitForResponseOptions { Timeout = 15000 }).ConfigureAwait(false);
            check("drive.fake-compose-send", true, "Submitted the fake compose form to the local fake /api/send endpoint only.");

            await page.GotoAsync(
                baseUrl + "/app",
                new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 }).ConfigureAwait(false);
            await page.WaitForSelectorAsync(
                "#folder-list .folder-item",
                new PageWaitForSelectorOptions { State = WaitForSelectorState.Visible, Timeout = 10000 }).ConfigureAwait(false);

            GenericExplorer explorer = new();
            exploration = await explorer.ExploreAsync(page, baseUrl + "/app", cancellationToken).ConfigureAwait(false);
            check(
                "explorer.fake-app",
                exploration.CandidateActionsVisited >= 1 && exploration.MessageRowOpened && exploration.DetailActionsVisited >= 1,
                "Generic explorer visited " + exploration.CandidateActionsVisited.ToString(CultureInfo.InvariantCulture)
                + " navigation candidates, opened a message row: " + exploration.MessageRowOpened.ToString(CultureInfo.InvariantCulture)
                + ", clicked " + exploration.DetailActionsVisited.ToString(CultureInfo.InvariantCulture) + " detail controls.");

            // Regression coverage for two defects that only showed up against a real provider. A public
            // landing page mentions mail vocabulary and must not be mistaken for a mailbox, and a login form
            // hidden in a collapsed layer must be found and opened rather than left to a blind click.
            IPage landingPage = await context.NewPageAsync().ConfigureAwait(false);
            await landingPage.GotoAsync(
                baseUrl + "/landing",
                new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 }).ConfigureAwait(false);

            LoginState landingState = await PageSignals.GetLoginStateAsync(landingPage, baseUrl + "/landing", null, cancellationToken).ConfigureAwait(false);
            check(
                "login.landing-not-authenticated",
                !landingState.LoggedIn,
                "A public landing page that mentions inbox, sent, drafts, spam and trash is not reported as authenticated (markers: "
                + string.Join(", ", landingState.Markers) + ").");

            CaptureCommand.LoginInteractionOutcome interaction = await CaptureCommand.RunLoginInteractionAsync(landingPage).ConfigureAwait(false);
            check(
                "login.hidden-form-revealed",
                interaction.Email is not null
                && string.Equals(interaction.Email.Id, "login-email", StringComparison.Ordinal)
                && interaction.Password is not null,
                "The login form hidden in a collapsed layer was opened and its fields found (email id '"
                + (interaction.Email?.Id ?? "none") + "', password field found: " + (interaction.Password is not null).ToString(CultureInfo.InvariantCulture) + ").");

            bool newsletterFilled = await landingPage.EvaluateAsync<bool>(
                "() => { const el = document.querySelector('#newsletter-email'); return el !== null && el.value.length > 0; }").ConfigureAwait(false);
            check(
                "login.newsletter-not-selected",
                !newsletterFilled,
                "The unrelated newsletter field on the landing page was not chosen as the account field.");

            await landingPage.CloseAsync().ConfigureAwait(false);
            ProbeLog.Info("Selftest", "Simulating an expired session with a 401 response.");
            _ = await page.EvaluateAsync<int>(
                "async () => { const response = await fetch('/api/folders?simulate=401', { headers: { 'Authorization': 'Bearer ' + sessionStorage.getItem('fake_token') } }); await response.text(); return response.status; }")
                .WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
            await page.WaitForTimeoutAsync(150).ConfigureAwait(false);
            ProbeLog.Info("Selftest", "Simulated 401 response received.");

            if (authenticated)
            {
                bool passwordVisible = await PageSignals.IsLoginFormVisibleAsync(page, cancellationToken).ConfigureAwait(false);
                pageIndicators = ExpiredAuthDetector.FromPage(passwordVisible, PageSignals.SafeUrl(page), DateTimeOffset.UtcNow);
            }

            driveCompleted = true;
        }
        catch (PlaywrightException ex)
        {
            driveFailure = "Playwright failure: " + ex.Message;
        }
        catch (TimeoutException ex)
        {
            driveFailure = "Timeout: " + ex.Message;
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

            ProbeLog.Info("Selftest", "Draining recorded network exchanges.");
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

            ProbeLog.Info("Selftest", "Closing browser context.");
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
            }

            ProbeLog.Info("Selftest", "Closing browser.");

            if (browser is not null)
            {
                try
                {
                    await browser.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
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
            }
        }

        if (!driveCompleted)
        {
            check("browser.drive", false, driveFailure ?? "Browser drive did not complete.");
        }

        IReadOnlyList<SessionExpiryIndicator> expiryIndicators = ExpiredAuthDetector.FromExchanges(exchanges);
        if (pageIndicators.Count > 0)
        {
            expiryIndicators = [.. expiryIndicators, .. pageIndicators];
        }

        return new BrowserDriveResult
        {
            Exchanges = exchanges,
            Cookies = cookies,
            Authenticated = authenticated,
            ChallengeDetected = authenticatedChallengeDetected,
            ChallengeReasons = challengeReasons,
            Exploration = exploration,
            BrowserVersion = browserVersion,
            DriveCompleted = driveCompleted,
            DriveFailure = driveFailure,
            ExpiryIndicators = expiryIndicators,
            SessionExpired = expiryIndicators.Count > 0,
            ResponseCount = exchanges.Count(static exchange => exchange.Response is not null),
        };
    }

    private static async Task RunArtifactChecksAsync(
        BrowserDriveResult drive,
        string outDir,
        Action<string, bool, string> check,
        SelftestState state)
    {
        DateTimeOffset generatedAtUtc = DateTimeOffset.UtcNow;
        string loginUrl = GetOriginFromExchanges(drive.Exchanges) + "/login";

        ProbeArtifactsResult artifacts = await ProbeArtifactWriter.WriteAsync(
            outDir,
            FakeProviderLabel,
            "selftest",
            drive.Exchanges,
            generatedAtUtc,
            CancellationToken.None).ConfigureAwait(false);

        EndpointInventoryDocument inventory = artifacts.Inventory;
        state.InventoryEntryCount = inventory.Entries.Count;
        state.ObservedEndpoints.AddRange(inventory.Entries.Select(static entry => entry.Method + " " + entry.Path));

        string cookiesPath = Path.Combine(outDir, "secrets", "cookies.json");
        await ProbeJson.WriteFileAsync(
            cookiesPath,
            new
            {
                sensitive = true,
                warning = "Contains live browser cookie values for the probe session. Treat as credentials. Never commit, copy or share.",
                generatedAtUtc,
                provider = FakeProviderLabel,
                cookies = drive.Cookies.Select(static cookie => new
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

        string reportPath = Path.Combine(outDir, "probe-report.json");
        ProbeReportDocument probeReport = new()
        {
            Provider = FakeProviderLabel,
            Mode = "selftest",
            StartedAtUtc = generatedAtUtc,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            TargetUrl = new Redactor().RedactUrl(loginUrl, "probe-report.targetUrl"),
            ProfileDirectory = null,
            Headed = false,
            BrowserVersion = drive.BrowserVersion,
            Authenticated = drive.Authenticated,
            AuthChallengeDetected = drive.ChallengeDetected,
            AuthChallengeDetails = drive.ChallengeReasons,
            LoginAssist = new LoginAssistInfo(false, false, true, false, "selftest-fixture", "Selftest fills the local fake login form with fixture values."),
            SessionExpired = drive.SessionExpired,
            SessionExpiryIndicators = drive.ExpiryIndicators,
            Cookies = drive.Cookies.Select(static cookie => new CookieSummary(
                cookie.Name,
                cookie.Domain,
                cookie.Path,
                cookie.ExpiresUtc,
                cookie.HttpOnly,
                cookie.Secure,
                cookie.SameSite)).ToList(),
            SensitiveArtifacts =
            [
                new SensitiveArtifact("captured-bodies", "message-content", "Captured response bodies including raw MIME and attachments. Contains message content. Never commit."),
                new SensitiveArtifact("secrets/cookies.json", "cookie-values", "Browser cookie values for the session. Treat as credentials. Never commit."),
                new SensitiveArtifact("network.har", "browser-traffic", "Redacted headers, URLs and bodies, but still contains message metadata and captured text. Confidential."),
            ],
            Network = new NetworkSummary(
                drive.Exchanges.Count,
                drive.ResponseCount,
                artifacts.StoredBodyCount,
                artifacts.MimeLikeCount,
                drive.Exchanges.Count(static exchange => exchange.Response is null)),
            Artifacts = new ArtifactPaths(
                "network.har",
                "endpoint-inventory.json",
                "endpoint-inventory.md",
                "redaction-report.json",
                "secrets/cookies.json",
                "captured-bodies"),
            Exploration = drive.Exploration,
            Send = new SendInfo(false, false, false, false, "Selftest posts only to the local fake webmail server; no real mail is sent."),
            Canceled = false,
            Notes =
            [
                "Selftest traffic goes to a local fake webmail server on 127.0.0.1 only.",
                "The final /api/folders?simulate=401 request intentionally simulates an expired session.",
                "Captured bodies contain fake message content and are still treated as confidential artifacts.",
            ],
        };
        await ProbeJson.WriteFileAsync(reportPath, probeReport, CancellationToken.None).ConfigureAwait(false);

        // Expected endpoints.
        (string Method, string Path)[] expectedApi =
        [
            ("POST", "/api/login"),
            ("GET", "/api/challenge"),
            ("POST", "/api/challenge/verify"),
            ("GET", "/api/folders"),
            ("GET", "/api/messages"),
            ("GET", "/api/message/{messageId}"),
            ("GET", "/api/message/{messageId}/raw"),
            ("GET", "/api/message/{messageId}/attachment/{attachmentId}"),
            ("POST", "/api/send"),
        ];
        (string Method, string Path)[] expectedPages = [("GET", "/login"), ("GET", "/app")];
        bool apiOk = expectedApi.All(endpoint => HasEndpoint(inventory, endpoint.Method, endpoint.Path));
        bool pagesOk = expectedPages.All(endpoint => HasEndpoint(inventory, endpoint.Method, endpoint.Path));
        check(
            "inventory.expected-api-endpoints",
            apiOk,
            apiOk
                ? "Inventory contains all " + expectedApi.Length.ToString(CultureInfo.InvariantCulture) + " expected API endpoints across " + inventory.Entries.Count.ToString(CultureInfo.InvariantCulture) + " entries."
                : "Missing API endpoints: " + string.Join(", ", expectedApi.Where(endpoint => !HasEndpoint(inventory, endpoint.Method, endpoint.Path)).Select(static endpoint => endpoint.Method + " " + endpoint.Path)));
        check(
            "inventory.expected-pages",
            pagesOk,
            pagesOk
                ? "Inventory contains the /login and /app document requests."
                : "Missing page endpoints: " + string.Join(", ", expectedPages.Where(endpoint => !HasEndpoint(inventory, endpoint.Method, endpoint.Path)).Select(static endpoint => endpoint.Method + " " + endpoint.Path)));

        EndpointInventoryEntry? messagesEntry = inventory.Entries.FirstOrDefault(static entry => entry.Method == "GET" && entry.Path == "/api/messages");
        bool messagesNotesOk = messagesEntry is not null
            && messagesEntry.Notes.Contains("query:", StringComparison.Ordinal)
            && messagesEntry.Notes.Contains("folder", StringComparison.Ordinal)
            && messagesEntry.Notes.Contains("since", StringComparison.Ordinal);
        check(
            "inventory.messages-query-params",
            messagesNotesOk,
            "GET /api/messages notes list the folder and since query parameter names: " + (messagesEntry?.Notes ?? "(entry missing)"));

        EndpointInventoryEntry? rawEntry = inventory.Entries.FirstOrDefault(static entry => entry.Method == "GET" && entry.Path == "/api/message/{messageId}/raw");
        EndpointInventoryEntry? attachmentEntry = inventory.Entries.FirstOrDefault(static entry => entry.Method == "GET" && entry.Path == "/api/message/{messageId}/attachment/{attachmentId}");
        bool detailEntriesOk = rawEntry is not null
            && attachmentEntry is not null
            && rawEntry.Auth == "bearer"
            && rawEntry.ResponseContentType.Contains("message/rfc822", StringComparison.Ordinal)
            && rawEntry.SamplePathParams.Contains("messageId=1001")
            && attachmentEntry.ResponseContentType.Contains("application/octet-stream", StringComparison.Ordinal)
            && attachmentEntry.SamplePathParams.Contains("messageId=1001")
            && attachmentEntry.SamplePathParams.Contains("attachmentId=0");
        check(
            "inventory.endpoint-details",
            detailEntriesOk,
            "Raw and attachment entries show bearer auth, MIME/octet-stream response types and concrete messageId/attachmentId samples.");

        // HAR checks.
        string harPath = Path.Combine(outDir, "network.har");
        string harText = await File.ReadAllTextAsync(harPath, CancellationToken.None).ConfigureAwait(false);
        using JsonDocument harDocument = JsonDocument.Parse(harText);
        JsonElement logElement = harDocument.RootElement.GetProperty("log");
        JsonElement entriesElement = logElement.GetProperty("entries");
        int harEntryCount = entriesElement.GetArrayLength();
        bool harStructureOk = logElement.GetProperty("version").GetString() == "1.2"
            && logElement.TryGetProperty("creator", out _)
            && harEntryCount == drive.Exchanges.Count
            && harEntryCount >= 12
            && entriesElement.EnumerateArray().All(static entry =>
                entry.TryGetProperty("request", out JsonElement request)
                && request.TryGetProperty("method", out _)
                && request.TryGetProperty("url", out _)
                && entry.TryGetProperty("response", out JsonElement response)
                && response.TryGetProperty("status", out _));
        check(
            "har.valid",
            harStructureOk,
            "network.har is HAR 1.2 with " + harEntryCount.ToString(CultureInfo.InvariantCulture) + " entries matching the " + drive.Exchanges.Count.ToString(CultureInfo.InvariantCulture) + " recorded exchanges.");

        int authorizationHeaderCount = 0;
        bool authorizationHeadersRedacted = true;
        bool cookieHeadersRedacted = true;
        bool loginPostRedacted = false;
        bool loginResponseTokenRedacted = false;
        bool rawArtifactInHar = false;
        bool attachmentArtifactInHar = false;

        foreach (JsonElement entry in entriesElement.EnumerateArray())
        {
            JsonElement request = entry.GetProperty("request");
            string requestUrl = request.GetProperty("url").GetString() ?? string.Empty;
            foreach (JsonElement header in request.GetProperty("headers").EnumerateArray())
            {
                string name = header.GetProperty("name").GetString() ?? string.Empty;
                string value = header.GetProperty("value").GetString() ?? string.Empty;
                if (string.Equals(name, "authorization", StringComparison.OrdinalIgnoreCase))
                {
                    authorizationHeaderCount++;
                    if (!value.EndsWith("[REDACTED:authorization]", StringComparison.Ordinal) || value.Contains(FakeMail.TokenJwt, StringComparison.Ordinal))
                    {
                        authorizationHeadersRedacted = false;
                    }
                }
                else if (string.Equals(name, "cookie", StringComparison.OrdinalIgnoreCase))
                {
                    if (!value.Contains("[REDACTED:cookie]", StringComparison.Ordinal) || value.Contains(FakeMail.SessionCookieValue, StringComparison.Ordinal))
                    {
                        cookieHeadersRedacted = false;
                    }
                }
            }

            if (requestUrl.EndsWith("/api/login", StringComparison.Ordinal) && request.TryGetProperty("postData", out JsonElement postData))
            {
                string text = postData.GetProperty("text").GetString() ?? string.Empty;
                if (text.Contains("\"password\": \"[REDACTED:password]\"", StringComparison.Ordinal)
                    && !text.Contains(FakeMail.TestPassword, StringComparison.Ordinal))
                {
                    loginPostRedacted = true;
                }
            }

            JsonElement response = entry.GetProperty("response");
            foreach (JsonElement header in response.GetProperty("headers").EnumerateArray())
            {
                string name = header.GetProperty("name").GetString() ?? string.Empty;
                string value = header.GetProperty("value").GetString() ?? string.Empty;
                if (string.Equals(name, "set-cookie", StringComparison.OrdinalIgnoreCase))
                {
                    if (!value.Contains("[REDACTED:cookie]", StringComparison.Ordinal) || value.Contains(FakeMail.SessionCookieValue, StringComparison.Ordinal))
                    {
                        cookieHeadersRedacted = false;
                    }
                }
            }

            JsonElement content = response.GetProperty("content");
            if (content.TryGetProperty("text", out JsonElement contentText))
            {
                string text = contentText.GetString() ?? string.Empty;
                if (text.Contains("[REDACTED:token]", StringComparison.Ordinal) && !text.Contains(FakeMail.TokenJwt, StringComparison.Ordinal))
                {
                    loginResponseTokenRedacted = true;
                }
            }

            if (content.TryGetProperty("_artifact", out JsonElement artifactElement))
            {
                string artifactPath = artifactElement.GetString() ?? string.Empty;
                if (requestUrl.EndsWith("/raw", StringComparison.Ordinal) && artifactPath.EndsWith(".eml", StringComparison.Ordinal))
                {
                    rawArtifactInHar = true;
                }

                if (requestUrl.EndsWith("/api/message/1001/attachment/0", StringComparison.Ordinal) && artifactPath.EndsWith(".bin", StringComparison.Ordinal))
                {
                    attachmentArtifactInHar = true;
                }
            }
        }

        check(
            "har.redacted.authorization",
            authorizationHeaderCount >= 3 && authorizationHeadersRedacted,
            "All " + authorizationHeaderCount.ToString(CultureInfo.InvariantCulture) + " Authorization headers in the HAR keep only the scheme and end with [REDACTED:authorization]; the token is absent.");
        check(
            "har.redacted.password-and-token",
            loginPostRedacted && loginResponseTokenRedacted,
            "Login request postData has password=[REDACTED:password] and a login JSON response has token=[REDACTED:token].");
        check(
            "har.redacted.cookies",
            cookieHeadersRedacted && !harText.Contains(FakeMail.SessionCookieValue, StringComparison.Ordinal),
            "Cookie and Set-Cookie header values are [REDACTED:cookie] and the fake session cookie value never appears in network.har.");

        // Raw MIME artifact checks.
        CapturedExchange? rawExchange = drive.Exchanges.FirstOrDefault(static exchange =>
            exchange.Response is not null
            && (exchange.Response.ContentType ?? string.Empty).StartsWith("message/rfc822", StringComparison.OrdinalIgnoreCase)
            && exchange.Request.Url.EndsWith("/raw", StringComparison.Ordinal));
        EmittedExchange? rawEmitted = rawExchange is null
            ? null
            : artifacts.Exchanges.FirstOrDefault(emitted => emitted.Source.Sequence == rawExchange.Sequence);
        StoredBody? rawStored = rawEmitted?.StoredBody;
        string? rawMessageText = rawStored is null ? null : await TryReadArtifactTextAsync(outDir, rawStored.RelativePath).ConfigureAwait(false);
        bool rawOk = rawExchange is not null
            && rawStored is not null
            && rawStored.Category == BodyCategory.Mime
            && rawStored.Extension == "eml"
            && rawMessageText is not null
            && rawMessageText.StartsWith("From: Ada Lovelace <ada@example.test>\r\n", StringComparison.Ordinal)
            && rawMessageText.Contains("\r\nSubject: Probe harness self test message\r\n", StringComparison.Ordinal)
            && rawMessageText.Contains("\r\nMIME-Version: 1.0\r\n", StringComparison.Ordinal)
            && rawMessageText.Contains("\r\nMessage-ID: <selftest-1001@example.test>\r\n", StringComparison.Ordinal)
            && rawMessageText.Contains("\r\n\r\nHello from the fake webmail server.", StringComparison.Ordinal);
        check(
            "capture.raw-mime",
            rawOk,
            "Raw message captured as message/rfc822, stored at " + (rawStored?.RelativePath ?? "(missing)") + ", and begins with a valid RFC 822 header block.");
        check(
            "har.artifact-reference.mime",
            rawArtifactInHar,
            "HAR content._artifact points to the stored .eml body for the raw message request.");

        // Attachment checksum checks.
        CapturedExchange? attachmentExchange = drive.Exchanges.FirstOrDefault(static exchange =>
            exchange.Request.Method == "GET"
            && exchange.Request.Url.EndsWith("/api/message/1001/attachment/0", StringComparison.Ordinal)
            && exchange.Response is not null);
        EmittedExchange? attachmentEmitted = attachmentExchange is null
            ? null
            : artifacts.Exchanges.FirstOrDefault(emitted => emitted.Source.Sequence == attachmentExchange.Sequence);
        StoredBody? attachmentStored = attachmentEmitted?.StoredBody;
        byte[] expectedAttachment = FakeMail.GetAttachment(1001, 0) ?? [];
        string expectedAttachmentHash = Convert.ToHexString(SHA256.HashData(expectedAttachment)).ToLowerInvariant();
        byte[]? storedAttachmentBytes = attachmentStored is null
            ? null
            : await TryReadArtifactBytesAsync(outDir, attachmentStored.RelativePath).ConfigureAwait(false);
        bool attachmentOk = attachmentExchange is not null
            && attachmentStored is not null
            && attachmentExchange.Response?.Status == 200
            && attachmentExchange.Response?.ContentType is not null
            && attachmentExchange.Response.ContentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            && attachmentStored.Category == BodyCategory.BinaryAttachment
            && attachmentStored.Verbatim
            && attachmentStored.Sha256 == expectedAttachmentHash
            && storedAttachmentBytes is not null
            && storedAttachmentBytes.AsSpan().SequenceEqual(expectedAttachment);
        check(
            "capture.attachment-bytes",
            attachmentOk,
            "Attachment 1001/0 stored verbatim at " + (attachmentStored?.RelativePath ?? "(missing)") + ", "
            + expectedAttachment.Length.ToString(CultureInfo.InvariantCulture) + " bytes, sha256 " + expectedAttachmentHash[..16] + "... matches the expected checksum.");
        check(
            "har.artifact-reference.attachment",
            attachmentArtifactInHar,
            "HAR content._artifact points to the stored .bin body for attachment 1001/0.");

        // Incremental listing and fake send checks.
        bool sinceCaptured = drive.Exchanges.Any(static exchange =>
            exchange.Request.Method == "GET"
            && exchange.Request.Url.Contains("/api/messages?", StringComparison.Ordinal)
            && exchange.Request.Url.Contains("since=", StringComparison.Ordinal));
        check("capture.incremental-since", sinceCaptured, "GET /api/messages with a since query parameter was captured from the Refresh action.");

        CapturedExchange? sendExchange = drive.Exchanges.FirstOrDefault(static exchange =>
            exchange.Request.Method == "POST" && exchange.Request.Url.EndsWith("/api/send", StringComparison.Ordinal));
        bool sendCaptured = sendExchange is not null
            && sendExchange.Response?.Status == 200
            && (sendExchange.Request.PostData ?? string.Empty).Contains("\"to\":\"ada@example.test\"", StringComparison.Ordinal)
            && (sendExchange.Request.PostData ?? string.Empty).Contains("\"subject\":\"Probe harness selftest\"", StringComparison.Ordinal);
        check(
            "capture.fake-send",
            sendCaptured,
            "POST /api/send captured from the fake compose form with the expected recipient and subject; traffic went only to the local fake server.");

        // Stored login response body is redacted.
        EmittedExchange? loginEmitted = artifacts.Exchanges.FirstOrDefault(static emitted =>
            emitted.Source.Request.Method == "POST" && emitted.Source.Request.Url.EndsWith("/api/login", StringComparison.Ordinal));
        string? loginBodyText = loginEmitted?.StoredBody is null
            ? null
            : await TryReadArtifactTextAsync(outDir, loginEmitted.StoredBody.RelativePath).ConfigureAwait(false);
        bool loginBodyOk = loginEmitted?.StoredBody is not null
            && loginEmitted.StoredBody.Extension == "json"
            && loginBodyText is not null
            && loginBodyText.Contains("[REDACTED:token]", StringComparison.Ordinal)
            && !loginBodyText.Contains(FakeMail.TokenJwt, StringComparison.Ordinal);
        check(
            "capture.login-body-redacted",
            loginBodyOk,
            "Stored login JSON response body at " + (loginEmitted?.StoredBody?.RelativePath ?? "(missing)") + " contains [REDACTED:token] instead of the token.");

        // Redaction report checks.
        string redactionText = await File.ReadAllTextAsync(Path.Combine(outDir, "redaction-report.json"), CancellationToken.None).ConfigureAwait(false);
        IReadOnlyList<RedactionEvent> redactionEvents = artifacts.RedactionReport.Events;
        bool redactionOk = artifacts.RedactionReport.TotalRedactions >= 10
            && redactionEvents.Any(static item => item.Target == "Authorization" && item.Kind == "authorization")
            && redactionEvents.Any(static item => item.Kind == "password")
            && redactionEvents.Any(static item => item.Kind == "token")
            && redactionEvents.Any(static item => item.Kind == "cookie")
            && !redactionText.Contains(FakeMail.TestPassword, StringComparison.Ordinal)
            && !redactionText.Contains(FakeMail.TokenJwt, StringComparison.Ordinal)
            && !redactionText.Contains(FakeMail.SessionCookieValue, StringComparison.Ordinal);
        check(
            "report.redaction-report",
            redactionOk,
            "redaction-report.json lists " + artifacts.RedactionReport.TotalRedactions.ToString(CultureInfo.InvariantCulture)
            + " redaction events including Authorization headers, password field, token field and cookies, with no original values.");

        // Probe report checks.
        string probeReportText = await File.ReadAllTextAsync(reportPath, CancellationToken.None).ConfigureAwait(false);
        ProbeReportDocument writtenReport = ProbeJson.Deserialize<ProbeReportDocument>(probeReportText) ?? new ProbeReportDocument();
        bool probeReportOk = writtenReport.Mode == "selftest"
            && writtenReport.Authenticated
            && writtenReport.AuthChallengeDetected
            && writtenReport.AuthChallengeDetails.Count > 0
            && writtenReport.SessionExpired
            && writtenReport.SessionExpiryIndicators.Any(static indicator =>
                indicator.Kind == "http-status"
                && indicator.Status == 401
                && indicator.Method == "GET"
                && indicator.Url is not null
                && indicator.Url.Contains("/api/folders?simulate=401", StringComparison.Ordinal))
            && writtenReport.Cookies.Any(static cookie => cookie.Name == FakeMail.SessionCookieName && cookie.ExpiresUtc is not null)
            && writtenReport.ProfileDirectory is null
            && writtenReport.SensitiveArtifacts.Any(static artifact => artifact.Kind == "cookie-values")
            && writtenReport.SensitiveArtifacts.Any(static artifact => artifact.Kind == "message-content")
            && !probeReportText.Contains(FakeMail.SessionCookieValue, StringComparison.Ordinal)
            && !probeReportText.Contains(FakeMail.TestPassword, StringComparison.Ordinal)
            && !probeReportText.Contains(FakeMail.TokenJwt, StringComparison.Ordinal);
        check(
            "report.probe-report",
            probeReportOk,
            "probe-report.json records authenticated=true, challenge detection, sessionExpired=true with the simulated 401 indicator, cookie name and expiry only, and no cookie, password or token values.");

        // Cookie secrets file checks.
        string cookiesText = await File.ReadAllTextAsync(cookiesPath, CancellationToken.None).ConfigureAwait(false);
        using JsonDocument cookiesDocument = JsonDocument.Parse(cookiesText);
        bool cookiesFileOk = cookiesDocument.RootElement.GetProperty("sensitive").GetBoolean()
            && cookiesDocument.RootElement.GetProperty("cookies").EnumerateArray().Any(static cookie =>
                cookie.TryGetProperty("name", out JsonElement nameElement)
                && nameElement.GetString() == FakeMail.SessionCookieName
                && cookie.TryGetProperty("value", out JsonElement valueElement)
                && valueElement.GetString() == FakeMail.SessionCookieValue);
        check(
            "secrets.cookies-file",
            cookiesFileOk,
            "secrets/cookies.json exists, is marked sensitive=true and is the only artifact holding the fake_session cookie value.");

        // Global leak scan across every emitted artifact.
        List<string> leakFiles = await FindSecretLeaksAsync(outDir, cookiesPath).ConfigureAwait(false);
        check(
            "artifacts.no-secret-leak",
            leakFiles.Count == 0,
            leakFiles.Count == 0
                ? "Scanned every emitted artifact: the fake password, JWT and session cookie value are absent (cookie value exists only in secrets/cookies.json)."
                : "Forbidden secret values found in: " + string.Join(", ", leakFiles));

        // Inventory markdown and json files.
        string inventoryMd = await File.ReadAllTextAsync(Path.Combine(outDir, "endpoint-inventory.md"), CancellationToken.None).ConfigureAwait(false);
        bool markdownOk = inventoryMd.Contains("| Method | Path | Host | Purpose | Auth |", StringComparison.Ordinal)
            && inventoryMd.Contains("| --- | --- | --- | --- | --- |", StringComparison.Ordinal)
            && inventoryMd.Contains("| GET | /api/message/{messageId}/raw |", StringComparison.Ordinal);
        check("inventory.markdown-table", markdownOk, "endpoint-inventory.md contains the GitHub flavoured table header and separator rows and templated endpoints.");

        string inventoryJsonText = await File.ReadAllTextAsync(Path.Combine(outDir, "endpoint-inventory.json"), CancellationToken.None).ConfigureAwait(false);
        bool inventoryJsonOk = inventoryJsonText.Contains("\"entries\"", StringComparison.Ordinal)
            && inventoryJsonText.Contains("\"path\": \"/api/message/{messageId}/raw\"", StringComparison.Ordinal)
            && inventoryJsonText.Contains("\"confidence\": \"observed\"", StringComparison.Ordinal);
        check("inventory.json-file", inventoryJsonOk, "endpoint-inventory.json is valid JSON containing the expected templated entries.");

        // Inspect mode round trip on the generated HAR.
        string inspectDir = Path.Combine(outDir, "inspect-out");
        int inspectExitCode = await InspectCommand.RunAsync(new InspectOptions(harPath, inspectDir), CancellationToken.None, TextWriter.Null).ConfigureAwait(false);
        string? inspectJson = await TryReadArtifactTextAsync(outDir, "inspect-out/endpoint-inventory.json").ConfigureAwait(false);
        EndpointInventoryDocument? inspectedInventory = inspectJson is null ? null : ProbeJson.Deserialize<EndpointInventoryDocument>(inspectJson);
        bool inspectOk = inspectExitCode == 0
            && inspectedInventory is not null
            && inspectedInventory.Entries
                .Select(static entry => entry.Method + " " + entry.Path)
                .OrderBy(static key => key, StringComparer.Ordinal)
                .SequenceEqual(inventory.Entries
                    .Select(static entry => entry.Method + " " + entry.Path)
                    .OrderBy(static key => key, StringComparer.Ordinal));
        check(
            "inspect.mode",
            inspectOk,
            "probe inspect rebuilt the same " + inventory.Entries.Count.ToString(CultureInfo.InvariantCulture) + " method/path endpoints from network.har without launching a browser.");
    }

    private static bool HasEndpoint(EndpointInventoryDocument inventory, string method, string path)
    {
        return inventory.Entries.Any(entry => entry.Method == method && entry.Path == path);
    }

    private static string GetOriginFromExchanges(IReadOnlyList<CapturedExchange> exchanges)
    {
        foreach (CapturedExchange exchange in exchanges)
        {
            if (Uri.TryCreate(exchange.Request.Url, UriKind.Absolute, out Uri? uri))
            {
                return uri.GetLeftPart(UriPartial.Authority);
            }
        }

        return "http://127.0.0.1";
    }

    private static async Task<string?> TryReadArtifactTextAsync(string outDir, string relativePath)
    {
        string path = Path.Combine(outDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllTextAsync(path, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<byte[]?> TryReadArtifactBytesAsync(string outDir, string relativePath)
    {
        string path = Path.Combine(outDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllBytesAsync(path, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<List<string>> FindSecretLeaksAsync(string outDir, string cookiesPath)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(FakeMail.TestPassword);
        byte[] tokenBytes = Encoding.UTF8.GetBytes(FakeMail.TokenJwt);
        byte[] cookieBytes = Encoding.UTF8.GetBytes(FakeMail.SessionCookieValue);
        List<string> leaks = [];

        foreach (string file in Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(outDir, file).Replace('\\', '/');
            bool isSecretsFile = string.Equals(file, cookiesPath, StringComparison.OrdinalIgnoreCase);
            byte[] data = await File.ReadAllBytesAsync(file, CancellationToken.None).ConfigureAwait(false);
            if (data.AsSpan().IndexOf(passwordBytes) >= 0)
            {
                leaks.Add(relative + " (password)");
            }

            if (data.AsSpan().IndexOf(tokenBytes) >= 0)
            {
                leaks.Add(relative + " (token)");
            }

            if (!isSecretsFile && data.AsSpan().IndexOf(cookieBytes) >= 0)
            {
                leaks.Add(relative + " (cookie)");
            }
        }

        return leaks;
    }

    private sealed class SelftestState
    {
        public List<string> ObservedEndpoints { get; } = [];

        public int InventoryEntryCount { get; set; }
    }

    private sealed class BrowserDriveResult
    {
        public List<CapturedExchange> Exchanges { get; init; } = [];

        public List<CapturedCookie> Cookies { get; init; } = [];

        public bool Authenticated { get; init; }

        public bool ChallengeDetected { get; init; }

        public List<string> ChallengeReasons { get; init; } = [];

        public ExplorationSummary Exploration { get; init; } = new(0, false, 0, []);

        public string BrowserVersion { get; init; } = "unknown";

        public bool DriveCompleted { get; init; }

        public string? DriveFailure { get; init; }

        public IReadOnlyList<SessionExpiryIndicator> ExpiryIndicators { get; init; } = [];

        public bool SessionExpired { get; init; }

        public int ResponseCount { get; init; }
    }
}
