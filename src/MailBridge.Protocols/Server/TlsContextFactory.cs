using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;

namespace MailBridge.Protocols.Server;

/// <summary>Wraps an accepted stream in server side TLS and returns the authenticated stream.</summary>
internal interface ITlsContextFactory
{
    /// <summary>Performs the server side TLS handshake over the stream.</summary>
    /// <param name="stream">The accepted network stream.</param>
    /// <param name="cancellationToken">Cancels the handshake.</param>
    /// <returns>The authenticated TLS stream.</returns>
    Task<SslStream> AuthenticateAsServerAsync(Stream stream, CancellationToken cancellationToken);
}

/// <summary>
/// Loads or generates the TLS certificate used by the protocol listeners. A configured PEM file is preferred;
/// when no file is configured and self signed generation is enabled, a certificate for <c>localhost</c> and
/// <c>127.0.0.1</c> is generated once and cached under the data directory so it is stable across restarts.
/// </summary>
internal sealed class TlsContextFactory : ITlsContextFactory
{
    private const string CertificateSubjectName = "CN=MailBridge";
    private const string RelativeCertificatePath = "certs/mailbridge-self-signed.pem";
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> GenerationLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _dataDirectory;
    private readonly ListenerOptions _listenerOptions;
    private readonly SecurityOptions _securityOptions;
    private readonly SemaphoreSlim _certificateGate = new(1, 1);
    private X509Certificate2? _certificate;

    /// <summary>Initializes a new instance of the <see cref="TlsContextFactory"/> class.</summary>
    /// <param name="dataDirectory">The data directory under which a generated certificate is cached.</param>
    /// <param name="listenerOptions">The listener options that may name a certificate file.</param>
    /// <param name="securityOptions">The security options that decide whether a self signed certificate may be generated.</param>
    public TlsContextFactory(string dataDirectory, ListenerOptions listenerOptions, SecurityOptions securityOptions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(listenerOptions);
        ArgumentNullException.ThrowIfNull(securityOptions);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _listenerOptions = listenerOptions;
        _securityOptions = securityOptions;
    }

    /// <summary>Loads or generates the certificate, caching it for the lifetime of the factory.</summary>
    /// <param name="cancellationToken">Cancels waiting for the certificate.</param>
    /// <returns>The certificate with its private key.</returns>
    public async Task<X509Certificate2> GetCertificateAsync(CancellationToken cancellationToken)
    {
        if (_certificate is not null)
        {
            return _certificate;
        }

        await _certificateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_certificate is not null)
            {
                return _certificate;
            }

            _certificate = await LoadOrGenerateAsync(cancellationToken).ConfigureAwait(false);
            return _certificate;
        }
        finally
        {
            _certificateGate.Release();
        }
    }

    /// <summary>Performs the server side TLS handshake using the configured or generated certificate.</summary>
    /// <param name="stream">The accepted network stream.</param>
    /// <param name="cancellationToken">Cancels the handshake.</param>
    /// <returns>The authenticated TLS stream.</returns>
    public async Task<SslStream> AuthenticateAsServerAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        X509Certificate2 certificate = await GetCertificateAsync(cancellationToken).ConfigureAwait(false);
        SslStream sslStream = new(stream, leaveInnerStreamOpen: false);
        SslServerAuthenticationOptions options = new()
        {
            ServerCertificate = certificate,
            ClientCertificateRequired = false,
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        };

        try
        {
            await sslStream.AuthenticateAsServerAsync(options, cancellationToken).ConfigureAwait(false);
            return sslStream;
        }
        catch
        {
            await sslStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<X509Certificate2> LoadOrGenerateAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_listenerOptions.CertificatePath))
        {
            return LoadConfiguredCertificate(_listenerOptions.CertificatePath);
        }

        if (!_securityOptions.GenerateSelfSignedCertificate)
        {
            throw new InvalidOperationException(
                "No TLS certificate is configured and self signed certificate generation is disabled.");
        }

        string certificatePath = Path.Combine(_dataDirectory, RelativeCertificatePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(certificatePath))
        {
            try
            {
                return LoadCertificateFromPem(certificatePath, password: null);
            }
            catch (CryptographicException ex)
            {
                MailBridgeLog.Warn("Tls", "Cached self signed certificate could not be loaded, regenerating: " + ex.Message);
            }
        }

        SemaphoreSlim generationLock = GenerationLocks.GetOrAdd(certificatePath, static _ => new SemaphoreSlim(1, 1));
        await generationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(certificatePath))
            {
                try
                {
                    return LoadCertificateFromPem(certificatePath, password: null);
                }
                catch (CryptographicException ex)
                {
                    MailBridgeLog.Warn("Tls", "Cached self signed certificate could not be loaded, regenerating: " + ex.Message);
                }
            }

            return await GenerateSelfSignedAsync(certificatePath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            generationLock.Release();
        }
    }

    private X509Certificate2 LoadConfiguredCertificate(string certificatePath)
    {
        string? password = null;
        if (!string.IsNullOrWhiteSpace(_listenerOptions.CertificatePasswordEnvironmentVariable))
        {
            password = Environment.GetEnvironmentVariable(_listenerOptions.CertificatePasswordEnvironmentVariable);
            if (password is null)
            {
                throw new InvalidOperationException(
                    "The certificate password environment variable '"
                    + _listenerOptions.CertificatePasswordEnvironmentVariable
                    + "' is not set.");
            }
        }

        return LoadCertificateFromPem(certificatePath, password);
    }

    private static X509Certificate2 LoadCertificateFromPem(string certificatePath, string? password)
    {
        if (!File.Exists(certificatePath))
        {
            throw new FileNotFoundException("The configured TLS certificate file was not found.", certificatePath);
        }

        X509Certificate2 certificate = password is null
            ? X509Certificate2.CreateFromPemFile(certificatePath)
            : X509Certificate2.CreateFromEncryptedPemFile(certificatePath, password);
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException("The TLS certificate file does not contain a private key.");
        }

        return ReloadExportable(certificate);
    }

    private static X509Certificate2 ReloadExportable(X509Certificate2 certificate)
    {
        try
        {
            byte[] pkcs12 = certificate.Export(X509ContentType.Pkcs12);
            return X509CertificateLoader.LoadPkcs12(pkcs12, password: null, X509KeyStorageFlags.Exportable);
        }
        finally
        {
            certificate.Dispose();
        }
    }

    private static async Task<X509Certificate2> GenerateSelfSignedAsync(string certificatePath, CancellationToken cancellationToken)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new(
            CertificateSubjectName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(new OidCollection { new(ServerAuthenticationOid) }, false));

        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 generated = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));

        string directory = Path.GetDirectoryName(certificatePath)
            ?? throw new InvalidOperationException("The self signed certificate path has no parent directory.");
        Directory.CreateDirectory(directory);

        string pem = generated.ExportCertificatePem()
            + "\n"
            + rsa.ExportPkcs8PrivateKeyPem()
            + "\n";
        string temporaryPath = certificatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, pem, cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temporaryPath, certificatePath, overwrite: true);
        MailBridgeLog.Info("Tls", "Generated a self signed certificate for localhost and 127.0.0.1.");

        return LoadCertificateFromPem(certificatePath, password: null);
    }
}
