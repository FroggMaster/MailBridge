using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Protocols.Server;

namespace MailBridge.Protocols.Imap;

/// <summary>The internal listener host that binds and accepts IMAP connections.</summary>
internal sealed class ImapServerHost : ProtocolServer
{
    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;
    private readonly ImapOptions _options;
    private readonly ITlsContextFactory _tlsFactory;
    private readonly ImapSubscriptions _subscriptions = new();
    private readonly Func<string, string, bool> _authenticate;
    private readonly bool _allowStartTls;
    private readonly bool _implicitTls;

    /// <summary>Initializes a new instance of the <see cref="ImapServerHost"/> class.</summary>
    /// <param name="store">The metadata store.</param>
    /// <param name="blobs">The payload store.</param>
    /// <param name="options">The IMAP listener options.</param>
    /// <param name="securityOptions">The security options that govern self signed certificate generation.</param>
    /// <param name="dataDirectory">The data directory under which a generated certificate is cached.</param>
    /// <param name="authenticate">The host supplied local credential check.</param>
    /// <param name="tlsContextFactory">An optional TLS factory, mainly for tests.</param>
    /// <param name="implicitTls">Whether accepted connections are wrapped in TLS immediately.</param>
    /// <param name="allowStartTls">Whether a plaintext listener offers STARTTLS.</param>
    public ImapServerHost(
        IMailStore store,
        IBlobStore blobs,
        ImapOptions options,
        SecurityOptions securityOptions,
        string dataDirectory,
        Func<string, string, bool> authenticate,
        ITlsContextFactory? tlsContextFactory = null,
        bool implicitTls = true,
        bool allowStartTls = false)
        : base(
            options,
            "IMAP",
            tlsContextFactory ?? new TlsContextFactory(dataDirectory, options, securityOptions),
            implicitTls)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(securityOptions);
        ArgumentNullException.ThrowIfNull(authenticate);
        _store = store;
        _blobs = blobs;
        _options = options;
        _tlsFactory = TlsContextFactory;
        _authenticate = authenticate;
        _implicitTls = implicitTls;
        _allowStartTls = allowStartTls;
    }

    /// <summary>Runs one accepted IMAP session.</summary>
    /// <param name="connection">The protocol connection.</param>
    /// <param name="cancellationToken">Canceled when the session or server stops.</param>
    /// <returns>A task that completes when the session ends.</returns>
    protected override Task HandleConnectionAsync(ProtocolConnection connection, CancellationToken cancellationToken)
    {
        ImapSession session = new(
            _store,
            _blobs,
            _options,
            connection,
            _subscriptions,
            _tlsFactory,
            _authenticate,
            _allowStartTls,
            _implicitTls);
        return session.RunAsync(cancellationToken);
    }
}
