using System.Globalization;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Protocols.Imap;
using MailBridge.Protocols.Server;

namespace MailBridge.Protocols;

/// <summary>
/// The public IMAP listener entry point. It starts and stops the embedded IMAP server and serves folders and
/// messages from <see cref="IMailStore"/> and message bytes from <see cref="IBlobStore"/>.
/// </summary>
public sealed class ImapServer : IProtocolListener, IDisposable
{
    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;
    private readonly ImapOptions _options;
    private readonly Func<string, string, bool> _authenticate;
    private readonly string _dataDirectory;
    private readonly SecurityOptions _securityOptions;
    private readonly ITlsContextFactory? _tlsContextFactory;
    private readonly bool _implicitTls;
    private readonly bool _allowStartTls;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private ImapServerHost? _host;

    /// <summary>Initializes a new instance of the <see cref="ImapServer"/> class.</summary>
    /// <param name="store">The metadata store used for folders, messages and flag updates.</param>
    /// <param name="blobs">The payload store used to read and write message bytes by content hash.</param>
    /// <param name="options">The IMAP listener options.</param>
    /// <param name="authenticate">The host supplied local credential check.</param>
    /// <param name="securityOptions">The security options. Null uses the default security options.</param>
    /// <param name="dataDirectory">The data directory for a cached self signed certificate. Null resolves the platform default.</param>
    /// <param name="implicitTls">Whether accepted connections are wrapped in TLS immediately.</param>
    /// <param name="allowStartTls">Whether a plaintext listener offers STARTTLS.</param>
    public ImapServer(
        IMailStore store,
        IBlobStore blobs,
        ImapOptions options,
        Func<string, string, bool> authenticate,
        SecurityOptions? securityOptions = null,
        string? dataDirectory = null,
        bool implicitTls = true,
        bool allowStartTls = false)
        : this(
            store,
            blobs,
            options,
            authenticate,
            dataDirectory ?? MailBridgePaths.ResolveDataDirectory([]),
            securityOptions ?? new SecurityOptions(),
            null,
            implicitTls,
            allowStartTls)
    {
    }

    private ImapServer(
        IMailStore store,
        IBlobStore blobs,
        ImapOptions options,
        Func<string, string, bool> authenticate,
        string resolvedDataDirectory,
        SecurityOptions resolvedSecurityOptions,
        ITlsContextFactory? resolvedTlsContextFactory,
        bool implicitTls,
        bool allowStartTls)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authenticate);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedDataDirectory);
        _store = store;
        _blobs = blobs;
        _options = options;
        _authenticate = authenticate;
        _dataDirectory = resolvedDataDirectory;
        _securityOptions = resolvedSecurityOptions;
        _tlsContextFactory = resolvedTlsContextFactory;
        _implicitTls = implicitTls;
        _allowStartTls = allowStartTls;
    }

    /// <summary>The protocol name, always <c>IMAP</c>.</summary>
    public string Protocol => "IMAP";

    /// <summary>The bound endpoint as <c>host:port</c>.</summary>
    public string Endpoint
    {
        get
        {
            string address = string.IsNullOrWhiteSpace(_options.BindAddress) ? "127.0.0.1" : _options.BindAddress.Trim();
            ImapServerHost? host = Volatile.Read(ref _host);
            int port = host?.BoundPort ?? _options.Port;
            return address + ":" + port.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Whether the listener is currently running.</summary>
    public bool IsRunning => Volatile.Read(ref _host) is not null;

    /// <summary>Starts the listener and waits until the socket is bound.</summary>
    /// <param name="cancellationToken">Cancels starting the listener.</param>
    /// <returns>A task that completes once the listener is accepting connections or is disabled.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_options.Enabled || _host is not null)
            {
                return;
            }

            ImapServerHost host = new(
                _store,
                _blobs,
                _options,
                _securityOptions,
                _dataDirectory,
                _authenticate,
                _tlsContextFactory,
                _implicitTls,
                _allowStartTls);
            try
            {
                await host.StartAsync(cancellationToken).ConfigureAwait(false);
                await host.WaitForStartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                host.Dispose();
                throw;
            }

            _host = host;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Stops the listener, drains open connections and closes any that remain.</summary>
    /// <param name="cancellationToken">Cancels waiting for the drain.</param>
    /// <returns>A task that completes when the listener has stopped.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ImapServerHost? host = _host;
            if (host is null)
            {
                return;
            }

            _host = null;
            try
            {
                await host.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                host.Dispose();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Releases the listener's lifecycle synchronization resources.</summary>
    public void Dispose()
    {
        ImapServerHost? host = Interlocked.Exchange(ref _host, null);
        host?.Dispose();
        _lifecycleGate.Dispose();
    }
}
