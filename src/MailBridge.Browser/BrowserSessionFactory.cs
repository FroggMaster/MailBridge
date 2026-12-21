using System.Globalization;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;

namespace MailBridge.Browser;

/// <summary>
/// Creates and reuses one browser session per account, limits how many browsers run at once to
/// <see cref="BrowserOptions.MaxConcurrentBrowsers"/>, owns the account authentication state machines and
/// shuts every session down cleanly so no browser process is left behind.
/// </summary>
public sealed class BrowserSessionFactory : IAsyncDisposable
{
    private readonly BrowserOptions _options;
    private readonly string _loginUrl;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slots;
    private readonly Dictionary<Guid, AccountEntry> _accounts = [];
    private readonly HashSet<BrowserSession> _slottedSessions = [];
    private bool _shutdown;

    /// <summary>Initializes a new session factory.</summary>
    /// <param name="options">The browser options.</param>
    /// <param name="loginUrl">The provider login page, defaulting to <see cref="BrowserSession.DefaultLoginUrl"/>.</param>
    public BrowserSessionFactory(BrowserOptions options, string? loginUrl = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _loginUrl = string.IsNullOrWhiteSpace(loginUrl) ? BrowserSession.DefaultLoginUrl : loginUrl.Trim();
        int maxConcurrent = Math.Max(1, options.MaxConcurrentBrowsers);
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    /// <summary>Gets the browser options the factory was created with.</summary>
    public BrowserOptions Options => _options;

    /// <summary>Gets whether the browser is enabled in the configuration.</summary>
    public bool IsEnabled => _options.Enabled;

    /// <summary>Gets the login page the factory's sessions open.</summary>
    public string LoginUrl => _loginUrl;

    /// <summary>
    /// Asks the operator for a second factor code when a headless session reaches a challenge page. The
    /// delegate receives the account identifier and returns the code to fill in, or null when no code will
    /// be supplied. Headed sessions ignore it because the operator completes the challenge in the window.
    /// </summary>
    public Func<Guid, CancellationToken, Task<string?>>? CodeProvider { get; set; }

    /// <summary>
    /// Resolves a per-account environment variable by account identifier and name, or null when none is
    /// stored. The browser password lookup checks it before the process environment variable.
    /// </summary>
    public Func<Guid, string, CancellationToken, Task<string?>>? EnvironmentProvider { get; set; }

    /// <summary>Gets the authentication state of an account.</summary>
    /// <param name="accountId">The account identifier.</param>
    /// <returns>The state, or <see cref="LoginState.Unauthenticated"/> when no attempt has been made.</returns>
    public LoginState GetLoginState(Guid accountId)
    {
        lock (_gate)
        {
            return _accounts.TryGetValue(accountId, out AccountEntry? entry)
                ? entry.StateMachine.State
                : LoginState.Unauthenticated;
        }
    }

    /// <summary>Gets the recorded reason for an account's authentication state, when one is known.</summary>
    /// <param name="accountId">The account identifier.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    public string? GetLoginStateReason(Guid accountId)
    {
        lock (_gate)
        {
            return _accounts.TryGetValue(accountId, out AccountEntry? entry)
                ? entry.StateMachine.Reason
                : null;
        }
    }

    /// <summary>Finds the live browser session for an account, if one is open.</summary>
    /// <param name="accountId">The account identifier.</param>
    /// <returns>The session, or <see langword="null"/> when no live session exists.</returns>
    public BrowserSession? FindSession(Guid accountId)
    {
        lock (_gate)
        {
            if (_accounts.TryGetValue(accountId, out AccountEntry? entry)
                && entry.Session is { IsClosed: false } session)
            {
                return session;
            }

            return null;
        }
    }

    /// <summary>
    /// Returns the account's live browser session, or starts one when none is open and the account survival
    /// rules allow the attempt. A failed login or an expired session is not retried automatically; only an
    /// operator initiated call may start a new attempt from the state that needs the operator.
    /// </summary>
    /// <param name="accountId">The account identifier.</param>
    /// <param name="emailAddress">The account address used to fill the login form when a session must be started.</param>
    /// <param name="operatorInitiated">Whether a person asked for this authentication.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The authenticated browser session.</returns>
    /// <exception cref="BrowserAuthenticationRequiredException">The operator must authenticate before a session can be provided.</exception>
    /// <exception cref="BrowserUnavailableException">The browser is disabled or could not be started.</exception>
    public async Task<BrowserSession> GetOrCreateSessionAsync(
        Guid accountId,
        string emailAddress,
        bool operatorInitiated,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_options.Enabled)
        {
            throw new BrowserUnavailableException("The browser is disabled in the configuration, so no mail.com session can be established.");
        }

        Task<BrowserSession>? waitForStart = null;
        TaskCompletionSource<BrowserSession>? startSource = null;
        AccountEntry entry;

        lock (_gate)
        {
            if (_shutdown)
            {
                throw new ObjectDisposedException(nameof(BrowserSessionFactory), "The browser session factory has been shut down.");
            }

            if (!_accounts.TryGetValue(accountId, out AccountEntry? existing))
            {
                existing = new AccountEntry(new LoginStateMachine());
                _accounts[accountId] = existing;
            }

            entry = existing;
            if (entry.Session is { IsClosed: false } liveSession)
            {
                return liveSession;
            }

            if (entry.Starting is not null)
            {
                waitForStart = entry.Starting.Task;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(emailAddress))
                {
                    throw new ArgumentException("An email address is required to start a mail.com browser session.", nameof(emailAddress));
                }

                if (entry.StateMachine.State == LoginState.Authenticated)
                {
                    entry.StateMachine.MarkSessionExpired("The browser session for the account ended.");
                }

                string reason = operatorInitiated
                    ? "An operator initiated a mail.com authentication."
                    : "Automatic mail.com session establishment started.";
                if (!entry.StateMachine.TryBeginAuthentication(operatorInitiated, reason))
                {
                    throw new BrowserAuthenticationRequiredException(entry.StateMachine.State, entry.StateMachine.Reason);
                }

                startSource = new TaskCompletionSource<BrowserSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                entry.Starting = startSource;
            }
        }

