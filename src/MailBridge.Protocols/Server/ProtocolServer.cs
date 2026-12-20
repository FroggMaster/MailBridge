using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using Microsoft.Extensions.Hosting;

namespace MailBridge.Protocols.Server;

/// <summary>
/// The base class for a TCP protocol listener hosted as a background service. It owns the accept loop, the
/// connection limit, the idle timeout supplied to each connection, optional implicit TLS and a graceful shutdown
/// that stops accepting, drains the open connections and then closes them.
/// </summary>
internal abstract class ProtocolServer : BackgroundService
{
    private const int DefaultMaxConnections = 20;
    private const int DefaultIdleTimeoutSeconds = 300;
    private static readonly TimeSpan DrainGracePeriod = TimeSpan.FromSeconds(5);

    private readonly ListenerOptions _options;
    private readonly string _protocolName;
    private readonly ITlsContextFactory _tlsContextFactory;
    private readonly bool _implicitTls;
    private readonly SemaphoreSlim _connectionSlots;
    private readonly ConcurrentDictionary<Guid, Task> _connections = new();
    private readonly ConcurrentDictionary<Guid, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _connectionCancellations = new();
    private readonly CancellationTokenSource _acceptCancellation = new();
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpListener? _listener;
    private int _boundPort;

    /// <summary>Initializes a new instance of the <see cref="ProtocolServer"/> class.</summary>
    /// <param name="options">The listener options.</param>
    /// <param name="protocolName">The protocol name, for example <c>IMAP</c> or <c>SMTP</c>.</param>
    /// <param name="tlsContextFactory">The factory that wraps accepted streams in TLS.</param>
    /// <param name="implicitTls">Whether accepted connections are wrapped in TLS immediately.</param>
    protected ProtocolServer(
        ListenerOptions options,
        string protocolName,
        ITlsContextFactory tlsContextFactory,
        bool implicitTls)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(protocolName);
        ArgumentNullException.ThrowIfNull(tlsContextFactory);
        _options = options;
        _protocolName = protocolName;
        _tlsContextFactory = tlsContextFactory;
        _implicitTls = implicitTls;
        _connectionSlots = new SemaphoreSlim(options.MaxConnections > 0 ? options.MaxConnections : DefaultMaxConnections);
    }

    /// <summary>The port the listener is bound to, valid after the listener has started.</summary>
    public int BoundPort => Volatile.Read(ref _boundPort);

    /// <summary>The name the listener logs under.</summary>
    protected string ProtocolName => _protocolName;

    /// <summary>Whether accepted connections use implicit TLS.</summary>
    protected bool ImplicitTls => _implicitTls;

    /// <summary>The TLS factory shared with sessions that support an in-band TLS upgrade.</summary>
    protected ITlsContextFactory TlsContextFactory => _tlsContextFactory;

    /// <summary>Waits until the listener has bound its socket.</summary>
    /// <param name="cancellationToken">Cancels waiting.</param>
    /// <returns>A task that completes once the listener is accepting connections.</returns>
    public Task WaitForStartAsync(CancellationToken cancellationToken)
    {
        return _started.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Handles one accepted, optionally TLS wrapped connection.</summary>
    /// <param name="connection">The protocol connection.</param>
    /// <param name="cancellationToken">Canceled when the connection or server is shutting down.</param>
    /// <returns>A task that completes when the session ends.</returns>
    protected abstract Task HandleConnectionAsync(ProtocolConnection connection, CancellationToken cancellationToken);

    /// <summary>Stops accepting, drains the open connections and then closes any that remain.</summary>
    /// <param name="cancellationToken">Cancels the drain.</param>
    /// <returns>A task that completes when the listener has stopped.</returns>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        MailBridgeLog.Info(_protocolName, "Listener stopping.");
        try
        {
            _acceptCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        TcpListener? listener = _listener;
        if (listener is not null)
        {
            try
            {
                listener.Stop();
            }
            catch (SocketException)
            {
            }
        }

        Task[] active = _connections.Values.ToArray();
        if (active.Length > 0)
        {
            Task all = Task.WhenAll(active);
            try
            {
                await all.WaitAsync(DrainGracePeriod, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                await AbortConnectionsAsync(all).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await AbortConnectionsAsync(all).ConfigureAwait(false);
            }
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the accept loop until the listener is stopped.</summary>
    /// <param name="stoppingToken">Canceled when the host stops the service.</param>
    /// <returns>A task that completes when the accept loop ends.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TcpListener? listener = null;
        try
        {
            IPAddress address = ResolveBindAddress(_options.BindAddress);
            listener = new TcpListener(address, _options.Port);
            listener.Start();
            _listener = listener;
            Volatile.Write(ref _boundPort, ((IPEndPoint)listener.LocalEndpoint).Port);
            _started.TrySetResult(true);

            Dictionary<string, object?> startProperties = new(StringComparer.Ordinal)
            {
                ["address"] = address.ToString(),
                ["port"] = BoundPort,
                ["tls"] = _implicitTls ? "implicit" : "plaintext",
            };
            MailBridgeLog.Info(_protocolName, "Listener started.", startProperties);

            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _acceptCancellation.Token);
            while (!linked.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (linked.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    Dictionary<string, object?> errorProperties = new(StringComparer.Ordinal)
                    {
                        ["error"] = ex.SocketErrorCode.ToString(),
                    };
                    MailBridgeLog.Warn(_protocolName, "Accept failed.", errorProperties);
                    continue;
                }

                if (!_connectionSlots.Wait(0))
                {
                    MailBridgeLog.Warn(_protocolName, "Connection limit reached; refusing a new connection.");
                    client.Dispose();
                    continue;
                }

                Guid id = Guid.NewGuid();
                CancellationTokenSource connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    stoppingToken,
                    _shutdownCancellation.Token);
                _connectionCancellations[id] = connectionCancellation;
                _clients[id] = client;
                Task connectionTask = RunConnectionAsync(id, client, connectionCancellation);
                _connections[id] = connectionTask;
            }
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException)
        {
            _started.TrySetException(ex);
            MailBridgeLog.Error(_protocolName, "Listener failed to start: " + ex.Message);
            throw;
        }
        finally
        {
            listener?.Stop();
            _listener = null;
            if (!_started.Task.IsCompleted)
            {
                _started.TrySetCanceled();
            }
        }
    }

    /// <summary>Releases the listener's synchronization resources when the service is disposed.</summary>
    public override void Dispose()
    {
        _acceptCancellation.Dispose();
        _shutdownCancellation.Dispose();
        _connectionSlots.Dispose();
        base.Dispose();
    }

    private async Task AbortConnectionsAsync(Task all)
    {
        try
        {
            _shutdownCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (TcpClient client in _clients.Values)
        {
            try
            {
                client.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        try
        {
            await all.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            MailBridgeLog.Warn(_protocolName, "Some connections did not close within the shutdown grace period.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunConnectionAsync(Guid id, TcpClient client, CancellationTokenSource cancellation)
    {
        ProtocolConnection? connection = null;
        try
        {
            client.NoDelay = true;
            NetworkStream network = client.GetStream();
            Stream stream = network;
            bool encrypted = _implicitTls;
            if (_implicitTls)
            {
                stream = await _tlsContextFactory.AuthenticateAsServerAsync(network, cancellation.Token).ConfigureAwait(false);
                encrypted = true;
            }

            int idleSeconds = _options.IdleTimeoutSeconds > 0 ? _options.IdleTimeoutSeconds : DefaultIdleTimeoutSeconds;
            connection = new ProtocolConnection(
                stream,
                TimeSpan.FromSeconds(idleSeconds),
                client.Client.RemoteEndPoint,
                encrypted);
            await HandleConnectionAsync(connection, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException ex)
        {
            MailBridgeLog.Debug(_protocolName, "Connection closed with an I/O error: " + ex.Message);
        }
        catch (SocketException ex)
        {
            MailBridgeLog.Debug(_protocolName, "Connection closed with a socket error: " + ex.SocketErrorCode.ToString());
        }
        catch (AuthenticationException ex)
        {
            MailBridgeLog.Warn(_protocolName, "TLS handshake failed: " + ex.Message);
        }
        catch (ObjectDisposedException)
        {
        }
#pragma warning disable CA1031 // A defect in one connection must not take down the listener or the shared process.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            MailBridgeLog.Error(_protocolName, "Connection handler failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            client.Dispose();
            _clients.TryRemove(id, out _);
            _connectionCancellations.TryRemove(id, out _);
            _connections.TryRemove(id, out _);
            cancellation.Dispose();
            _connectionSlots.Release();
        }
    }

    private static IPAddress ResolveBindAddress(string bindAddress)
    {
        string trimmed = bindAddress?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        if (IPAddress.TryParse(trimmed, out IPAddress? parsed))
        {
            return parsed;
        }

        throw new ArgumentException("The listener bind address '" + trimmed + "' is not an IP address or localhost.");
    }
}
