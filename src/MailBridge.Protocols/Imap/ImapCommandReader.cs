using System.Globalization;
using System.Text;
using MailBridge.Protocols.Server;

namespace MailBridge.Protocols.Imap;

/// <summary>The kind of an IMAP command argument.</summary>
internal enum ImapArgumentKind
{
    /// <summary>An unquoted atom.</summary>
    Atom,

    /// <summary>A quoted string.</summary>
    QuotedString,

    /// <summary>A literal byte block.</summary>
    Literal,

    /// <summary>The opening parenthesis of a list.</summary>
    ListStart,

    /// <summary>The closing parenthesis of a list.</summary>
    ListEnd,
}

/// <summary>One token of an IMAP command line.</summary>
internal sealed class ImapArgument
{
    private ImapArgument(ImapArgumentKind kind, byte[] bytes)
    {
        Kind = kind;
        Bytes = bytes;
    }

    /// <summary>The token kind.</summary>
    public ImapArgumentKind Kind { get; }

    /// <summary>The raw bytes of the token.</summary>
    public byte[] Bytes { get; }

    /// <summary>The token decoded as UTF-8 text.</summary>
    public string Text => Encoding.UTF8.GetString(Bytes);

    /// <summary>Whether the token is a string or literal rather than an atom or parenthesis.</summary>
    public bool IsStringLike => Kind is ImapArgumentKind.QuotedString or ImapArgumentKind.Literal;

    /// <summary>Whether the token is the opening parenthesis.</summary>
    public bool IsListStart => Kind == ImapArgumentKind.ListStart;

    /// <summary>Whether the token is the closing parenthesis.</summary>
    public bool IsListEnd => Kind == ImapArgumentKind.ListEnd;

    /// <summary>Whether the token is an unquoted atom.</summary>
    public bool IsAtom => Kind == ImapArgumentKind.Atom;

    /// <summary>Creates an atom token.</summary>
    /// <param name="text">The atom text.</param>
    /// <returns>The token.</returns>
    public static ImapArgument Atom(string text) => new(ImapArgumentKind.Atom, Encoding.UTF8.GetBytes(text));

    /// <summary>Creates a quoted string token.</summary>
    /// <param name="text">The unescaped string.</param>
    /// <returns>The token.</returns>
    public static ImapArgument Quoted(string text) => new(ImapArgumentKind.QuotedString, Encoding.UTF8.GetBytes(text));

    /// <summary>Creates a literal token.</summary>
    /// <param name="bytes">The literal bytes.</param>
    /// <returns>The token.</returns>
    public static ImapArgument Literal(byte[] bytes) => new(ImapArgumentKind.Literal, bytes);

    /// <summary>Creates a list start token.</summary>
    /// <returns>The token.</returns>
    public static ImapArgument ListStartToken() => new(ImapArgumentKind.ListStart, []);

    /// <summary>Creates a list end token.</summary>
    /// <returns>The token.</returns>
    public static ImapArgument ListEndToken() => new(ImapArgumentKind.ListEnd, []);
}

/// <summary>One parsed IMAP command.</summary>
internal sealed class ImapCommand
{
    /// <summary>Initializes a new instance of the <see cref="ImapCommand"/> class.</summary>
    /// <param name="tag">The command tag.</param>
    /// <param name="name">The command name, uppercased.</param>
    /// <param name="arguments">The command arguments.</param>
    public ImapCommand(string tag, string name, IReadOnlyList<ImapArgument> arguments)
    {
        Tag = tag;
        Name = name;
        Arguments = arguments;
    }

    /// <summary>The command tag.</summary>
    public string Tag { get; }

    /// <summary>The command name, uppercased.</summary>
    public string Name { get; }

    /// <summary>The command arguments.</summary>
    public IReadOnlyList<ImapArgument> Arguments { get; }
}

/// <summary>Raised when an IMAP command cannot be parsed.</summary>
internal sealed class ImapSyntaxException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ImapSyntaxException"/> class.</summary>
    /// <param name="message">The reason.</param>
    /// <param name="tag">The tag of the command, when it could be read.</param>
    public ImapSyntaxException(string message, string? tag = null)
        : base(message)
    {
        Tag = tag;
    }

    /// <summary>The tag of the command, when it was known.</summary>
    public string? Tag { get; }
}

/// <summary>
/// Reads one IMAP command at a time from a connection, handling synchronizing and non-synchronizing literals.
/// Command lines, literal sizes and the number of literals in one command are bounded.
/// </summary>
internal sealed class ImapCommandReader
{
    private const int MaximumLineLength = 64 * 1024;
    private const int MaximumLiteralsPerCommand = 8;

    private readonly ProtocolConnection _connection;
    private readonly int _maximumLiteralBytes;

    /// <summary>Initializes a new instance of the <see cref="ImapCommandReader"/> class.</summary>
    /// <param name="connection">The connection to read from.</param>
    /// <param name="maximumLiteralBytes">The largest literal accepted in one command.</param>
    public ImapCommandReader(ProtocolConnection connection, int maximumLiteralBytes)
    {
        _connection = connection;
        _maximumLiteralBytes = maximumLiteralBytes;
    }

