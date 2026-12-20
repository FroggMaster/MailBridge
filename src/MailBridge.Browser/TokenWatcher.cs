using System.Globalization;
using System.Text.Json;
using MailBridge.Core.Logging;
using Microsoft.Playwright;

namespace MailBridge.Browser;

/// <summary>
/// One bearer token the application obtained from the provider's OAuth bridge, together with its scope and
/// expiry. The token value is a credential and is never written to a log; <see cref="ToString"/> redacts it.
/// </summary>
/// <param name="Scope">The scope string returned by the provider.</param>
/// <param name="Token">The opaque access token. Treat as a credential.</param>
/// <param name="TokenType">The token type, normally <c>Bearer</c>.</param>
/// <param name="ExpiresAtUtc">When the token expires.</param>
/// <param name="ObservedAtUtc">When the token response was observed.</param>
public sealed record BrowserAccessToken(
    string Scope,
    string Token,
    string TokenType,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset ObservedAtUtc)
{
    /// <summary>Whether the token has expired at the given time.</summary>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns><see langword="true"/> when the token is at or past its expiry.</returns>
    public bool IsExpired(DateTimeOffset nowUtc)
    {
        return nowUtc >= ExpiresAtUtc;
    }

    /// <summary>Returns a description that omits the token value.</summary>
    /// <returns>A non-sensitive description.</returns>
    public override string ToString()
    {
        return "scope=" + Scope + ", type=" + TokenType + ", expires=" + ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Listens for the application's own responses to the provider's token endpoint and keeps the most recent
/// token per scope, with its expiry. The session reads tokens out of the application's traffic; it never
/// requests a token itself and never uses the provider's embedded client credentials.
/// </summary>
public sealed class TokenWatcher : IDisposable
{
    private const string TokenPathFragment = "/navigator/oauth2/token";
    private const double DefaultExpiresInSeconds = 7200;

    private readonly object _gate = new();
    private readonly Dictionary<string, BrowserAccessToken> _tokens = new(StringComparer.Ordinal);
    private readonly List<TokenWaiter> _waiters = [];
    private IBrowserContext? _context;
    private bool _disposed;

    /// <summary>Raised when a token for a scope is observed. The argument contains the token value.</summary>
    public event Action<BrowserAccessToken>? TokenObserved;

    /// <summary>Attaches the watcher to a browser context so every page's responses are observed.</summary>
    /// <param name="context">The context to observe.</param>
    public void Attach(IBrowserContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_context is not null)
            {
                throw new InvalidOperationException("The token watcher is already attached to a browser context.");
            }

            _context = context;
            context.Response += OnResponse;
        }
    }

    /// <summary>Returns the most recent token kept for a scope, without checking its expiry.</summary>
    /// <param name="scope">The scope, for example <c>mail_mailbox_r</c>.</param>
    /// <returns>The token, or <see langword="null"/> when none has been observed.</returns>
    public BrowserAccessToken? GetLatest(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        lock (_gate)
        {
            return _tokens.TryGetValue(scope, out BrowserAccessToken? token) ? token : null;
        }
    }

    /// <summary>Gets whether any token has been observed yet.</summary>
    public bool HasAnyToken
    {
        get
        {
            lock (_gate)
            {
                return _tokens.Count > 0;
            }
        }
    }

    /// <summary>Returns a snapshot of the most recent token kept for each scope.</summary>
    /// <returns>The tokens, ordered by scope.</returns>
    public IReadOnlyList<BrowserAccessToken> Snapshot()
    {
        lock (_gate)
        {
            return _tokens.Values.OrderBy(static item => item.Scope, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// Waits until a non-expired token for the given scope is available.
    /// </summary>
    /// <param name="scope">The scope, for example <c>mail_mailbox_r</c>.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The token.</returns>
    /// <exception cref="TimeoutException">No token for the scope arrived before <paramref name="timeout"/>.</exception>
    public async Task<BrowserAccessToken> WaitForTokenAsync(string scope, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        cancellationToken.ThrowIfCancellationRequested();

        TokenWaiter waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            BrowserAccessToken? current = FindCurrentLocked(scope);
            if (current is not null)
            {
                return current;
            }

            waiter = new TokenWaiter(scope);
            _waiters.Add(waiter);
        }

        using CancellationTokenSource timeoutSource = new();
        timeoutSource.CancelAfter(timeout);
        using CancellationTokenRegistration cancelRegistration = cancellationToken.Register(
            () => waiter.Completion.TrySetCanceled(cancellationToken));
        using CancellationTokenRegistration timeoutRegistration = timeoutSource.Token.Register(static state =>
        {
            ((TokenWaiter)state!).Completion.TrySetException(new TimeoutException("No token for the requested scope arrived before the timeout."));
        }, waiter);

        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        IBrowserContext? context;
        List<TokenWaiter> waiters;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            context = _context;
            _context = null;
            waiters = [.. _waiters];
            _waiters.Clear();
        }

        if (context is not null)
        {
            try
            {
                context.Response -= OnResponse;
            }
            catch (PlaywrightException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        foreach (TokenWaiter waiter in waiters)
        {
            waiter.Completion.TrySetException(new ObjectDisposedException(nameof(TokenWatcher), "The browser session closed before a token was observed."));
        }
    }

    private BrowserAccessToken? FindCurrentLocked(string scope)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_tokens.TryGetValue(scope, out BrowserAccessToken? token))
        {
            if (!token.IsExpired(now))
            {
                return token;
            }
        }

        return null;
    }

    private void OnResponse(object? sender, IResponse response)
    {
        try
        {
            string url = response.Url ?? string.Empty;
            if (!url.Contains(TokenPathFragment, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _ = CaptureTokenAsync(response);
        }
        catch (PlaywrightException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task CaptureTokenAsync(IResponse response)
    {
        try
        {
            if (response.Status != 200)
            {
                return;
            }

            byte[] body = await response.BodyAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (body.Length == 0)
            {
                return;
            }

            string? accessToken = null;
            string? scope = null;
            string tokenType = "Bearer";
            double expiresIn = DefaultExpiresInSeconds;

            using (JsonDocument document = JsonDocument.Parse(body))
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                if (root.TryGetProperty("access_token", out JsonElement tokenElement) && tokenElement.ValueKind == JsonValueKind.String)
                {
                    accessToken = tokenElement.GetString();
                }

                if (root.TryGetProperty("scope", out JsonElement scopeElement) && scopeElement.ValueKind == JsonValueKind.String)
                {
                    scope = scopeElement.GetString();
                }

                if (root.TryGetProperty("token_type", out JsonElement typeElement) && typeElement.ValueKind == JsonValueKind.String)
                {
                    tokenType = typeElement.GetString() ?? "Bearer";
                }

                if (root.TryGetProperty("expires_in", out JsonElement expiresElement))
                {
                    if (expiresElement.ValueKind == JsonValueKind.Number && expiresElement.TryGetDouble(out double numeric))
                    {
                        expiresIn = numeric;
                    }
                    else if (expiresElement.ValueKind == JsonValueKind.String
                        && double.TryParse(expiresElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        expiresIn = parsed;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(scope))
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            BrowserAccessToken token = new(
                scope,
                accessToken,
                string.IsNullOrWhiteSpace(tokenType) ? "Bearer" : tokenType,
                now.AddSeconds(expiresIn <= 0 ? DefaultExpiresInSeconds : expiresIn),
                now);

            List<TokenWaiter> satisfied = [];
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                string[] scopeParts = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                _tokens[scope] = token;
                foreach (string part in scopeParts)
                {
                    _tokens[part] = token;
                }

                for (int index = _waiters.Count - 1; index >= 0; index--)
                {
                    TokenWaiter waiter = _waiters[index];
                    if (string.Equals(waiter.Scope, scope, StringComparison.Ordinal)
                        || scopeParts.Contains(waiter.Scope, StringComparer.Ordinal))
                    {
                        _waiters.RemoveAt(index);
                        satisfied.Add(waiter);
                    }
                }
            }

            MailBridgeLog.Info("Browser", "Observed a bearer token from the application.", new Dictionary<string, object?>
            {
                ["scope"] = scope,
                ["expiresAtUtc"] = token.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture),
            });

            foreach (TokenWaiter waiter in satisfied)
            {
                waiter.Completion.TrySetResult(token);
            }

            TokenObserved?.Invoke(token);
        }
        catch (PlaywrightException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (JsonException)
        {
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class TokenWaiter
    {
        public TokenWaiter(string scope)
        {
            Scope = scope;
        }

        public string Scope { get; }

        public TaskCompletionSource<BrowserAccessToken> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
