using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using Microsoft.Playwright;

namespace MailBridge.Browser;

/// <summary>
/// One Chromium instance for one account, launched with a persistent profile directory. The session opens
/// the provider's login page, fills the address, fills the password from the account's
/// <c>MAILBRIDGE_PROBE_PASSWORD</c> environment variable when one is stored (falling back to the process
/// environment variable) and otherwise leaves it to the operator, submits the login form, waits for the
/// mailbox, and then stays open until it is closed.
/// <para>
/// The application obtains its own bearer tokens; <see cref="Tokens"/> reads them out of the network
/// traffic and never requests a token itself. <see cref="CurrentUrl"/> exposes the URL so the caller can
/// read the <c>sid</c> query parameter.
/// </para>
/// </summary>
public sealed class BrowserSession : IAsyncDisposable
{
    /// <summary>The provider's public landing page, which is the only reachable page that renders the login form.</summary>
    public const string DefaultLoginUrl = "https://www.mail.com/";

    /// <summary>The environment variable that supplies the password to an unattended login attempt.</summary>
    public const string PasswordEnvironmentVariable = "MAILBRIDGE_PROBE_PASSWORD";

    private const int MaxObservedRequests = 2000;
    private const int MaximumCodeAttempts = 3;
    private const int MaximumReloginAttempts = 3;
    private const string NavigationUserAgentLogCategory = "Browser";

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _observedGate = new();
    private readonly List<BrowserObservedRequest> _observed = [];
    private readonly List<RequestWaiter> _waiters = [];
    private readonly Guid _accountId;
    private readonly string _emailAddress;
    private readonly BrowserOptions _options;
    private readonly LoginStateMachine _stateMachine;
    private readonly string _loginUrl;
    private readonly string _accountDirectory;
    private readonly string _profileDirectory;
    private readonly string _downloadDirectory;
    private readonly TokenWatcher _tokens;
    private readonly Func<Guid, CancellationToken, Task<string?>>? _codeProvider;
    private readonly Func<Guid, string, CancellationToken, Task<string?>>? _environmentProvider;

    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private IPage? _page;
    private long _nextRequestSequence;
    private int _started;
    private int _closeStarted;
    private int _closedCallbackInvoked;
    private volatile bool _isClosed;
    private volatile bool _loginSubmitted;
    private string? _userAgent;

    /// <summary>Initializes a new browser session for an account.</summary>
    /// <param name="accountId">The account identifier, which names the profile directory.</param>
    /// <param name="emailAddress">The account address used to fill the login form.</param>
    /// <param name="options">The browser options.</param>
    /// <param name="stateMachine">The account's shared authentication state machine, or a new one when omitted.</param>
    /// <param name="loginUrl">The login page, defaulting to <see cref="DefaultLoginUrl"/>.</param>
    /// <param name="codeProvider">
    /// Asks the operator for a second factor code when a headless session reaches a challenge page. It
    /// returns the code to fill in, or null when no code will be supplied. It is never called for a headed
    /// session, where the operator completes the challenge in the window.
    /// </param>
    /// <param name="environmentProvider">
    /// Resolves a per-account environment variable by account identifier and name, or null when none is
    /// stored. The password lookup checks it before the process environment variable.
    /// </param>
    public BrowserSession(
        Guid accountId,
        string emailAddress,
        BrowserOptions options,
        LoginStateMachine? stateMachine = null,
        string? loginUrl = null,
        Func<Guid, CancellationToken, Task<string?>>? codeProvider = null,
        Func<Guid, string, CancellationToken, Task<string?>>? environmentProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(emailAddress))
        {
            throw new ArgumentException("An email address is required to fill the provider's login form.", nameof(emailAddress));
        }

        _accountId = accountId;
        _emailAddress = emailAddress.Trim();
        _options = options;
        _stateMachine = stateMachine ?? new LoginStateMachine();
        _loginUrl = string.IsNullOrWhiteSpace(loginUrl) ? DefaultLoginUrl : loginUrl.Trim();
        _codeProvider = codeProvider;
        _environmentProvider = environmentProvider;

