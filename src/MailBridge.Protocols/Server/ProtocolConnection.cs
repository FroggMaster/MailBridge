using System.Text;

namespace MailBridge.Protocols.Server;

/// <summary>The exception raised when a protocol line exceeds the configured maximum length.</summary>
internal sealed class ProtocolLineTooLongException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ProtocolLineTooLongException"/> class.</summary>
    /// <param name="maximumLength">The maximum permitted line length in bytes.</param>
    public ProtocolLineTooLongException(int maximumLength)
        : base("The protocol line exceeded the maximum length of " + maximumLength.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes.")
    {
        MaximumLength = maximumLength;
    }

    /// <summary>The maximum permitted line length in bytes.</summary>
    public int MaximumLength { get; }
}

/// <summary>The exception raised when a literal exceeds the configured maximum length.</summary>
internal sealed class ProtocolLiteralTooLongException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ProtocolLiteralTooLongException"/> class.</summary>
    /// <param name="requestedLength">The requested literal length in bytes.</param>
    /// <param name="maximumLength">The maximum permitted literal length in bytes.</param>
    public ProtocolLiteralTooLongException(long requestedLength, long maximumLength)
        : base("The protocol literal of " + requestedLength.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " bytes exceeded the maximum of " + maximumLength.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes.")
    {
        RequestedLength = requestedLength;
        MaximumLength = maximumLength;
    }

    /// <summary>The requested literal length in bytes.</summary>
    public long RequestedLength { get; }

    /// <summary>The maximum permitted literal length in bytes.</summary>
    public long MaximumLength { get; }
}

/// <summary>
/// A buffered line oriented connection over a stream, shared by the IMAP and SMTP servers. Lines are limited in
/// length, literals are read as an exact counted byte block, and all reads honour the connection's idle timeout.
/// </summary>
internal sealed class ProtocolConnection : IAsyncDisposable
{
    private const int BufferSize = 8192;

    private readonly byte[] _buffer = new byte[BufferSize];
    private readonly TimeSpan _idleTimeout;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private Stream _stream;
    private int _start;
    private int _end;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="ProtocolConnection"/> class.</summary>
    /// <param name="stream">The connected stream, already wrapped in TLS when the listener uses implicit TLS.</param>
    /// <param name="idleTimeout">How long a single read may wait before the connection is treated as idle.</param>
    /// <param name="remoteEndPoint">The remote endpoint, for diagnostics.</param>
    /// <param name="isEncrypted">Whether the stream is already encrypted.</param>
    public ProtocolConnection(Stream stream, TimeSpan idleTimeout, System.Net.EndPoint? remoteEndPoint = null, bool isEncrypted = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _idleTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : TimeSpan.FromMinutes(5);
        RemoteEndPoint = remoteEndPoint;
        IsEncrypted = isEncrypted;
    }

    /// <summary>The remote endpoint of the connection, when known.</summary>
    public System.Net.EndPoint? RemoteEndPoint { get; }

    /// <summary>Whether the connection is currently encrypted.</summary>
    public bool IsEncrypted { get; private set; }

    /// <summary>Reads one line, without the terminating CRLF, or returns null when the peer closed the connection.</summary>
    /// <param name="maximumLength">The maximum permitted line length in bytes.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The decoded line, or null at end of stream.</returns>
    public async Task<string?> ReadLineAsync(int maximumLength, CancellationToken cancellationToken)
    {
        byte[]? bytes = await ReadLineBytesAsync(maximumLength, cancellationToken).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Reads one line as raw bytes, without the terminating CRLF, or returns null at end of stream.</summary>
    /// <param name="maximumLength">The maximum permitted line length in bytes.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The line bytes, or null at end of stream.</returns>
    public async Task<byte[]?> ReadLineBytesAsync(int maximumLength, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (maximumLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumLength), "The maximum line length must be positive.");
        }

