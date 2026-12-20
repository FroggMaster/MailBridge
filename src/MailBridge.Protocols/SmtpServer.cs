using System.Globalization;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Protocols.Server;
using MailBridge.Protocols.Smtp;

namespace MailBridge.Protocols;

/// <summary>
/// The public SMTP submission listener entry point. It starts and stops the embedded SMTP server and queues
/// accepted messages through <see cref="IMailStore"/> after storing their bytes in <see cref="IBlobStore"/>.
/// </summary>
public sealed class SmtpServer : IProtocolListener, IDisposable
{
    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;
    private readonly SmtpOptions _options;
    private readonly Func<string, string, bool> _authenticate;
    private readonly Func<string, string, bool> _senderAllowed;
    private readonly string _dataDirectory;
    private readonly SecurityOptions _securityOptions;
    private readonly ITlsContextFactory? _tlsContextFactory;
    private readonly bool _implicitTls;
    private readonly bool _allowStartTls;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private SmtpServerHost? _host;

    /// <summary>Initializes a new instance of the <see cref="SmtpServer"/> class.</summary>
    /// <param name="store">The metadata and outgoing queue store.</param>
    /// <param name="blobs">The payload store used to persist accepted message bytes and their content hash.</param>
    /// <param name="options">The SMTP listener options.</param>
    /// <param name="authenticate">The host supplied local credential check.</param>
    /// <param name="senderAllowed">The host supplied check that an envelope sender belongs to the authenticated account, called as (authenticatedAddress, envelopeSender).</param>
    /// <param name="securityOptions">The security options. Null uses the default security options.</param>
    /// <param name="dataDirectory">The data directory for a cached self signed certificate. Null resolves the platform default.</param>
    /// <param name="implicitTls">Whether accepted connections are wrapped in TLS immediately.</param>
    /// <param name="allowStartTls">Whether a plaintext listener offers STARTTLS.</param>
    public SmtpServer(
        IMailStore store,
        IBlobStore blobs,
        SmtpOptions options,
        Func<string, string, bool> authenticate,
        Func<string, string, bool> senderAllowed,
        SecurityOptions? securityOptions = null,
        string? dataDirectory = null,
        bool implicitTls = false,
        bool allowStartTls = true)
        : this(
            store,
            blobs,
            options,
            authenticate,
            senderAllowed,
            dataDirectory ?? MailBridgePaths.ResolveDataDirectory([]),
            securityOptions ?? new SecurityOptions(),
            null,
            implicitTls,
            allowStartTls)
    {
    }

    private SmtpServer(
        IMailStore store,
        IBlobStore blobs,
        SmtpOptions options,
        Func<string, string, bool> authenticate,
        Func<string, string, bool> senderAllowed,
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
        ArgumentNullException.ThrowIfNull(senderAllowed);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedDataDirectory);
        _store = store;
        _blobs = blobs;
        _options = options;
        _authenticate = authenticate;
        _senderAllowed = senderAllowed;
        _dataDirectory = resolvedDataDirectory;
        _securityOptions = resolvedSecurityOptions;
        _tlsContextFactory = resolvedTlsContextFactory;
        _implicitTls = implicitTls;
        _allowStartTls = allowStartTls;
    }

    /// <summary>The protocol name, always <c>SMTP</c>.</summary>
    public string Protocol => "SMTP";

    /// <summary>The bound endpoint as <c>host:port</c>.</summary>
    public string Endpoint
    {
        get
        {
            string address = string.IsNullOrWhiteSpace(_options.BindAddress) ? "127.0.0.1" : _options.BindAddress.Trim();
            SmtpServerHost? host = Volatile.Read(ref _host);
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

            SmtpServerHost host = new(
                _store,
                _blobs,
                _options,
                _securityOptions,
                _dataDirectory,
                _authenticate,
                _senderAllowed,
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
            SmtpServerHost? host = _host;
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
        SmtpServerHost? host = Interlocked.Exchange(ref _host, null);
        host?.Dispose();
        _lifecycleGate.Dispose();
    }
}
