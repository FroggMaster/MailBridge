namespace MailBridge.Browser;

/// <summary>The authentication state of an account, as defined by ADR-0011.</summary>
public enum LoginState
{
    /// <summary>No session has been established for the account yet.</summary>
    Unauthenticated,

    /// <summary>A single login attempt is in progress for the account.</summary>
    Authenticating,

    /// <summary>A person has to complete a login, a second factor or a challenge, or a previous login failed.</summary>
    NeedsOperator,

    /// <summary>A mailbox session is established and the application obtained its tokens.</summary>
    Authenticated,

    /// <summary>The provider ended the session.</summary>
    SessionExpired,
}

/// <summary>
/// The authentication state machine of ADR-0011. One instance lives per account so that failed
/// credentials, challenges, and other operator-required login failures are never retried automatically.
/// A provider-expired session is retried once on the next scheduled pass using the configured credentials.
/// </summary>
public sealed class LoginStateMachine
{
    private readonly object _gate = new();
    private LoginState _state = LoginState.Unauthenticated;
    private string? _reason;
    private DateTimeOffset? _lastTransitionUtc;
    private int _attemptCount;

    /// <summary>Gets the current authentication state.</summary>
    public LoginState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>Gets the reason recorded for the current state, when one is known.</summary>
    public string? Reason
    {
        get
        {
            lock (_gate)
            {
                return _reason;
            }
        }
    }

    /// <summary>Gets when the state last changed.</summary>
    public DateTimeOffset? LastTransitionUtc
    {
        get
        {
            lock (_gate)
            {
                return _lastTransitionUtc;
            }
        }
    }

    /// <summary>Gets how many login attempts have been started for the account.</summary>
    public int AttemptCount
    {
        get
        {
            lock (_gate)
            {
                return _attemptCount;
            }
        }
    }

    /// <summary>Raised after every state transition.</summary>
    public event Action<LoginState, string?>? StateChanged;

    /// <summary>
    /// Requests permission to start one login attempt.
    /// </summary>
    /// <param name="operatorInitiated">Whether a person is present and asked for the login.</param>
    /// <param name="reason">An optional description of why the attempt is being made.</param>
    /// <returns>
    /// <see langword="true"/> when exactly one attempt may start; <see langword="false"/> when an attempt
    /// is already running, the account is authenticated, or a previous operator-required failure is
    /// waiting for intervention.
    /// </returns>
    public bool TryBeginAuthentication(bool operatorInitiated, string? reason = null)
    {
        bool started;
        bool changed = false;
        LoginState newState = LoginState.Unauthenticated;
        string? newReason = null;

        lock (_gate)
        {
            if (_state is LoginState.Authenticating or LoginState.Authenticated)
            {
                return false;
            }

            if (operatorInitiated)
            {
                _attemptCount++;
                _state = LoginState.Authenticating;
                _reason = reason ?? "An operator initiated authentication.";
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                changed = true;
                newState = _state;
                newReason = _reason;
                started = true;
            }
            else if (_state == LoginState.SessionExpired)
            {
                _attemptCount++;
                _state = LoginState.Authenticating;
                _reason = reason ?? "Automatic re-authentication after provider session expiry started.";
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                changed = true;
                newState = _state;
                newReason = _reason;
                started = true;
            }
            else if (_state == LoginState.Unauthenticated && _attemptCount == 0)
            {
                _attemptCount++;
                _state = LoginState.Authenticating;
                _reason = reason ?? "Automatic session establishment started.";
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                changed = true;
                newState = _state;
                newReason = _reason;
                started = true;
            }
            else
            {
                if (_state == LoginState.SessionExpired)
                {
                    _state = LoginState.NeedsOperator;
                    _reason = _reason ?? "The provider session expired; an operator must authenticate.";
                    _lastTransitionUtc = DateTimeOffset.UtcNow;
                    changed = true;
                    newState = _state;
                    newReason = _reason;
                }
                else if (string.IsNullOrWhiteSpace(_reason))
                {
                    // The reason that says what the operator has to do is kept; a refused
                    // automatic attempt must not replace it with the reason of the attempt.
                    _reason = reason ?? (_state == LoginState.NeedsOperator
                        ? "Login is not retried automatically after a failure; an operator must authenticate."
                        : "Login is not retried automatically; an operator must authenticate.");
                }

                started = false;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(newState, newReason);
        }

        return started;
    }

    /// <summary>Marks an in-progress login as successful.</summary>
    /// <param name="note">An optional description, for example the session identifier source.</param>
    /// <returns><see langword="true"/> when the state changed.</returns>
    public bool MarkAuthenticated(string? note = null)
    {
        bool changed = false;
        string? newReason = null;
        lock (_gate)
        {
            if (_state != LoginState.Authenticated)
            {
                _state = LoginState.Authenticated;
                _reason = note ?? "The mailbox session is established.";
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                changed = true;
                newReason = _reason;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(LoginState.Authenticated, newReason);
        }

        return changed;
    }

    /// <summary>Marks the current login attempt as failed, moving the account to needs the operator.</summary>
    /// <param name="reason">Why the attempt failed.</param>
    /// <returns><see langword="true"/> when the state changed.</returns>
    public bool MarkFailed(string reason)
    {
        bool changed = false;
        string? newReason = null;
        lock (_gate)
        {
            if (_state != LoginState.NeedsOperator)
            {
                _state = LoginState.NeedsOperator;
                _reason = reason;
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                changed = true;
                newReason = _reason;
            }
            else if (!string.IsNullOrWhiteSpace(reason))
            {
                _reason = reason;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(LoginState.NeedsOperator, newReason);
        }

        return changed;
    }

    /// <summary>
    /// Moves the account to needs the operator, for example when a challenge or second factor is shown
    /// and no person is present to complete it.
    /// </summary>
    /// <param name="reason">Why the operator is needed.</param>
    /// <returns><see langword="true"/> when the state changed.</returns>
    public bool MarkNeedsOperator(string reason)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_state != LoginState.NeedsOperator)
            {
                _state = LoginState.NeedsOperator;
                _reason = reason;
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                changed = true;
            }
            else if (!string.IsNullOrWhiteSpace(reason))
            {
                _reason = reason;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(LoginState.NeedsOperator, reason);
        }

        return changed;
    }

    /// <summary>
    /// Marks the session as ended by the provider. The next scheduled request may attempt one
    /// re-authentication with the configured credentials. A failed attempt moves the account to
    /// <see cref="LoginState.NeedsOperator"/>.
    /// </summary>
    /// <param name="reason">Why the session ended.</param>
    /// <returns><see langword="true"/> when an authenticated session was expired.</returns>
    public bool MarkSessionExpired(string reason)
    {
        List<(LoginState State, string? Reason)>? events = null;
        lock (_gate)
        {
            if (_state == LoginState.Authenticated)
            {
                events = [];
                _state = LoginState.SessionExpired;
                _reason = reason;
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                events.Add((LoginState.SessionExpired, _reason));
            }
            else if (_state == LoginState.SessionExpired)
            {
                _state = LoginState.NeedsOperator;
                _reason = reason;
                _lastTransitionUtc = DateTimeOffset.UtcNow;
                events = [(LoginState.NeedsOperator, _reason)];
            }
        }

        if (events is not null)
        {
            foreach ((LoginState state, string? note) in events)
            {
                StateChanged?.Invoke(state, note);
            }

            return true;
        }

        return false;
    }
}