        string profileRoot = ResolveProfileRoot(options.ProfileRoot);
        _accountDirectory = Path.Combine(profileRoot, accountId.ToString("N", CultureInfo.InvariantCulture));
        _profileDirectory = Path.Combine(_accountDirectory, "chromium");
        _downloadDirectory = Path.Combine(_accountDirectory, "downloads");
        _tokens = new TokenWatcher();
    }

    /// <summary>Gets the browser context close callback used by the session factory to release its slot.</summary>
    internal Action<BrowserSession>? ClosedCallback { get; set; }

    /// <summary>Gets the account identifier.</summary>
    public Guid AccountId => _accountId;

    /// <summary>Gets the user agent the browser reported once the session started, when known.</summary>
    public string? UserAgent => _userAgent;

    /// <summary>Gets the top level page of the open browser session, or null before it has started. Intended for diagnostics and tests.</summary>
    public IPage? Page => _page;

    /// <summary>Gets the login page the session opens.</summary>
    public string LoginUrl => _loginUrl;

    /// <summary>Gets the per-account persistent profile directory. It is a credential and must not be logged.</summary>
    public string ProfileDirectory => _profileDirectory;

    /// <summary>Gets the account's authentication state.</summary>
    public LoginState LoginState => _stateMachine.State;

    /// <summary>Gets the account's authentication state machine.</summary>
    public LoginStateMachine StateMachine => _stateMachine;

    /// <summary>Gets the watcher that holds the tokens the application obtained from the provider.</summary>
    public TokenWatcher Tokens => _tokens;

    /// <summary>Gets whether the browser session has been closed.</summary>
    public bool IsClosed => _isClosed;

    /// <summary>Gets whether the session is open and authenticated.</summary>
    public bool IsAuthenticated => !_isClosed && _stateMachine.State == LoginState.Authenticated;

    /// <summary>Gets the current URL of the top level page, including any query string. Do not log it.</summary>
    public string CurrentUrl => _page is null ? string.Empty : SafeUrl(_page);

    /// <summary>Gets the <c>sid</c> query parameter of the current URL, when one is present.</summary>
    public string? SessionId => ReadQueryValue(CurrentUrl, "sid");

    /// <summary>Gets whether the session has a token watcher with at least one observed token.</summary>
    public bool HasObservedTokens => _tokens.HasAnyToken;

    /// <summary>Gets a snapshot of the application requests observed so far, ordered by sequence.</summary>
    public IReadOnlyList<BrowserObservedRequest> ObservedRequests
    {
        get
        {
            lock (_observedGate)
            {
                return _observed.OrderBy(static item => item.Sequence).ToList();
            }
        }
    }

    /// <summary>
    /// Launches Chromium over the account's persistent profile, drives the login form as far as it can,
    /// and waits for the mailbox. The session stays open once the mailbox is reached. A failed login is
    /// never retried automatically.
    /// </summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes when the mailbox is available.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("The browser session has already been started.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Directory.CreateDirectory(_profileDirectory);
            Directory.CreateDirectory(_downloadDirectory);
            RestrictDirectoryPermissions(_profileDirectory);
            RestrictDirectoryPermissions(_downloadDirectory);

            _playwright = await Playwright.CreateAsync().WaitAsync(cancellationToken).ConfigureAwait(false);

            BrowserTypeLaunchPersistentContextOptions launchOptions = new()
            {
                // The full Chromium build in the new headless mode, not the headless shell, is the single
                // highest value change available in stock Playwright. See ADR-0010.
                Channel = "chromium",
                Headless = !_options.Headed,
                ChromiumSandbox = true,
                ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
                AcceptDownloads = true,
                DownloadsPath = _downloadDirectory,
                Args = Array.Empty<string>(),
            };

            Task<IBrowserContext> launchTask = _playwright.Chromium.LaunchPersistentContextAsync(_profileDirectory, launchOptions);
            try
            {
                _context = await launchTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _ = CloseLateContextAsync(launchTask);
                throw;
            }

            _tokens.Attach(_context);
            _context.Request += OnRequest;
            _context.Close += OnContextClosed;

            // A clean cookie jar for the sign-in: stale landing-page cookies from an earlier attempt make
            // login.mail.com reject a fresh form about half the time.
            try
            {
                await _context.ClearCookiesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }

            IPage page = _context.Pages.Count > 0
                ? _context.Pages[0]
                : await _context.NewPageAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            _page = page;
            try
            {
                _userAgent = await page.EvaluateAsync<string>("() => navigator.userAgent").ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }
            catch (TimeoutException)
            {
            }

            MailBridgeLog.Info(
                NavigationUserAgentLogCategory,
                "Persistent Chromium context launched for the account.",
                new Dictionary<string, object?>
                {
                    ["accountId"] = _accountId.ToString("N", CultureInfo.InvariantCulture),
                    ["headed"] = _options.Headed,
                });

            IResponse? navigationResponse = await page.GotoAsync(
                _loginUrl,
                new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60000 }).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (navigationResponse is not null && navigationResponse.Status >= 400)
            {
                throw new BrowserUnavailableException("The mail.com login page returned HTTP " + navigationResponse.Status.ToString(CultureInfo.InvariantCulture) + ".");
            }

            await WaitForStablePageAsync(page, cancellationToken).ConfigureAwait(false);
            string initialUrl = SafeUrl(page);
            IReadOnlySet<string> baselineCookieKeys = await ReadCookieKeysAsync(_context).ConfigureAwait(false);

            bool fieldsFound = false;
            for (int attempt = 0; attempt < 3 && !fieldsFound; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fieldsFound = await FillLoginFormAsync(page, cancellationToken).ConfigureAwait(false);
                if (!fieldsFound)
                {
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!fieldsFound)
            {
                if (!_options.Headed)
                {
                    const string Reason = "The provider login form could not be located in the headless browser, so the login cannot proceed unattended.";
                    _stateMachine.MarkNeedsOperator(Reason);
                    throw new BrowserAuthenticationRequiredException(LoginState.NeedsOperator, Reason);
                }

                MailBridgeLog.Warn(NavigationUserAgentLogCategory, "The provider login form was not located automatically. Complete the login in the browser window.");
            }

            await WaitForMailboxAsync(page, initialUrl, baselineCookieKeys, cancellationToken).ConfigureAwait(false);
            _stateMachine.MarkAuthenticated("The mail.com mailbox is available in the browser session.");
            MailBridgeLog.Info(NavigationUserAgentLogCategory, "The mail.com mailbox is authenticated. The browser session stays open until the caller closes it.");
        }
        catch (OperationCanceledException)
        {
            _stateMachine.MarkFailed("The login did not complete before the operation was cancelled.");
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (BrowserAuthenticationRequiredException)
        {
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (BrowserUnavailableException ex)
        {
            _stateMachine.MarkFailed(ex.Message);
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (PlaywrightException ex)
        {
            _stateMachine.MarkFailed("The browser failed during login: " + ex.Message);
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw new BrowserUnavailableException("The browser failed during the mail.com login: " + ex.Message, ex);
        }
        catch (TimeoutException ex)
        {
            _stateMachine.MarkFailed("The browser login timed out: " + ex.Message);
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw new BrowserUnavailableException("The mail.com login timed out: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Waits until a request matching the predicate is observed after this call. Only requests made by the
    /// application's scripts (fetch and XHR) are observed, and sensitive headers are omitted at capture.
    /// </summary>
    /// <param name="predicate">The condition the request must satisfy.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The observed request, or <see langword="null"/> on timeout or when the session closes.</returns>
    public async Task<BrowserObservedRequest?> WaitForRequestAsync(
        Func<BrowserObservedRequest, bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        cancellationToken.ThrowIfCancellationRequested();

        RequestWaiter? waiter = RegisterWaiter(predicate);
        if (waiter is null)
        {
            return null;
        }

        try
        {
            return await WaitForRegisteredWaiterAsync(waiter, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            UnregisterWaiter(waiter);
        }
    }

    /// <summary>
    /// Clicks a visible control whose text, aria-label or title matches the label, searching the page and
    /// each frame with Playwright locators, and waits for a request matching the predicate that the click
    /// triggered. The waiter is registered before the click so the request cannot be missed.
    /// </summary>
    /// <param name="label">The label to match, for example a folder name.</param>
    /// <param name="selectors">The control selectors to search.</param>
    /// <param name="predicate">The condition the triggered request must satisfy.</param>
    /// <param name="timeout">How long to wait after the click.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Whether the control was clicked, and the request that followed when one arrived.</returns>
    public async Task<BrowserClickResult> ClickAndObserveRequestAsync(
        string label,
        IReadOnlyList<string> selectors,
        Func<BrowserObservedRequest, bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(selectors);
        ArgumentNullException.ThrowIfNull(predicate);
        cancellationToken.ThrowIfCancellationRequested();

        RequestWaiter? waiter = RegisterWaiter(predicate);
        if (waiter is null)
        {
            return new BrowserClickResult(false, null);
        }

        try
        {
            bool clicked = await TryClickLabelAsync(label, selectors, cancellationToken).ConfigureAwait(false);
            if (!clicked)
            {
                return new BrowserClickResult(false, null);
            }

            BrowserObservedRequest? request = await WaitForRegisteredWaiterAsync(waiter, timeout, cancellationToken).ConfigureAwait(false);
            return new BrowserClickResult(true, request);
        }
        finally
        {
            UnregisterWaiter(waiter);
        }
    }

    /// <summary>
    /// Drives the provider's compose panel, fills the draft and clicks send. The caller confirms delivery
    /// against the provider's Sent folder; this method never reports success unless the send control was
    /// actually clicked after every field was filled.
    /// </summary>
    /// <param name="draft">The draft fields to enter.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome of the compose automation.</returns>
    public async Task<ComposeSendResult> SendViaComposeAsync(ComposeDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();

        IPage? page = _page;
        if (_isClosed || page is null)
        {
            return new ComposeSendResult(false, false, "The browser session is not open.");
        }

        if (_stateMachine.State != LoginState.Authenticated)
        {
            return new ComposeSendResult(false, false, "The browser session is not authenticated.");
        }

        ComposeSendResult result = await ComposeAutomation.SendAsync(page, draft, cancellationToken).ConfigureAwait(false);
        MailBridgeLog.Info(NavigationUserAgentLogCategory, "Compose automation finished.", new Dictionary<string, object?>
        {
            ["panelLocated"] = result.PanelLocated,
            ["sendClicked"] = result.SendClicked,
        });
        return result;
    }

    /// <summary>Closes the browser context and disposes Playwright so no browser process is left behind.</summary>
    /// <param name="cancellationToken">Cancellation. Closing is best effort and not abandoned part way.</param>
    /// <returns>A task that completes when the browser has been closed.</returns>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
        {
            return;
        }

        IBrowserContext? context = _context;
        _context = null;
        _page = null;

        IBrowser? browser = null;
        if (context is not null)
        {
            try
            {
                browser = context.Browser;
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
            if (context is not null)
            {
                try
                {
                    await context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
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
        finally
        {
            NotifyClosed();
            _playwright?.Dispose();
            _playwright = null;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await CloseAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static string ResolveProfileRoot(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured.Trim());
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
        {
            return Path.Combine(local, "MailBridge", "profiles");
        }

        return Path.Combine(Path.GetTempPath(), "MailBridge", "profiles");
    }

    private static void RestrictDirectoryPermissions(string directory)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task CloseLateContextAsync(Task<IBrowserContext> launchTask)
    {
        try
        {
            IBrowserContext lateContext = await launchTask.ConfigureAwait(false);
            try
            {
                await lateContext.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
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
        catch (PlaywrightException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnContextClosed(object? sender, IBrowserContext context)
    {
        NotifyClosed();
    }

    private void NotifyClosed()
    {
        bool alreadyClosed = _isClosed;
        _isClosed = true;
        if (!alreadyClosed)
        {
            FailPendingWaiters();
            _tokens.Dispose();
        }

        if (Interlocked.Exchange(ref _closedCallbackInvoked, 1) == 0)
        {
            ClosedCallback?.Invoke(this);
        }
    }

    private void FailPendingWaiters()
    {
        List<RequestWaiter> waiters;
        lock (_observedGate)
        {
            if (_waiters.Count == 0)
            {
                return;
            }

            waiters = [.. _waiters];
            _waiters.Clear();
        }

        foreach (RequestWaiter waiter in waiters)
        {
            waiter.Completion.TrySetResult(null);
        }
    }

    private RequestWaiter? RegisterWaiter(Func<BrowserObservedRequest, bool> predicate)
    {
        lock (_observedGate)
        {
            if (_isClosed)
            {
                return null;
            }

            RequestWaiter waiter = new(predicate);
            _waiters.Add(waiter);
            return waiter;
        }
    }

    private void UnregisterWaiter(RequestWaiter waiter)
    {
        lock (_observedGate)
        {
            _waiters.Remove(waiter);
        }
    }

    private static async Task<BrowserObservedRequest?> WaitForRegisteredWaiterAsync(
        RequestWaiter waiter,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutSource = new();
        timeoutSource.CancelAfter(timeout);
        using CancellationTokenRegistration cancelRegistration = cancellationToken.Register(
            () => waiter.Completion.TrySetCanceled(cancellationToken));
        using CancellationTokenRegistration timeoutRegistration = timeoutSource.Token.Register(
            () => waiter.Completion.TrySetResult(null));
        return await waiter.Completion.Task.ConfigureAwait(false);
    }

    private void OnRequest(object? sender, IRequest request)
    {
        try
        {
            string resourceType = request.ResourceType ?? string.Empty;
            if (!resourceType.Equals("xhr", StringComparison.OrdinalIgnoreCase)
                && !resourceType.Equals("fetch", StringComparison.OrdinalIgnoreCase)
                && !resourceType.Equals("eventsource", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string? postData = null;
            try
            {
                postData = request.PostData;
                if (postData is null && request.PostDataBuffer is { Length: > 0 } buffer)
                {
                    postData = Encoding.UTF8.GetString(buffer);
                }
            }
            catch (PlaywrightException)
            {
            }

            _ = CaptureRequestAsync(request, postData);
        }
        catch (PlaywrightException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task CaptureRequestAsync(IRequest request, string? postData)
    {
        try
        {
            IReadOnlyList<Header> headers = await request.HeadersArrayAsync().ConfigureAwait(false);
            List<KeyValuePair<string, string>> stored = new(headers.Count);
            string? contentType = null;
            foreach (Header header in headers)
            {
                string name = header.Name ?? string.Empty;
                if (name.StartsWith(':'))
                {
                    continue;
                }

                // Sensitive headers are never retained. The provider's own request shape only needs the
                // accept, content type, module identity, origin and referer headers; the transport adds
                // a fresh bearer token when it replays a template.
                if (name.Equals("authorization", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cookie", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("content-length", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("host", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("connection", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = header.Value;
                }

                stored.Add(new KeyValuePair<string, string>(name, header.Value ?? string.Empty));
            }

            long sequence;
            BrowserObservedRequest observed;
            lock (_observedGate)
            {
                if (_isClosed)
                {
                    return;
                }

                sequence = _nextRequestSequence++;
                observed = new BrowserObservedRequest(
                    sequence,
                    request.Method ?? string.Empty,
                    request.Url ?? string.Empty,
                    stored,
                    contentType,
                    postData,
                    DateTimeOffset.UtcNow);
                _observed.Add(observed);
                if (_observed.Count > MaxObservedRequests)
                {
                    _observed.RemoveRange(0, _observed.Count - MaxObservedRequests);
                }
            }

            List<RequestWaiter>? matched = null;
            lock (_observedGate)
            {
                for (int index = _waiters.Count - 1; index >= 0; index--)
                {
                    RequestWaiter waiter = _waiters[index];
                    if (waiter.Predicate(observed))
                    {
                        _waiters.RemoveAt(index);
                        (matched ??= []).Add(waiter);
                    }
                }
            }

            if (matched is not null)
            {
                foreach (RequestWaiter waiter in matched)
                {
                    waiter.Completion.TrySetResult(observed);
                }
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<bool> FillLoginFormAsync(IPage page, CancellationToken cancellationToken)
    {
        LoginFormInfo? interaction = await RunLoginInteractionAsync(page).ConfigureAwait(false);
        if (interaction is null)
        {
            return false;
        }

        if (interaction.Navigated)
        {
            MailBridgeLog.Warn(NavigationUserAgentLogCategory, "The login control navigated instead of opening a login form; trying to return to the previous page.");
            try
            {
                await page.GoBackAsync(new PageGoBackOptions { Timeout = 15000 }).WaitAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                await WaitForStablePageAsync(page, cancellationToken).ConfigureAwait(false);
                interaction = await RunLoginInteractionAsync(page).ConfigureAwait(false);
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

        if (interaction?.Email is null)
        {
            return false;
        }

        ILocator? emailField = BuildFieldLocator(page, interaction.Email);
        if (emailField is null)
        {
            return false;
        }

        await emailField.FillAsync(_emailAddress, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);
        MailBridgeLog.Info(NavigationUserAgentLogCategory, "Filled the account address into the provider login form.");

        if (interaction.Password is null)
        {
            MailBridgeLog.Warn(NavigationUserAgentLogCategory, "No visible password field was found; the rest of the login is left to the operator.");
            return true;
        }

        ILocator? passwordField = BuildFieldLocator(page, interaction.Password);
        if (passwordField is null)
        {
            return true;
        }

        string? password = null;
        string passwordSource = PasswordEnvironmentVariable;
        if (_environmentProvider is not null)
        {
            try
            {
                password = await _environmentProvider(_accountId, PasswordEnvironmentVariable, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(password))
                {
                    passwordSource = "the account environment variable " + PasswordEnvironmentVariable;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MailBridgeLog.Warn(
                    NavigationUserAgentLogCategory,
                    "The account environment variable " + PasswordEnvironmentVariable + " could not be read: " + ex.Message);
            }
        }

        if (string.IsNullOrEmpty(password))
        {
            password = Environment.GetEnvironmentVariable(PasswordEnvironmentVariable);
            passwordSource = PasswordEnvironmentVariable;
        }

        if (string.IsNullOrEmpty(password))
        {
            MailBridgeLog.Info(
                NavigationUserAgentLogCategory,
                PasswordEnvironmentVariable + " is not set for the account or the process. The password and the login submission are left to the operator.");
            return true;
        }

        await passwordField.FillAsync(password, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);
        MailBridgeLog.Info(NavigationUserAgentLogCategory, "Filled the password from " + passwordSource + " (value not logged).");
        try
        {
            string formInfo = await passwordField.EvaluateAsync<string>(
                "el => { const f = el.closest('form'); if (!f) { return 'no-form'; } const b = Array.from(f.querySelectorAll('button, input[type=submit]')).map(x => (((x.innerText || x.value || '') + '').replace(/\\s+/g, ' ').trim().slice(0, 30)) + '|' + (x.getAttribute('type') || '') + '|' + (x.id || '') + '|' + String(x.getAttribute('class') || '').slice(0, 40)); const i = Array.from(f.querySelectorAll('input')).map(x => (x.getAttribute('name') || '') + '|' + (x.getAttribute('type') || 'text') + '|' + String((x.value || '').length)); return 'action=' + (f.getAttribute('action') || '') + ' method=' + (f.getAttribute('method') || '') + ' inputs=' + i.join(',') + ' buttons=' + b.join(','); }").ConfigureAwait(false);
            MailBridgeLog.Info(NavigationUserAgentLogCategory, "Login form before submit.", new Dictionary<string, object?> { ["form"] = formInfo ?? string.Empty });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }

        bool submitted = await SubmitLoginFormAsync(page, passwordField).ConfigureAwait(false);
        if (submitted)
        {
            _loginSubmitted = true;
            MailBridgeLog.Info(
                NavigationUserAgentLogCategory,
                "Submitted the login form once. If a challenge or second factor appears it will be reported and left to the operator; it is never retried automatically.");
        }
        else
        {
            MailBridgeLog.Warn(NavigationUserAgentLogCategory, "The login form submit control was not found; the operator presses Log in.");
        }

        return true;
    }

    private static async Task<LoginFormInfo?> RunLoginInteractionAsync(IPage page)
    {
        try
        {
            string? json = await page.EvaluateAsync<string>(LoginInteractionScript).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<LoginFormInfo>(json, _jsonOptions);
        }
        catch (PlaywrightException ex)
        {
            MailBridgeLog.Info(NavigationUserAgentLogCategory, "The login interaction was interrupted: " + ex.Message);
            return null;
        }
        catch (TimeoutException)
        {
            MailBridgeLog.Info(NavigationUserAgentLogCategory, "The login interaction timed out.");
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ILocator? BuildFieldLocator(IPage page, LoginFieldInfo descriptor)
    {
        string id = descriptor.Id?.Trim() ?? string.Empty;
        if (id.Length > 0)
        {
            return page.Locator("[id=\"" + EscapeAttribute(id) + "\"]:visible").First;
        }

        string name = descriptor.Name?.Trim() ?? string.Empty;
        if (name.Length > 0)
        {
            return page.Locator("input[name=\"" + EscapeAttribute(name) + "\"]:visible").First;
        }

        string type = descriptor.Type?.Trim() ?? string.Empty;
        if (type.Length > 0)
        {
            return page.Locator("input[type=\"" + EscapeAttribute(type) + "\"]:visible").First;
        }

        return null;
    }

    private static string EscapeAttribute(string value)
    {
        return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private static async Task<bool> SubmitLoginFormAsync(IPage page, ILocator passwordField)
    {
        try
        {
            // Submitting with Enter in the password field uses the form's own submission and does not
            // depend on the submit button being the topmost element at its centre; on the mail.com landing
            // page the button is sometimes covered by an animating overlay for several seconds.
            string before = SafeUrl(page);
            await passwordField.PressAsync("Enter").ConfigureAwait(false);
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(4);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(250).ConfigureAwait(false);
                string now = SafeUrl(page);
                if (!string.Equals(now, before, StringComparison.Ordinal)
                    || !await IsPasswordVisibleAsync(page, CancellationToken.None).ConfigureAwait(false))
                {
                    return true;
                }
            }

            ILocator form = passwordField.Locator("xpath=ancestor::form");
            ILocator submit = form.Locator("button[type=\"submit\"], input[type=\"submit\"]").First;
            if (await submit.CountAsync().ConfigureAwait(false) == 0)
            {
                return false;
            }

            await submit.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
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

    private async Task WaitForMailboxAsync(
        IPage page,
        string initialUrl,
        IReadOnlySet<string> baselineCookieKeys,
        CancellationToken cancellationToken)
    {
        Uri? initialUri = Uri.TryCreate(initialUrl, UriKind.Absolute, out Uri? parsed) ? parsed : null;
        DateTimeOffset nextProgressLog = DateTimeOffset.UtcNow.AddSeconds(10);
        bool challengeLogged = false;
        int rejectionSightings = 0;
        int codeAttempts = 0;
        bool formStillVisibleLogged = false;
        bool rejectionLogged = false;
        DateTimeOffset? landingSince = null;
        int reloginAttempts = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isClosed)
            {
                throw new BrowserUnavailableException("The browser session was closed while waiting for the mailbox.");
            }

            string url = SafeUrl(page);
            bool passwordVisible = await IsPasswordVisibleAsync(page, cancellationToken).ConfigureAwait(false);
            bool challenge = await IsChallengeVisibleAsync(page, cancellationToken).ConfigureAwait(false);

            if (challenge)
            {
                if (!challengeLogged)
                {
                    challengeLogged = true;
                    MailBridgeLog.Warn(
                        NavigationUserAgentLogCategory,
                        "An authentication challenge or second factor is visible. It must be completed by the operator; the bridge never solves or bypasses a challenge.");
                }

                if (!_options.Headed)
                {
                    // A headless session cannot show the challenge to anyone, so the operator supplies the
                    // code through the code provider and the bridge types it into the page, exactly as the
                    // operator would in a headed window. The bridge never generates or guesses a code.
                    if (_codeProvider is null)
                    {
                        const string Reason = "An authentication challenge or second factor requires the operator; the headless browser cannot complete it and no code provider is configured.";
                        _stateMachine.MarkNeedsOperator(Reason);
                        throw new BrowserAuthenticationRequiredException(LoginState.NeedsOperator, Reason);
                    }

                    if (codeAttempts >= MaximumCodeAttempts)
                    {
                        string exhausted = "The second factor code was not accepted after " + MaximumCodeAttempts.ToString(CultureInfo.InvariantCulture) + " attempts; an operator must authenticate.";
                        _stateMachine.MarkNeedsOperator(exhausted);
                        throw new BrowserAuthenticationRequiredException(LoginState.NeedsOperator, exhausted);
                    }

                    if (codeAttempts > 0 && await IsChallengeCodeRejectedAsync(page, cancellationToken).ConfigureAwait(false))
                    {
                        MailBridgeLog.Warn(NavigationUserAgentLogCategory, "The provider did not accept the second factor code. Waiting for another code from the operator.");
                    }

                    MailBridgeLog.Info(
                        NavigationUserAgentLogCategory,
                        "Waiting for the operator to supply the second factor code for the headless browser session.",
                        new Dictionary<string, object?> { ["attempt"] = codeAttempts + 1 });
                    string? code = await _codeProvider(_accountId, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(code))
                    {
                        const string NoCodeReason = "No second factor code was supplied for the headless browser session; an operator must authenticate.";
                        _stateMachine.MarkNeedsOperator(NoCodeReason);
                        throw new BrowserAuthenticationRequiredException(LoginState.NeedsOperator, NoCodeReason);
                    }

                    codeAttempts++;
                    bool submitted = await SubmitChallengeCodeAsync(page, code.Trim(), cancellationToken).ConfigureAwait(false);
                    if (!submitted)
                    {
                        const string NoFieldReason = "The second factor code field could not be located on the challenge page.";
                        _stateMachine.MarkNeedsOperator(NoFieldReason);
                        throw new BrowserAuthenticationRequiredException(LoginState.NeedsOperator, NoFieldReason);
                    }

                    MailBridgeLog.Info(
                        NavigationUserAgentLogCategory,
                        "Submitted the operator supplied second factor code.",
                        new Dictionary<string, object?> { ["attempt"] = codeAttempts });
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            // A challenge page is never a completed login, even if the provider set a cookie on the way.
            if (!passwordVisible && !challenge)
            {
                (bool loggedIn, string reason) = await DetectLoggedInAsync(page, url, initialUri, baselineCookieKeys, cancellationToken).ConfigureAwait(false);
                if (loggedIn)
                {
                    MailBridgeLog.Info(
                        NavigationUserAgentLogCategory,
                        "Login completed: " + reason + ".",
                        new Dictionary<string, object?> { ["host"] = HostOf(url) });
                    return;
                }

                // The landing page shows a banner when the provider rejects the address and password
                // combination. Waiting on would just time out, so the attempt fails at once with a reason
                // the operator can act on. Two sightings are required so a transient re-render does not
                // count as a rejection.
                if (await IsLoginRejectedAsync(page, url, cancellationToken).ConfigureAwait(false))
                {
                    rejectionSightings++;
                    if (rejectionSightings >= 2)
                    {
                        rejectionSightings = 0;
                        if (reloginAttempts < MaximumReloginAttempts)
                        {
                            // The same credentials succeed on other attempts and the rejection banner appears
                            // intermittently on mail.com's side, so a fresh attempt is made before the
                            // rejection is treated as real. A genuinely wrong password is rejected again on
                            // the next attempt and the run stops after the attempt limit.
                            reloginAttempts++;
                            landingSince = null;
                            _loginSubmitted = false;
                            MailBridgeLog.Warn(
                                NavigationUserAgentLogCategory,
                                "The provider showed a rejection banner for this sign-in attempt; trying once more with a fresh login page.",
                                new Dictionary<string, object?> { ["attempt"] = reloginAttempts + 1 });
                            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                            await RetryLoginFromLandingPageAsync(page, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        const string RejectionReason = "The provider rejected the email address and password combination. The mail.com web login does not accept an app password; use the account password, or clear MAILBRIDGE_PROBE_PASSWORD and type it in the browser window. No login is retried automatically.";
                        if (_options.Headed)
                        {
                            // A person is watching. Keep the window open so the operator can see the message
                            // and finish the sign-in by hand; the session continues once the mailbox loads.
                            if (!rejectionLogged)
                            {
                                rejectionLogged = true;
                                _stateMachine.MarkFailed(RejectionReason);
                                string? screenshot = await TrySaveScreenshotAsync(page, "login-rejected.png").ConfigureAwait(false);
                                MailBridgeLog.Error(
                                    NavigationUserAgentLogCategory,
                                    RejectionReason + " The browser window stays open: complete the sign-in there by hand; the session continues by itself once the mailbox loads.",
                                    new Dictionary<string, object?>
                                    {
                                        ["page"] = DescribeUrlForLog(url),
                                        ["title"] = await SafeTitleAsync(page).ConfigureAwait(false),
                                        ["screenshot"] = screenshot ?? string.Empty,
                                    });
                            }

                            rejectionSightings = 0;
                        }
                        else
                        {
                            _stateMachine.MarkFailed(RejectionReason);
                            MailBridgeLog.Error(NavigationUserAgentLogCategory, RejectionReason);
                            throw new BrowserAuthenticationRequiredException(LoginState.NeedsOperator, RejectionReason);
                        }
                    }
                }
                else
                {
                    rejectionSightings = 0;
                }
            }

            // Sometimes login.mail.com closes the form and lands back on the public landing page without a
            // session and without an error message. One more sign-in attempt from that page succeeds, so the
            // bridge tries once more before giving up; a rejection banner still stops it immediately.
            if (!passwordVisible && !challenge)
            {
                string hostNow = HostOf(url);
                bool onLandingPage = hostNow.Equals("www.mail.com", StringComparison.OrdinalIgnoreCase)
                    || hostNow.Equals("mail.com", StringComparison.OrdinalIgnoreCase);
                if (_loginSubmitted && onLandingPage && reloginAttempts < MaximumReloginAttempts)
                {
                    landingSince ??= DateTimeOffset.UtcNow;
                    if (DateTimeOffset.UtcNow - landingSince.Value >= TimeSpan.FromSeconds(6))
                    {
                        reloginAttempts++;
                        landingSince = null;
                        _loginSubmitted = false;
                        MailBridgeLog.Warn(
                            NavigationUserAgentLogCategory,
                            "The login form closed without a session; trying the sign-in once more.",
                            new Dictionary<string, object?> { ["attempt"] = reloginAttempts + 1 });
                        await RetryLoginFromLandingPageAsync(page, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
                else
                {
                    landingSince = null;
                }
            }

            if (DateTimeOffset.UtcNow >= nextProgressLog)
            {
                nextProgressLog = DateTimeOffset.UtcNow.AddSeconds(10);
                Dictionary<string, object?> progress = new(StringComparer.Ordinal)
                {
                    ["host"] = HostOf(url),
                    ["page"] = DescribeUrlForLog(url),
                    ["title"] = await SafeTitleAsync(page).ConfigureAwait(false),
                    ["form"] = passwordVisible,
                };
                if (!passwordVisible && HostOf(url).EndsWith("mail.com", StringComparison.OrdinalIgnoreCase))
                {
                    progress["text"] = await SafeBodyPreviewAsync(page).ConfigureAwait(false);
                }

                MailBridgeLog.Info(NavigationUserAgentLogCategory, "Still waiting for the mail.com mailbox.", progress);

                if (passwordVisible && !formStillVisibleLogged)
                {
                    formStillVisibleLogged = true;
                    MailBridgeLog.Warn(
                        NavigationUserAgentLogCategory,
                        "The login form is still visible after the submission.",
                        new Dictionary<string, object?> { ["form"] = await DescribeLoginFormAsync(page).ConfigureAwait(false) });
                }
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(bool LoggedIn, string Reason)> DetectLoggedInAsync(
        IPage page,
        string url,
        Uri? initialUri,
        IReadOnlySet<string> baselineCookieKeys,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return (false, string.Empty);
        }

        // The interception host renders the two-factor page; being there is never a completed login.
        if (uri.Host.Contains("interception", StringComparison.OrdinalIgnoreCase)
            || url.Contains("logininterception", StringComparison.OrdinalIgnoreCase))
        {
            return (false, string.Empty);
        }

        if (_tokens.HasAnyToken)
        {
            return (true, "the application obtained a bearer token");
        }

        if (!string.IsNullOrEmpty(ReadQueryValue(url, "sid")))
        {
            return (true, "the URL carries a sid session parameter");
        }

        if (LooksLikeLoginUrl(url))
        {
            return (false, string.Empty);
        }

        string host = uri.Host;
        bool navigatorHost = host.StartsWith("navigator-", StringComparison.OrdinalIgnoreCase)
            && host.EndsWith(".mail.com", StringComparison.OrdinalIgnoreCase);
        if (navigatorHost)
        {
            return (true, "the browser is on the webmail host");
        }

        bool originChanged = initialUri is not null && !string.Equals(initialUri.Host, host, StringComparison.OrdinalIgnoreCase);
        if (originChanged && !IsLoginOrLandingHost(host))
        {
            bool newSessionCookie = await HasNewSessionCookieAsync(page, url, baselineCookieKeys).ConfigureAwait(false);
            if (newSessionCookie)
            {
                return (true, "the provider issued a new session cookie on the authenticated host");
            }
        }

        return (false, string.Empty);
    }

    private static bool IsLoginOrLandingHost(string host)
    {
        if (host.Equals("mail.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("www.mail.com", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return host.StartsWith("login.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("signup.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("password.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("support.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("account.", StringComparison.OrdinalIgnoreCase)
            || host.Contains("interception", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> IsPasswordVisibleAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await page.EvaluateAsync<bool>(PasswordVisibleScript).ConfigureAwait(false);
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

    private static async Task<bool> IsChallengeVisibleAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await page.EvaluateAsync<bool>(ChallengeScript).ConfigureAwait(false);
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

    private static async Task<bool> IsLoginRejectedAsync(IPage page, string url, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                && uri.AbsolutePath.Equals("/logout", StringComparison.OrdinalIgnoreCase)
                && uri.Query.Contains("ls=wd", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch (UriFormatException)
        {
        }

        try
        {
            return await page.EvaluateAsync<bool>(LoginRejectedScript).ConfigureAwait(false);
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

    private static async Task<bool> IsChallengeCodeRejectedAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await page.EvaluateAsync<bool>(CodeRejectedScript).ConfigureAwait(false);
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
    /// Types an operator supplied second factor code into the visible code field of a challenge page and
    /// submits it. It only fills what the operator supplied; it never generates or guesses a code.
    /// </summary>
    private static async Task<bool> SubmitChallengeCodeAsync(IPage page, string code, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ILocator candidates = page.Locator("input:visible");
            int count = await candidates.CountAsync().ConfigureAwait(false);
            ILocator? target = null;
            for (int i = 0; i < count; i++)
            {
                ILocator candidate = candidates.Nth(i);
                string type = (await candidate.GetAttributeAsync("type").ConfigureAwait(false) ?? "text").ToLowerInvariant();
                if (type is "password" or "hidden" or "checkbox" or "radio" or "submit" or "button" or "file" or "email")
                {
                    continue;
                }

                string hint = ((await candidate.GetAttributeAsync("name").ConfigureAwait(false) ?? string.Empty) + " "
                    + (await candidate.GetAttributeAsync("id").ConfigureAwait(false) ?? string.Empty) + " "
                    + (await candidate.GetAttributeAsync("placeholder").ConfigureAwait(false) ?? string.Empty) + " "
                    + (await candidate.GetAttributeAsync("aria-label").ConfigureAwait(false) ?? string.Empty) + " "
                    + (await candidate.GetAttributeAsync("autocomplete").ConfigureAwait(false) ?? string.Empty) + " "
                    + (await candidate.GetAttributeAsync("inputmode").ConfigureAwait(false) ?? string.Empty)).ToLowerInvariant();

                target ??= candidate;
                if (Regex.IsMatch(hint, "(code|otp|token|pin|mfa|digit|number|verification|numeric|one-time)"))
                {
                    target = candidate;
                    break;
                }
            }

            if (target is null)
            {
                return false;
            }

            await target.FillAsync(code, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);

            ILocator buttons = page.Locator("button:visible, input[type=\"submit\"]:visible, input[type=\"button\"]:visible");
            int buttonCount = await buttons.CountAsync().ConfigureAwait(false);
            for (int i = 0; i < buttonCount; i++)
            {
                ILocator button = buttons.Nth(i);
                string text;
                try
                {
                    text = ((await button.InnerTextAsync().ConfigureAwait(false)) ?? string.Empty)
                        + " " + ((await button.GetAttributeAsync("value").ConfigureAwait(false)) ?? string.Empty);
                }
                catch (PlaywrightException)
                {
                    continue;
                }

                if (Regex.IsMatch(text, "continue|verify|submit|confirm|next", RegexOptions.IgnoreCase))
                {
                    await button.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                    return true;
                }
            }

            await target.PressAsync("Enter").ConfigureAwait(false);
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

    private static async Task<bool> HasNewSessionCookieAsync(IPage page, string url, IReadOnlySet<string> baselineCookieKeys)
    {
        try
        {
            string host = new Uri(url).Host;
            IReadOnlyList<BrowserContextCookiesResult> cookies = await page.Context.CookiesAsync().ConfigureAwait(false);
            foreach (BrowserContextCookiesResult cookie in cookies)
            {
                string domain = cookie.Domain.TrimStart('.');
                bool domainMatches = host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)
                    || domain.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
                if (!domainMatches)
                {
                    continue;
                }

                string key = cookie.Domain + "|" + cookie.Path + "|" + cookie.Name;
                if (!baselineCookieKeys.Contains(key))
                {
                    return true;
                }
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (TimeoutException)
        {
        }
        catch (UriFormatException)
        {
        }

        return false;
    }

    private static async Task<IReadOnlySet<string>> ReadCookieKeysAsync(IBrowserContext? context)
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

    private static async Task WaitForStablePageAsync(IPage page, CancellationToken cancellationToken)
    {
        string lastUrl = SafeUrl(page);
        DateTimeOffset stableSince = DateTimeOffset.UtcNow;
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            string current = SafeUrl(page);
            if (!string.Equals(current, lastUrl, StringComparison.Ordinal))
            {
                lastUrl = current;
                stableSince = DateTimeOffset.UtcNow;
                MailBridgeLog.Debug(NavigationUserAgentLogCategory, "The login page navigated to " + DescribeUrlForLog(current) + "; waiting for it to settle.");
                continue;
            }

            if (DateTimeOffset.UtcNow - stableSince > TimeSpan.FromMilliseconds(1500))
            {
                return;
            }
        }
    }

    private async Task<bool> TryClickLabelAsync(string label, IReadOnlyList<string> selectors, CancellationToken cancellationToken)
    {
        IPage? page = _page;
        if (_isClosed || page is null)
        {
            return false;
        }

        string wanted = label.Trim();
        if (wanted.Length == 0)
        {
            return false;
        }

        IReadOnlyList<FrameRoot> roots = FrameRoots.For(page);
        List<ClickCandidate> candidates = [];

        for (int rootIndex = 0; rootIndex < roots.Count; rootIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FrameRoot root = roots[rootIndex];
            for (int selectorIndex = 0; selectorIndex < selectors.Count; selectorIndex++)
            {
                string selector = selectors[selectorIndex];
                try
                {
                    ILocator locator = root.Locator(selector);
                    int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), 100);
                    for (int index = 0; index < count; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ILocator candidate = locator.Nth(index);
                        if (!await candidate.IsVisibleAsync().ConfigureAwait(false))
                        {
                            continue;
                        }

                        string text = Normalize(await SafeInnerTextAsync(candidate).ConfigureAwait(false));
                        string aria = Normalize(await SafeAttributeAsync(candidate, "aria-label").ConfigureAwait(false));
                        string title = Normalize(await SafeAttributeAsync(candidate, "title").ConfigureAwait(false));

                        int score = 0;
                        if (text.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                            || aria.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                            || title.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                        {
                            score = 3;
                        }
                        else if ((text.Length > 0 && text.Length <= 200 && text.Contains(wanted, StringComparison.OrdinalIgnoreCase))
                            || aria.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                            || title.Contains(wanted, StringComparison.OrdinalIgnoreCase))
                        {
                            score = 1;
                        }

                        if (score > 0)
                        {
                            candidates.Add(new ClickCandidate(rootIndex, selectorIndex, index, score));
                        }
                    }
                }
                catch (PlaywrightException)
                {
                }
                catch (TimeoutException)
                {
                }
            }
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        foreach (ClickCandidate candidate in candidates.OrderByDescending(static item => item.Score))
        {
            try
            {
                ILocator target = roots[candidate.RootIndex].Locator(selectors[candidate.SelectorIndex]).Nth(candidate.Index);
                await target.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                return true;
            }
            catch (PlaywrightException)
            {
            }
            catch (TimeoutException)
            {
            }
        }

        return false;
    }

    private static async Task<string> SafeInnerTextAsync(ILocator locator)
    {
        try
        {
            return await locator.InnerTextAsync().ConfigureAwait(false);
        }
        catch (PlaywrightException)
        {
            return string.Empty;
        }
        catch (TimeoutException)
        {
            return string.Empty;
        }
    }

    private static async Task<string> SafeAttributeAsync(ILocator locator, string name)
    {
        try
        {
            return await locator.GetAttributeAsync(name).ConfigureAwait(false) ?? string.Empty;
        }
        catch (PlaywrightException)
        {
            return string.Empty;
        }
        catch (TimeoutException)
        {
            return string.Empty;
        }
    }

    private static string Normalize(string value)
    {
        return (value ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
    }

    private static string SafeUrl(IPage page)
    {
        try
        {
            return page.Url ?? string.Empty;
        }
        catch (PlaywrightException)
        {
            return string.Empty;
        }
        catch (ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private static string HostOf(string url)
    {
        try
        {
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : "(unknown)";
        }
        catch (UriFormatException)
        {
            return "(unknown)";
        }
    }

    private static string DescribeUrlForLog(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                return uri.Scheme + "://" + uri.Host + uri.AbsolutePath;
            }
        }
        catch (UriFormatException)
        {
        }

        return "(unparseable URL)";
    }

    private async Task<string?> TrySaveScreenshotAsync(IPage page, string fileName)
    {
        try
        {
            string path = Path.Combine(_accountDirectory, fileName);
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = path, Timeout = 10000 }).ConfigureAwait(false);
            return path;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task RetryLoginFromLandingPageAsync(IPage page, CancellationToken cancellationToken)
    {
        try
        {
            await page.GotoAsync(_loginUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60000 }).WaitAsync(cancellationToken).ConfigureAwait(false);
            await WaitForStablePageAsync(page, cancellationToken).ConfigureAwait(false);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await FillLoginFormAsync(page, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            MailBridgeLog.Warn(NavigationUserAgentLogCategory, "The second sign-in attempt could not be started: " + ex.Message);
        }
    }

    private static async Task<string> DescribeLoginFormAsync(IPage page)
    {
        const string Script = """
            () => {
              const inputs = [];
              for (const el of document.querySelectorAll('form input')) {
                inputs.push([el.getAttribute('name') || '', el.getAttribute('type') || 'text', el.getAttribute('id') || '', String((el.value || '').length)].join('|'));
              }
              const buttons = [];
              for (const el of document.querySelectorAll('form button, form input[type="submit"]')) {
                buttons.push([((el.innerText || el.value || '') + '').replace(/\s+/g, ' ').trim().slice(0, 40), el.getAttribute('type') || '', el.getAttribute('id') || ''].join('|'));
              }
              const text = (document.body ? document.body.innerText : '').replace(/\s+/g, ' ');
              const marker = text.search(/invalid|incorrect|try again|error|blocked|unusual|verify/i);
              return 'inputs=' + inputs.join(',') + ' buttons=' + buttons.join(',') + ' text=' + (marker >= 0 ? text.slice(Math.max(0, marker - 60), marker + 160) : '(none)');
            }
            """;
        try
        {
            return await page.EvaluateAsync<string>(Script).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or ObjectDisposedException)
        {
            return "(unavailable)";
        }
    }

    private static async Task<string> SafeBodyPreviewAsync(IPage page)
    {
        try
        {
            string text = await page.EvaluateAsync<string>("() => (document.body ? document.body.innerText : '').replace(/\\s+/g, ' ').trim()").ConfigureAwait(false) ?? string.Empty;
            return text.Length <= 240 ? text : text[..240];
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or ObjectDisposedException)
        {
            return "(unavailable)";
        }
    }

    private static async Task<string> SafeTitleAsync(IPage page)
    {
        try
        {
            string? title = await page.TitleAsync().ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(title) ? "(none)" : title.Trim();
        }
        catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException or TimeoutException)
        {
            return "(unavailable)";
        }
    }

    private static bool LooksLikeLoginUrl(string url)
    {
        string working = url.ToLowerInvariant();
        int schemeIndex = working.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            int slash = working.IndexOf('/', schemeIndex + 3);
            working = slash >= 0 ? working[slash..] : "/";
        }

        return working.Contains("login", StringComparison.Ordinal)
            || working.Contains("signin", StringComparison.Ordinal)
            || working.Contains("sign-in", StringComparison.Ordinal)
            || working.Contains("sign_in", StringComparison.Ordinal);
    }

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

    private sealed class RequestWaiter
    {
        public RequestWaiter(Func<BrowserObservedRequest, bool> predicate)
        {
            Predicate = predicate;
        }

        public Func<BrowserObservedRequest, bool> Predicate { get; }

        public TaskCompletionSource<BrowserObservedRequest?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ClickCandidate
    {
        public ClickCandidate(int rootIndex, int selectorIndex, int index, int score)
        {
            RootIndex = rootIndex;
            SelectorIndex = selectorIndex;
            Index = index;
            Score = score;
        }

        public int RootIndex { get; }

        public int SelectorIndex { get; }

        public int Index { get; }

        public int Score { get; }
    }

    private sealed record LoginFieldInfo(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("type")] string? Type);

    private sealed record LoginFormInfo(
        [property: JsonPropertyName("email")] LoginFieldInfo? Email,
        [property: JsonPropertyName("password")] LoginFieldInfo? Password,
        [property: JsonPropertyName("opened")] bool Opened,
        [property: JsonPropertyName("navigated")] bool Navigated);

    private const string PasswordVisibleScript = """
        () => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          for (const input of document.querySelectorAll('input[type="password"]')) {
            if (isVisible(input)) { return true; }
          }
          return false;
        }
        """;

    private const string ChallengeScript = """
        () => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          const url = (window.location.href || '').toLowerCase();
          if (/(challenge|mfa|captcha|two-factor|2fa|verify|otp|totp|security-check|interception)/.test(url)) { return true; }
          const textPatterns = [
            'two-factor authentication',
            'two factor authentication',
            'authentication app',
            '6-digit',
            'six-digit',
            'verification code',
            'enter the code'
          ];
          const seen = new Set();
          const visitText = (root) => {
            if (!root) { return false; }
            const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
            let node;
            while ((node = walker.nextNode())) {
              const value = (node.nodeValue || '').toLowerCase();
              if (!value.trim()) { continue; }
              const parent = node.parentElement;
              if (parent && !isVisible(parent)) { continue; }
              for (const pattern of textPatterns) {
                if (value.includes(pattern)) { return true; }
              }
            }
            const elements = root.querySelectorAll ? root.querySelectorAll('*') : [];
            for (const element of elements) {
              if (element.shadowRoot && !seen.has(element.shadowRoot)) {
                seen.add(element.shadowRoot);
                if (visitText(element.shadowRoot)) { return true; }
              }
            }
            return false;
          };
          if (visitText(document)) { return true; }
          for (const input of document.querySelectorAll('input')) {
            if (!isVisible(input) || input.disabled) { continue; }
            const type = (input.getAttribute('type') || 'text').toLowerCase();
            if (type === 'password' || type === 'hidden') { continue; }
            const hint = ((input.getAttribute('name') || '') + ' ' + (input.getAttribute('id') || '') + ' ' + (input.getAttribute('placeholder') || '') + ' ' + (input.getAttribute('autocomplete') || '') + ' ' + (input.getAttribute('aria-label') || '')).toLowerCase();
            if (/(^|[^a-z])(code|otp|token|pin|mfa|digit|digits|number|verification)([^a-z]|$)/.test(hint)) { return true; }
            const inputMode = (input.getAttribute('inputmode') || '').toLowerCase();
            const maxLength = parseInt(input.getAttribute('maxlength') || '0', 10);
            if ((inputMode === 'numeric' || type === 'number' || type === 'tel') && maxLength > 0 && maxLength <= 8) { return true; }
          }
          for (const frame of document.querySelectorAll('iframe')) {
            if (!isVisible(frame)) { continue; }
            const source = ((frame.getAttribute('src') || '') + ' ' + (frame.getAttribute('title') || '')).toLowerCase();
            if (/(captcha|recaptcha|hcaptcha|turnstile|challenge|interception)/.test(source)) { return true; }
          }
          return false;
        }
        """;

    private const string LoginRejectedScript = """
        () => {
          const patterns = [
            'invalid email address',
            'password combination',
            'invalid password',
            'incorrect password',
            'invalid username or password'
          ];
          const seen = new Set();
          const visit = (root) => {
            if (!root) { return false; }
            const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
            let node;
            while ((node = walker.nextNode())) {
              const value = (node.nodeValue || '').toLowerCase();
              if (!value.trim()) { continue; }
              const parent = node.parentElement;
              if (parent) {
                const style = window.getComputedStyle(parent);
                if (style.display === 'none' || style.visibility === 'hidden') { continue; }
              }
              for (const pattern of patterns) {
                if (value.includes(pattern)) { return true; }
              }
            }
            const elements = root.querySelectorAll ? root.querySelectorAll('*') : [];
            for (const element of elements) {
              if (element.shadowRoot && !seen.has(element.shadowRoot)) {
                seen.add(element.shadowRoot);
                if (visit(element.shadowRoot)) { return true; }
              }
            }
            return false;
          };
          return visit(document);
        }
        """;

    private const string CodeRejectedScript = """
        () => {
          const patterns = [
            'number sequence you have entered is not correct',
            'please re-enter the six-digit number',
            'code you have entered is not correct',
            'code is incorrect',
            'invalid code',
            'incorrect code',
            'verification code is invalid'
          ];
          const seen = new Set();
          const visit = (root) => {
            if (!root) { return false; }
            const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
            let node;
            while ((node = walker.nextNode())) {
              const value = (node.nodeValue || '').toLowerCase();
              if (!value.trim()) { continue; }
              const parent = node.parentElement;
              if (parent) {
                const style = window.getComputedStyle(parent);
                if (style.display === 'none' || style.visibility === 'hidden') { continue; }
              }
              for (const pattern of patterns) {
                if (value.includes(pattern)) { return true; }
              }
            }
            const elements = root.querySelectorAll ? root.querySelectorAll('*') : [];
            for (const element of elements) {
              if (element.shadowRoot && !seen.has(element.shadowRoot)) {
                seen.add(element.shadowRoot);
                if (visit(element.shadowRoot)) { return true; }
              }
            }
            return false;
          };
          return visit(document);
        }
        """;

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
                return JSON.stringify({ email: null, password: null, opened: false, navigated: true });
              }
            }
          }

          return JSON.stringify({
            email: fields.email,
            password: fields.password,
            opened: fields.email !== null,
            navigated: false
          });
        }
        """;
}