    /// <summary>Reads one command, or returns null at the end of the stream.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The parsed command, or null when the peer closed the connection.</returns>
    public async Task<ImapCommand?> ReadAsync(CancellationToken cancellationToken)
    {
        string? line = await _connection.ReadLineAsync(MaximumLineLength, cancellationToken).ConfigureAwait(false);
        if (line is null)
        {
            return null;
        }

        List<ImapArgument> arguments = [];
        int literalCount = 0;
        while (true)
        {
            int index = 0;
            bool literalPending = false;
            long literalLength = 0;
            bool literalNonSynchronizing = false;

            while (index < line.Length)
            {
                char character = line[index];
                if (character is ' ' or '\t')
                {
                    index++;
                    continue;
                }

                if (character == '(')
                {
                    arguments.Add(ImapArgument.ListStartToken());
                    index++;
                    continue;
                }

                if (character == ')')
                {
                    arguments.Add(ImapArgument.ListEndToken());
                    index++;
                    continue;
                }

                if (character == '"')
                {
                    arguments.Add(ImapArgument.Quoted(ReadQuotedString(line, ref index)));
                    continue;
                }

                if (character == '{'
                    && TryParseLiteralMarker(line, index, out literalLength, out literalNonSynchronizing, out int markerEnd))
                {
                    index = markerEnd;
                    if (index != line.Length && !string.IsNullOrWhiteSpace(line[index..]))
                    {
                        throw new ImapSyntaxException("A literal marker must end the command line.");
                    }

                    literalPending = true;
                    break;
                }

                arguments.Add(ImapArgument.Atom(ReadAtom(line, ref index)));
            }

            if (!literalPending)
            {
                break;
            }

            literalCount++;
            if (literalCount > MaximumLiteralsPerCommand)
            {
                throw new ImapSyntaxException("Too many literals in one command.");
            }

            if (literalLength > _maximumLiteralBytes || literalLength > int.MaxValue)
            {
                throw new ProtocolLiteralTooLongException(literalLength, _maximumLiteralBytes);
            }

            if (!literalNonSynchronizing)
            {
                await _connection.WriteLineAsync("+ Ready for literal data", cancellationToken).ConfigureAwait(false);
            }

            byte[] literal = await _connection
                .ReadExactlyAsync((int)literalLength, cancellationToken)
                .ConfigureAwait(false);
            arguments.Add(ImapArgument.Literal(literal));

            string? continuation = await _connection.ReadLineAsync(MaximumLineLength, cancellationToken).ConfigureAwait(false);
            if (continuation is null)
            {
                throw new ImapSyntaxException("The connection closed in the middle of a command.");
            }

            line = continuation;
        }

        if (arguments.Count == 0)
        {
            return new ImapCommand(string.Empty, string.Empty, []);
        }

        string? tag = arguments[0].IsStringLike || arguments[0].IsAtom ? arguments[0].Text : null;
        if (string.IsNullOrEmpty(tag))
        {
            throw new ImapSyntaxException("The command has no tag.");
        }

        if (arguments.Count < 2)
        {
            return new ImapCommand(tag, string.Empty, []);
        }

        if (arguments[1].IsListStart || arguments[1].IsListEnd)
        {
            throw new ImapSyntaxException("The command name is missing.", tag);
        }

        string name = arguments[1].Text.ToUpperInvariant();
        List<ImapArgument> remaining = [];
        for (int i = 2; i < arguments.Count; i++)
        {
            remaining.Add(arguments[i]);
        }

        return new ImapCommand(tag, name, remaining);
    }

    private static string ReadQuotedString(string line, ref int index)
    {
        StringBuilder builder = new();
        index++;
        bool terminated = false;
        while (index < line.Length)
        {
            char character = line[index++];
            if (character == '"')
            {
                terminated = true;
                break;
            }

            if (character == '\\')
            {
                if (index >= line.Length)
                {
                    break;
                }

                character = line[index++];
            }

            builder.Append(character);
        }

        if (!terminated)
        {
            throw new ImapSyntaxException("The quoted string is not terminated.");
        }

        return builder.ToString();
    }

    private static string ReadAtom(string line, ref int index)
    {
        int start = index;
        int bracketDepth = 0;
        while (index < line.Length)
        {
            char character = line[index];
            if (bracketDepth == 0)
            {
                if (character is ' ' or '\t' or '(' or ')' or '"')
                {
                    break;
                }

                if (character == '[')
                {
                    bracketDepth = 1;
                }
            }
            else
            {
                if (character == '[')
                {
                    bracketDepth++;
                }
                else if (character == ']')
                {
                    bracketDepth--;
                }
            }

            index++;
        }

        if (index == start)
        {
            index++;
        }

        return line[start..index];
    }

    private static bool TryParseLiteralMarker(
        string line,
        int start,
        out long length,
        out bool nonSynchronizing,
        out int end)
    {
        length = 0;
        nonSynchronizing = false;
        end = start;
        int close = line.IndexOf('}', start + 1);
        if (close < 0)
        {
            return false;
        }

        string body = line[(start + 1)..close];
        if (body.Length > 0 && body[^1] == '+')
        {
            nonSynchronizing = true;
            body = body[..^1];
        }

        if (body.Length == 0)
        {
            return false;
        }

        foreach (char character in body)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        if (!long.TryParse(body, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length < 0)
        {
            return false;
        }

        end = close + 1;
        return true;
    }
}
