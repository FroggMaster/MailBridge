using System.Globalization;
using System.Text;
using MailBridge.Protocols.Server;

namespace MailBridge.Protocols.Imap;

/// <summary>
/// Writes IMAP response fragments to a connection. Callers hold the connection's write lock for the duration of
/// one response, so literal and line writes cannot interleave with unsolicited responses from another session.
/// </summary>
internal sealed class ImapOutput
{
    private const int CopyBufferSize = 81920;
    private readonly ProtocolConnection _connection;

    /// <summary>Initializes a new instance of the <see cref="ImapOutput"/> class.</summary>
    /// <param name="connection">The connection to write to.</param>
    public ImapOutput(ProtocolConnection connection)
    {
        _connection = connection;
    }

    /// <summary>Writes UTF-8 text without a line terminator.</summary>
    /// <param name="text">The text.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the text has been written.</returns>
    public Task WriteAsync(string text, CancellationToken cancellationToken)
    {
        return _connection.WriteRawAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    /// <summary>Writes a CRLF line terminator.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the terminator has been written.</returns>
    public Task WriteCrlfAsync(CancellationToken cancellationToken)
    {
        return _connection.WriteRawAsync("\r\n"u8.ToArray(), cancellationToken);
    }

    /// <summary>Writes an IMAP string as a quoted string when safe, otherwise as a literal.</summary>
    /// <param name="value">The string to write.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the value has been written.</returns>
    public async Task WriteStringAsync(string value, CancellationToken cancellationToken)
    {
        if (IsQuotable(value))
        {
            await WriteAsync(Quote(value), cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteLiteralAsync(Encoding.UTF8.GetBytes(value), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes an IMAP nstring, or NIL when the value is null.</summary>
    /// <param name="value">The string or null.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the value has been written.</returns>
    public async Task WriteNStringAsync(string? value, CancellationToken cancellationToken)
    {
        if (value is null)
        {
            await WriteAsync("NIL", cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteStringAsync(value, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes literal data with its length marker.</summary>
    /// <param name="bytes">The literal bytes.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the literal has been written.</returns>
    public async Task WriteLiteralAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        await WriteAsync("{" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "}\r\n", cancellationToken).ConfigureAwait(false);
        await _connection.WriteRawAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes a literal copied from a stream for an exact byte count.</summary>
    /// <param name="source">The stream positioned at the first byte to send.</param>
    /// <param name="count">The number of bytes to send.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the literal has been written.</returns>
    public async Task WriteStreamLiteralAsync(Stream source, long count, CancellationToken cancellationToken)
    {
        await WriteAsync("{" + count.ToString(CultureInfo.InvariantCulture) + "}\r\n", cancellationToken).ConfigureAwait(false);
        await CopyStreamAsync(source, count, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies an exact number of bytes from a stream to the connection without buffering the whole block.</summary>
    /// <param name="source">The source stream.</param>
    /// <param name="count">The number of bytes to copy.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    /// <returns>A task that completes when the bytes have been written.</returns>
    public async Task CopyStreamAsync(Stream source, long count, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[CopyBufferSize];
        long remaining = count;
        while (remaining > 0)
        {
            int requested = (int)Math.Min(buffer.Length, remaining);
            int read = await source.ReadAsync(buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await _connection.WriteRawAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            remaining -= read;
        }
    }

    /// <summary>Flushes the connection stream.</summary>
    /// <param name="cancellationToken">Cancels the flush.</param>
    /// <returns>A task that completes when the stream has been flushed.</returns>
    public Task FlushAsync(CancellationToken cancellationToken)
    {
        return _connection.FlushRawAsync(cancellationToken);
    }

    /// <summary>Quotes a value for an IMAP quoted string, escaping backslash and double quote.</summary>
    /// <param name="value">The value to quote.</param>
    /// <returns>The quoted string.</returns>
    public static string Quote(string value)
    {
        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>Determines whether a value can be represented as a quoted string without a literal.</summary>
    /// <param name="value">The value to test.</param>
    /// <returns>Whether the value is safe to quote.</returns>
    public static bool IsQuotable(string value)
    {
        foreach (char character in value)
        {
            if (character is < (char)0x20 or > (char)0x7E)
            {
                return false;
            }
        }

        return true;
    }
}
