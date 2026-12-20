using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Protocols.Server;

namespace MailBridge.Protocols.Smtp;

/// <summary>The internal listener host that binds and accepts SMTP connections.</summary>
internal sealed class SmtpServerHost : ProtocolServer
{
    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;
    private readonly SmtpOptions _options;
    private readonly ITlsContextFactory _tlsFactory;
    private readonly Func<string, string, bool> _authenticate;
    private readonly Func<string, string, bool> _senderAllowed;
    private readonly bool _allowStartTls;
    private readonly bool _implicitTls;

    /// <summary>Initializes a new instance of the <see cref="SmtpServerHost"/> class.</summary>
    /// <param name="store">The metadata and queue store.</param>
    /// <param name="blobs">The payload store.</param>
    /// <param name="options">The SMTP listener options.</param>
    /// <param name="securityOptions">The security options that govern self signed certificate generation.</param>
    /// <param name="dataDirectory">The data directory under which a generated certificate is cached.</param>
    /// <param name="authenticate">The host supplied local credential check.</param>
    /// <param name="senderAllowed">The host supplied envelope sender check, called as (authenticatedAddress, envelopeSender).</param>
    /// <param name="tlsContextFactory">An optional TLS factory, mainly for tests.</param>
    /// <param name="implicitTls">Whether accepted connections are wrapped in TLS immediately.</param>
    /// <param name="allowStartTls">Whether a plaintext listener offers STARTTLS.</param>
    public SmtpServerHost(
        IMailStore store,
        IBlobStore blobs,
        SmtpOptions options,
        SecurityOptions securityOptions,
        string dataDirectory,
        Func<string, string, bool> authenticate,
        Func<string, string, bool> senderAllowed,
        ITlsContextFactory? tlsContextFactory = null,
        bool implicitTls = false,
        bool allowStartTls = true)
        : base(
            options,
            "SMTP",
            tlsContextFactory ?? new TlsContextFactory(dataDirectory, options, securityOptions),
            implicitTls)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(securityOptions);
        ArgumentNullException.ThrowIfNull(authenticate);
        ArgumentNullException.ThrowIfNull(senderAllowed);
        _store = store;
        _blobs = blobs;
        _options = options;
        _tlsFactory = TlsContextFactory;
        _authenticate = authenticate;
        _senderAllowed = senderAllowed;
        _implicitTls = implicitTls;
        _allowStartTls = allowStartTls;
    }

    /// <summary>Runs one accepted SMTP session.</summary>
    /// <param name="connection">The protocol connection.</param>
    /// <param name="cancellationToken">Canceled when the session or server stops.</param>
    /// <returns>A task that completes when the session ends.</returns>
    protected override Task HandleConnectionAsync(ProtocolConnection connection, CancellationToken cancellationToken)
    {
        SmtpSession session = new(
            _store,
            _blobs,
            _options,
            connection,
            _tlsFactory,
            _authenticate,
            _senderAllowed,
            _allowStartTls,
            _implicitTls);
        return session.RunAsync(cancellationToken);
    }
}
