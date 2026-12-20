using System.Net.Http;
using MailBridge.Browser;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;

namespace MailBridge.Providers.MailCom;

/// <summary>
/// Registers the mail.com provider and returns its web transport. The factory owns the browser session
/// factory and the transport so that shutting the factory down closes every browser cleanly.
/// </summary>
public sealed class MailComProviderFactory : IAsyncDisposable
{
    /// <summary>The provider identifier used by the application registry.</summary>
    public const string ProviderId = "mailcom";

    /// <summary>Initializes the mail.com provider factory.</summary>
    /// <param name="options">The application options.</param>
    /// <param name="httpClient">An optional HTTP client for provider data requests.</param>
    public MailComProviderFactory(MailBridgeOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        BrowserSessions = new BrowserSessionFactory(options.Browser);
        Transport = new MailComProviderTransport(options, BrowserSessions, httpClient);
    }

    /// <summary>Gets the browser session factory shared by this provider instance.</summary>
    public BrowserSessionFactory BrowserSessions { get; }

    /// <summary>Gets the mail.com web transport.</summary>
    public MailComProviderTransport Transport { get; }

    /// <summary>Gets the provider identifiers this factory registers.</summary>
    public IReadOnlyList<string> RegisteredProviders { get; } = [ProviderId];

    /// <summary>Registers an account's mail.com address for the login form.</summary>
    /// <param name="accountId">The account identifier.</param>
    /// <param name="emailAddress">The account's mail.com address.</param>
    public void RegisterAccount(Guid accountId, string emailAddress)
    {
        Transport.RegisterAccount(accountId, emailAddress);
    }

    /// <summary>
    /// Registers the provider for an account and returns its transport, ready for use.
    /// </summary>
    /// <param name="accountId">The account identifier.</param>
    /// <param name="emailAddress">The account's mail.com address.</param>
    /// <returns>The mail.com web transport.</returns>
    public IProviderTransport GetTransport(Guid accountId, string emailAddress)
    {
        RegisterAccount(accountId, emailAddress);
        return Transport;
    }

    /// <summary>Closes every browser session owned by this provider instance.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes when every browser has been closed.</returns>
    public Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        return BrowserSessions.ShutdownAllAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await BrowserSessions.DisposeAsync().ConfigureAwait(false);
        Transport.Dispose();
    }
}