        if (waitForStart is not null)
        {
            return await waitForStart.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        TaskCompletionSource<BrowserSession> source = startSource!;
        try
        {
            BrowserSession session = await StartSessionCoreAsync(accountId, emailAddress, entry, cancellationToken).ConfigureAwait(false);
            bool closedEarly = false;
            lock (_gate)
            {
                if (ReferenceEquals(entry.Starting, source))
                {
                    entry.Starting = null;
                }

                if (session.IsClosed)
                {
                    closedEarly = true;
                }
                else
                {
                    entry.Session = session;
                }
            }

            if (closedEarly)
            {
                BrowserAuthenticationRequiredException closedException = new(
                    LoginState.NeedsOperator,
                    "The browser session closed before it could be used; an operator must authenticate.");
                source.TrySetException(closedException);
                throw closedException;
            }

            source.TrySetResult(session);
            return session;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (ReferenceEquals(entry.Starting, source))
                {
                    entry.Starting = null;
                }

                if (entry.StateMachine.State == LoginState.Authenticating)
                {
                    entry.StateMachine.MarkFailed("The browser session could not be started: " + ex.Message);
                }
            }

            source.TrySetException(ex);
            throw;
        }
    }

    /// <summary>
    /// Marks the account's session as expired by the provider, closes the browser and moves the account to
    /// the state that needs the operator. No automatic re-login is attempted.
    /// </summary>
    /// <param name="accountId">The account identifier.</param>
    /// <param name="reason">Why the session ended.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes when the session is closed.</returns>
    public async Task MarkSessionExpiredAsync(Guid accountId, string reason, CancellationToken cancellationToken = default)
    {
        BrowserSession? session;
        lock (_gate)
        {
            if (!_accounts.TryGetValue(accountId, out AccountEntry? entry))
            {
                entry = new AccountEntry(new LoginStateMachine());
                _accounts[accountId] = entry;
            }

            if (!entry.StateMachine.MarkSessionExpired(reason) && entry.StateMachine.State != LoginState.NeedsOperator)
            {
                entry.StateMachine.MarkNeedsOperator(reason);
            }

            session = entry.Session;
        }

        MailBridgeLog.Warn(
            "Browser",
            "The mail.com session ended: " + reason + " No automatic re-login is attempted; the account needs the operator.",
            new Dictionary<string, object?> { ["accountId"] = accountId.ToString("N", CultureInfo.InvariantCulture) });

        if (session is not null)
        {
            await session.CloseAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the account's live browser session, if any, without changing its authentication state.</summary>
    /// <param name="accountId">The account identifier.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes when the session is closed.</returns>
    public async Task CloseSessionAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        BrowserSession? session;
        lock (_gate)
        {
            session = _accounts.TryGetValue(accountId, out AccountEntry? entry) ? entry.Session : null;
        }

        if (session is not null)
        {
            await session.CloseAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Closes every live browser session and refuses to start new ones.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes when every browser has been closed.</returns>
    public async Task ShutdownAllAsync(CancellationToken cancellationToken = default)
    {
        List<BrowserSession> sessions;
        lock (_gate)
        {
            _shutdown = true;
            sessions = [.. _slottedSessions];
        }

        if (sessions.Count == 0)
        {
            return;
        }

        Task[] tasks = new Task[sessions.Count];
        for (int index = 0; index < sessions.Count; index++)
        {
            tasks[index] = sessions[index].CloseAsync(cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await ShutdownAllAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<BrowserSession> StartSessionCoreAsync(
        Guid accountId,
        string emailAddress,
        AccountEntry entry,
        CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        BrowserSession? session = null;
        try
        {
            session = new BrowserSession(accountId, emailAddress, _options, entry.StateMachine, _loginUrl, CodeProvider, EnvironmentProvider)
            {
                ClosedCallback = OnSessionClosed,
            };

            lock (_gate)
            {
                _slottedSessions.Add(session);
            }

            // A headless attempt has no operator to complete anything, so it is bounded by the operation
            // timeout. A headed attempt waits for the operator while the caller's cancellation token lives.
            using CancellationTokenSource? timeoutSource = !_options.Headed
                ? new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(10, _options.OperationTimeoutSeconds)))
                : null;
            using CancellationTokenSource? linked = timeoutSource is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
            CancellationToken loginToken = linked?.Token ?? cancellationToken;

            try
            {
                await session.StartAsync(loginToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutSource is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
            {
                throw new BrowserAuthenticationRequiredException(
                    LoginState.NeedsOperator,
                    "The headless mail.com login did not complete within the configured operation timeout; an operator must authenticate.");
            }

            return session;
        }
        catch
        {
            if (session is not null)
            {
                await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                _slots.Release();
            }

            throw;
        }
    }

    private void OnSessionClosed(BrowserSession session)
    {
        bool releaseSlot = false;
        lock (_gate)
        {
            if (_accounts.TryGetValue(session.AccountId, out AccountEntry? entry)
                && ReferenceEquals(entry.Session, session))
            {
                entry.Session = null;
            }

            if (_slottedSessions.Remove(session))
            {
                releaseSlot = true;
            }
        }

        if (releaseSlot)
        {
            try
            {
                _slots.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed class AccountEntry
    {
        public AccountEntry(LoginStateMachine stateMachine)
        {
            StateMachine = stateMachine;
        }

        public LoginStateMachine StateMachine { get; }

        public BrowserSession? Session { get; set; }

        public TaskCompletionSource<BrowserSession>? Starting { get; set; }
    }
}
