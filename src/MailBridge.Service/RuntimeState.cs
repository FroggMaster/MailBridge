using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;

namespace MailBridge.Service;

/// <summary>
/// Everything the running service shares: the store, the payload store, the provider transports and the
/// runtime state of the accounts.
/// </summary>
public sealed class RuntimeState : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, IProviderTransport> _transports = [];
    private readonly Dictionary<string, Func<Account, IProviderTransport>> _factories = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Func<ValueTask>> _shutdown = [];
    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;

    /// <summary>Creates the state.</summary>
    /// <param name="store">The metadata store.</param>
    /// <param name="blobs">The payload store.</param>
    /// <param name="startedUtc">When the service started.</param>
    public RuntimeState(IMailStore store, IBlobStore blobs, DateTimeOffset startedUtc)
    {
        _store = store;
        _blobs = blobs;
        StartedUtc = startedUtc;
    }

    /// <summary>When the service started.</summary>
    public DateTimeOffset StartedUtc { get; }

    /// <summary>The store.</summary>
    public IMailStore Store => _store;

    /// <summary>The payload store.</summary>
    public IBlobStore Blobs => _blobs;

    /// <summary>Registers the way a provider's transport is obtained for an account.</summary>
    /// <param name="providerId">The provider identifier, for example <c>mailcom</c>.</param>
    /// <param name="create">Creates or returns the transport for an account.</param>
    public void RegisterFactory(string providerId, Func<Account, IProviderTransport> create)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(create);
        lock (_gate)
        {
            _factories[providerId] = create;
        }
    }

    /// <summary>Registers an asynchronous cleanup that runs when the service stops.</summary>
    /// <param name="shutdown">The cleanup, for example closing every browser session.</param>
    public void RegisterShutdown(Func<ValueTask> shutdown)
    {
        ArgumentNullException.ThrowIfNull(shutdown);
        lock (_gate)
        {
            _shutdown.Add(shutdown);
        }
    }

    /// <summary>Returns the transport for an account, creating or registering it on first use.</summary>
    /// <param name="account">The account.</param>
    /// <returns>The transport, or null when no provider serves the account.</returns>
    public IProviderTransport? GetTransport(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);

        lock (_gate)
        {
            if (_transports.TryGetValue(account.Id, out IProviderTransport? existing))
            {
                return existing;
            }

            if (!_factories.TryGetValue(account.ProviderId, out Func<Account, IProviderTransport>? create))
            {
                return null;
            }

            IProviderTransport transport = create(account);
            _transports[account.Id] = transport;
            return transport;
        }
    }

    /// <summary>Runs the registered cleanups in reverse order. Failures are logged, never thrown.</summary>
    /// <returns>A task that completes when every cleanup has run.</returns>
    public async ValueTask DisposeAsync()
    {
        Func<ValueTask>[] shutdown;
        lock (_gate)
        {
            shutdown = [.. _shutdown];
            _shutdown.Clear();
        }

        for (int i = shutdown.Length - 1; i >= 0; i--)
        {
            try
            {
                await shutdown[i]().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Core.Logging.MailBridgeLog.Warn("Init", "A shutdown cleanup failed: " + ex.Message);
            }
        }
    }
}
