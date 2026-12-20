using System.Text.Json;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;

namespace MailBridge.Providers.MailCom;

/// <summary>
/// Creates the mail.com web transport for an account through <see cref="IProviderTransportFactory"/>.
/// The parameterless constructor resolves its configuration lazily from the host's <c>appsettings.json</c>
/// when one is present and falls back to the built in defaults. One transport is kept per account, and all
/// transports share one browser session factory so that <see cref="BrowserOptions.MaxConcurrentBrowsers"/>
/// applies across accounts.
/// </summary>
public sealed class MailComTransportFactory : IProviderTransportFactory, IAsyncDisposable
{
    private static readonly JsonSerializerOptions _configurationJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Lazy<MailBridgeOptions> _options;
    private readonly Lazy<Browser.BrowserSessionFactory> _browserSessions;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, MailComProviderTransport> _transportsByAccount = [];
    private readonly List<MailComProviderTransport> _transports = [];
    private readonly HttpClient? _httpClient;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance that resolves its configuration lazily from the host's
    /// <c>appsettings.json</c>, or from the built in defaults when no configuration file is found.
    /// </summary>
    public MailComTransportFactory()
        : this(LoadLazyOptions, httpClient: null)
    {
    }

    /// <summary>Initializes a new instance with the supplied application options.</summary>
    /// <param name="options">The application options; the synchronisation and browser sections configure the transport.</param>
    /// <param name="httpClient">An optional HTTP client shared by the created transports. When omitted each transport owns its client.</param>
    public MailComTransportFactory(MailBridgeOptions options, HttpClient? httpClient = null)
        : this(CreateOptionsProvider(options), httpClient)
    {
    }

    /// <summary>
    /// Initializes a new instance with a lazily evaluated options provider, so that configuration is
    /// resolved only when the first transport is created.
    /// </summary>
    /// <param name="optionsProvider">Returns the application options.</param>
    /// <param name="httpClient">An optional HTTP client shared by the created transports. When omitted each transport owns its client.</param>
    public MailComTransportFactory(Func<MailBridgeOptions> optionsProvider, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(optionsProvider);
        _options = new Lazy<MailBridgeOptions>(() => optionsProvider() ?? throw new InvalidOperationException("The mail.com options provider returned null."));
        _browserSessions = new Lazy<Browser.BrowserSessionFactory>(() => new Browser.BrowserSessionFactory(_options.Value.Browser), LazyThreadSafetyMode.ExecutionAndPublication);
        _httpClient = httpClient;
    }

    /// <inheritdoc />
    public string ProviderId => MailComProviderFactory.ProviderId;

    /// <summary>Gets the browser session factory shared by every account transport this factory creates.</summary>
    public Browser.BrowserSessionFactory BrowserSessions => _browserSessions.Value;

    /// <summary>Gets the application options the factory resolved, loading them lazily on first access.</summary>
    public MailBridgeOptions Options => _options.Value;

    /// <inheritdoc />
    public IProviderTransport Create(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_transportsByAccount.TryGetValue(account.Id, out MailComProviderTransport? existing))
            {
                if (!string.IsNullOrWhiteSpace(account.Address))
                {
                    existing.RegisterAccount(account.Id, account.Address);
                }

                return existing;
            }

            MailComProviderTransport transport = new(_options.Value, _browserSessions.Value, _httpClient);
            if (!string.IsNullOrWhiteSpace(account.Address))
            {
                transport.RegisterAccount(account.Id, account.Address);
            }

            _transportsByAccount[account.Id] = transport;
            _transports.Add(transport);
            return transport;
        }
    }

    /// <summary>Closes every browser session owned by the shared browser factory, when one was created.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes when every browser has been closed.</returns>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (_browserSessions.IsValueCreated)
        {
            await _browserSessions.Value.ShutdownAllAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_browserSessions.IsValueCreated)
        {
            await _browserSessions.Value.DisposeAsync().ConfigureAwait(false);
        }

        MailComProviderTransport[] transports;
        lock (_gate)
        {
            transports = [.. _transports];
            _transports.Clear();
            _transportsByAccount.Clear();
        }

        foreach (MailComProviderTransport transport in transports)
        {
            transport.Dispose();
        }
    }

    private static Func<MailBridgeOptions> CreateOptionsProvider(MailBridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return () => options;
    }

    private static MailBridgeOptions LoadLazyOptions()
    {
        return LoadOptionsFromConfiguration() ?? CreateDefaultOptions();
    }

    private static MailBridgeOptions? LoadOptionsFromConfiguration()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"),
        ];

        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in candidates)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!visited.Add(fullPath) || !File.Exists(fullPath))
            {
                continue;
            }

            try
            {
                using FileStream stream = File.OpenRead(fullPath);
                using JsonDocument document = JsonDocument.Parse(stream);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty(MailBridgeOptions.SectionName, out JsonElement section)
                    || section.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                MailBridgeOptions? loaded = section.Deserialize<MailBridgeOptions>(_configurationJson);
                if (loaded is not null)
                {
                    EnsureProfileRoot(loaded);
                    return loaded;
                }
            }
            catch (IOException ex)
            {
                MailBridgeLog.Warn("MailCom", "The host configuration file could not be read for the mail.com transport factory: " + ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                MailBridgeLog.Warn("MailCom", "The host configuration file could not be read for the mail.com transport factory: " + ex.Message);
            }
            catch (JsonException ex)
            {
                MailBridgeLog.Warn("MailCom", "The host configuration file is not valid JSON for the mail.com transport factory: " + ex.Message);
            }
        }

        return null;
    }

    private static MailBridgeOptions CreateDefaultOptions()
    {
        MailBridgeOptions options = new();
        EnsureProfileRoot(options);
        return options;
    }

    private static void EnsureProfileRoot(MailBridgeOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Browser.ProfileRoot))
        {
            options.Browser.ProfileRoot = Path.Combine(MailBridgePaths.ResolveDataDirectory(Array.Empty<string>()), "profiles");
        }
    }
}