        using MemoryStream line = new();
        bool overflowed = false;
        while (true)
        {
            if (_start == _end)
            {
                int read = await FillAsync(cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (overflowed)
                    {
                        throw new ProtocolLineTooLongException(maximumLength);
                    }

                    if (line.Length == 0)
                    {
                        return null;
                    }

                    return TrimCarriageReturn(line);
                }
            }

            int newlineIndex = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (newlineIndex >= 0)
            {
                int count = newlineIndex - _start;
                if (!overflowed)
                {
                    if (line.Length + count > maximumLength)
                    {
                        overflowed = true;
                        line.SetLength(0);
                    }
                    else
                    {
                        line.Write(_buffer, _start, count);
                    }
                }

                _start = newlineIndex + 1;
                if (_start == _end)
                {
                    _start = 0;
                    _end = 0;
                }

                if (overflowed)
                {
                    throw new ProtocolLineTooLongException(maximumLength);
                }

                return TrimCarriageReturn(line);
            }

            int remaining = _end - _start;
            if (!overflowed)
            {
                if (line.Length + remaining > maximumLength)
                {
                    overflowed = true;
                    line.SetLength(0);
                }
                else
                {
                    line.Write(_buffer, _start, remaining);
                }
            }

            _start = 0;
            _end = 0;
        }
    }

    /// <summary>Reads exactly the requested number of bytes from the connection.</summary>
    /// <param name="count">The number of bytes to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The exact byte block.</returns>
    public async Task<byte[]> ReadExactlyAsync(int count, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "The byte count cannot be negative.");
        }

        byte[] result = new byte[count];
        int written = 0;
        while (written < count)
        {
            if (_start < _end)
            {
                int available = Math.Min(_end - _start, count - written);
                Buffer.BlockCopy(_buffer, _start, result, written, available);
                _start += available;
                written += available;
                if (_start == _end)
                {
                    _start = 0;
                    _end = 0;
                }

                continue;
            }

            int read = await FillAsync(cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The peer closed the connection before the literal was complete.");
            }
        }

        return result;
    }

    /// <summary>Acquires exclusive ownership of the write side of the connection.</summary>
    /// <param name="cancellationToken">Cancels waiting for the lock.</param>
    /// <returns>A lease that releases the lock when disposed.</returns>
    public async Task<IDisposable> LockWritesAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new WriteLease(_writeGate);
    }

    /// <summary>Writes raw bytes without acquiring the write lock. The caller must hold a write lease.</summary>
    /// <param name="bytes">The bytes to write.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the bytes have been written to the stream.</returns>
    public async Task WriteRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (bytes.IsEmpty)
        {
            return;
        }

        await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Flushes the underlying stream. The caller must hold a write lease.</summary>
    /// <param name="cancellationToken">Cancels the flush.</param>
    /// <returns>A task that completes when the stream has been flushed.</returns>
    public Task FlushRawAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _stream.FlushAsync(cancellationToken);
    }

    /// <summary>Writes one line terminated by CRLF under the write lock and flushes it.</summary>
    /// <param name="line">The line to write, without a line terminator.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the line has been flushed.</returns>
    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(line);
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\r\n");
        using IDisposable lease = await LockWritesAsync(cancellationToken).ConfigureAwait(false);
        await WriteRawAsync(bytes, cancellationToken).ConfigureAwait(false);
        await FlushRawAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Upgrades the connection to TLS in place. Any buffered plaintext bytes cause the upgrade to fail.</summary>
    /// <param name="tlsContextFactory">The factory that wraps the stream.</param>
    /// <param name="cancellationToken">Cancels the handshake.</param>
    /// <returns>A task that completes when the TLS handshake has finished.</returns>
    public async Task UpgradeToTlsAsync(ITlsContextFactory tlsContextFactory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tlsContextFactory);
        ThrowIfDisposed();
        if (IsEncrypted)
        {
            throw new InvalidOperationException("The connection is already encrypted.");
        }

        if (_start != _end)
        {
            throw new InvalidOperationException("The connection has buffered plaintext data and cannot be upgraded to TLS.");
        }

        using IDisposable lease = await LockWritesAsync(cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        _stream = await tlsContextFactory.AuthenticateAsServerAsync(_stream, cancellationToken).ConfigureAwait(false);
        IsEncrypted = true;
    }

    /// <summary>Releases the connection's stream and sync primitives.</summary>
    /// <returns>A task that completes when the connection has been disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _stream.DisposeAsync().ConfigureAwait(false);
        _writeGate.Dispose();
    }

    private async Task<int> FillAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_idleTimeout);
        int read = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), timeout.Token).ConfigureAwait(false);
        _start = 0;
        _end = read;
        return read;
    }

    private static byte[] TrimCarriageReturn(MemoryStream line)
    {
        byte[] bytes = line.ToArray();
        if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
        {
            return bytes[..^1];
        }

        return bytes;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class WriteLease : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private int _released;

        public WriteLease(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _gate.Release();
            }
        }
    }
}
