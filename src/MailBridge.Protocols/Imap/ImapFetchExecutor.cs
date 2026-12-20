using System.Globalization;
using System.Text;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Protocols.Server;
using MimeKit;

namespace MailBridge.Protocols.Imap;

/// <summary>Implements FETCH and UID FETCH over the selected mailbox snapshot.</summary>
internal static class ImapFetchExecutor
{
    private const int CopyBufferSize = 81920;
    private const int MaxHeaderBlockBytes = 4 * 1024 * 1024;

    private enum FetchKind
    {
        Uid,
        Flags,
        InternalDate,
        Rfc822Size,
        Envelope,
        BodyStructure,
        Body,
        Rfc822,
        Rfc822Header,
        Rfc822Text,
        BodySection,
    }

    private sealed class FetchItem
    {
        public FetchKind Kind { get; init; }

        public string ResponseName { get; init; } = string.Empty;

        public string Section { get; init; } = string.Empty;

        public bool Peek { get; init; }

        public bool SetsSeen { get; init; }

        public long? PartialOffset { get; init; }

        public long? PartialCount { get; init; }
    }

    private sealed class SectionSpec
    {
        public IReadOnlyList<int> Path { get; init; } = [];

        public string Suffix { get; init; } = string.Empty;

        public bool HeaderFieldsNot { get; init; }

        public IReadOnlyList<string> HeaderFields { get; init; } = [];
    }

    /// <summary>Executes a FETCH command and writes the untagged responses and the tagged completion.</summary>
    /// <param name="store">The metadata store.</param>
    /// <param name="blobs">The payload store that serves the message bytes by content hash.</param>
    /// <param name="connection">The connection to write to.</param>
    /// <param name="mailbox">The selected mailbox.</param>
    /// <param name="command">The command.</param>
    /// <param name="arguments">The command arguments after the command name.</param>
    /// <param name="uidCommand">Whether this is a UID FETCH.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>A task that completes when the command has been answered.</returns>
    public static async Task ExecuteAsync(
        IMailStore store,
        IBlobStore blobs,
        ProtocolConnection connection,
        ImapSelectedMailbox mailbox,
        ImapCommand command,
        IReadOnlyList<ImapArgument> arguments,
        bool uidCommand,
        CancellationToken cancellationToken)
    {
        if (arguments.Count < 2)
        {
            throw new ImapSyntaxException("FETCH requires a sequence set and at least one item.", command.Tag);
        }

        ImapSequenceSet set = ImapSequenceSet.Parse(arguments[0].Text);
        List<FetchItem> items = ParseItems(arguments);
        if (uidCommand && items.All(static item => item.Kind != FetchKind.Uid))
        {
            // RFC 3501 section 6.4.8: a UID FETCH response must carry the UID of every returned message,
            // even when the client did not ask for the UID item.
            items.Insert(0, new FetchItem { Kind = FetchKind.Uid });
        }

        uint maxUid = mailbox.Messages.Count == 0 ? 0 : mailbox.Messages.Max(static message => message.LocalUid);

        for (int index = 0; index < mailbox.Messages.Count; index++)
        {
            Message message = mailbox.Messages[index];
            bool matches = uidCommand
                ? set.Contains(message.LocalUid, maxUid)
                : set.Contains((uint)(index + 1), (uint)mailbox.Messages.Count);
            if (!matches)
            {
                continue;
            }

            bool setsSeen = items.Any(static item => item.SetsSeen);
            bool autoFlags = false;
            if (setsSeen && !mailbox.ReadOnly && !ImapSelectedMailbox.IsSeen(message))
            {
                Message updated = message with { IsRead = true, PendingRead = true };
                await store.UpdateMessageAsync(updated, cancellationToken).ConfigureAwait(false);
                mailbox.Messages[index] = updated;
                message = updated;
                autoFlags = items.All(static item => item.Kind != FetchKind.Flags);
            }

            await WriteFetchResponseAsync(
                store,
                blobs,
                connection,
                mailbox,
                index,
                message,
                items,
                autoFlags,
                cancellationToken).ConfigureAwait(false);
        }

        string tagged = uidCommand ? command.Tag + " OK UID FETCH completed" : command.Tag + " OK FETCH completed";
        await connection.WriteLineAsync(tagged, cancellationToken).ConfigureAwait(false);
    }

    private static List<FetchItem> ParseItems(IReadOnlyList<ImapArgument> arguments)
    {
        List<string> rawItems = [];
        int index = 1;
        if (arguments[index].IsListStart)
        {
            index++;
            while (index < arguments.Count && !arguments[index].IsListEnd)
            {
                if (arguments[index].IsListStart || arguments[index].IsListEnd)
                {
                    throw new ImapSyntaxException("Nested lists are not valid in a FETCH item list.");
                }

                rawItems.Add(arguments[index].Text);
                index++;
            }
        }
        else
        {
            while (index < arguments.Count)
            {
                if (arguments[index].IsListStart || arguments[index].IsListEnd)
                {
                    throw new ImapSyntaxException("Unexpected parenthesis in a FETCH item list.");
                }

                rawItems.Add(arguments[index].Text);
                index++;
            }
        }

        if (rawItems.Count == 0)
        {
            throw new ImapSyntaxException("FETCH has no items.");
        }

        List<FetchItem> items = [];
        foreach (string raw in rawItems)
        {
            string item = raw.Trim();
            string upper = item.ToUpperInvariant();
            switch (upper)
            {
                case "ALL":
                    AddMacro(items, "FAST");
                    items.Add(new FetchItem { Kind = FetchKind.Envelope });
                    break;
                case "FAST":
                    AddMacro(items, "FAST");
                    break;
                case "FULL":
                    AddMacro(items, "FAST");
                    items.Add(new FetchItem { Kind = FetchKind.Envelope });
                    items.Add(new FetchItem { Kind = FetchKind.Body });
                    break;
                case "UID":
                    items.Add(new FetchItem { Kind = FetchKind.Uid });
                    break;
                case "FLAGS":
                    items.Add(new FetchItem { Kind = FetchKind.Flags });
                    break;
                case "INTERNALDATE":
                    items.Add(new FetchItem { Kind = FetchKind.InternalDate });
                    break;
                case "RFC822.SIZE":
                    items.Add(new FetchItem { Kind = FetchKind.Rfc822Size });
                    break;
                case "ENVELOPE":
                    items.Add(new FetchItem { Kind = FetchKind.Envelope });
                    break;
                case "BODYSTRUCTURE":
                    items.Add(new FetchItem { Kind = FetchKind.BodyStructure });
                    break;
                case "BODY":
                    items.Add(new FetchItem { Kind = FetchKind.Body });
                    break;
                case "RFC822":
                    items.Add(new FetchItem { Kind = FetchKind.Rfc822, ResponseName = "RFC822", SetsSeen = true });
                    break;
                case "RFC822.HEADER":
                    items.Add(new FetchItem { Kind = FetchKind.Rfc822Header, ResponseName = "RFC822.HEADER", SetsSeen = true });
                    break;
                case "RFC822.TEXT":
                    items.Add(new FetchItem { Kind = FetchKind.Rfc822Text, ResponseName = "RFC822.TEXT", SetsSeen = true });
                    break;
                default:
                    items.Add(ParseBodySection(item, upper));
                    break;
            }
        }

        return items;
    }

    private static void AddMacro(List<FetchItem> items, string macro)
    {
        if (macro == "FAST")
        {
            if (items.All(static item => item.Kind != FetchKind.Flags))
            {
                items.Add(new FetchItem { Kind = FetchKind.Flags });
            }

            if (items.All(static item => item.Kind != FetchKind.InternalDate))
            {
                items.Add(new FetchItem { Kind = FetchKind.InternalDate });
            }

            if (items.All(static item => item.Kind != FetchKind.Rfc822Size))
            {
                items.Add(new FetchItem { Kind = FetchKind.Rfc822Size });
            }
        }
    }

    private static FetchItem ParseBodySection(string item, string upper)
    {
        bool peek = upper.StartsWith("BODY.PEEK[", StringComparison.Ordinal);
        if (!upper.StartsWith("BODY[", StringComparison.Ordinal) && !peek)
        {
            throw new ImapSyntaxException("Unsupported FETCH item '" + item + "'.");
        }

        int open = upper.IndexOf('[', StringComparison.Ordinal);
        int close = upper.LastIndexOf(']');
        if (close <= open)
        {
            throw new ImapSyntaxException("Malformed BODY section in FETCH item '" + item + "'.");
        }

        string section = upper[(open + 1)..close].Trim();
        string tail = upper[(close + 1)..].Trim();
        long? offset = null;
        long? count = null;
        if (tail.Length > 0)
        {
            if (tail[0] != '<' || tail[^1] != '>')
            {
                throw new ImapSyntaxException("Malformed partial range in FETCH item '" + item + "'.");
            }

            string[] parts = tail[1..^1].Split('.');
            if (parts.Length is < 1 or > 2
                || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long parsedOffset)
                || parsedOffset < 0)
            {
                throw new ImapSyntaxException("Malformed partial range in FETCH item '" + item + "'.");
            }

            offset = parsedOffset;
            if (parts.Length == 2)
            {
                if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long parsedCount)
                    || parsedCount <= 0)
                {
                    throw new ImapSyntaxException("Malformed partial range in FETCH item '" + item + "'.");
                }

                count = parsedCount;
            }
        }

        _ = ParseSection(section);
        string responseName = "BODY[" + section + "]" + (offset is null ? string.Empty : "<" + offset.Value.ToString(CultureInfo.InvariantCulture) + ">");
        return new FetchItem
        {
            Kind = FetchKind.BodySection,
            ResponseName = responseName,
            Section = section,
            Peek = peek,
            SetsSeen = !peek,
            PartialOffset = offset,
            PartialCount = count,
        };
    }

    private static SectionSpec ParseSection(string section)
    {
        string text = section.Trim().ToUpperInvariant();
        if (text.Length == 0)
        {
            return new SectionSpec();
        }

        List<int> path = [];
        int position = 0;
        while (position < text.Length && char.IsAsciiDigit(text[position]))
        {
            int start = position;
            while (position < text.Length && char.IsAsciiDigit(text[position]))
            {
                position++;
            }

            if (!int.TryParse(text[start..position], NumberStyles.None, CultureInfo.InvariantCulture, out int part)
                || part <= 0)
            {
                throw new ImapSyntaxException("Invalid BODY section part number.");
            }

            path.Add(part);
            if (position < text.Length && text[position] == '.')
            {
                if (position + 1 < text.Length && char.IsAsciiDigit(text[position + 1]))
                {
                    position++;
                    continue;
                }

                position++;
                break;
            }

            break;
        }

        string suffix = path.Count > 0 ? text[position..].Trim() : text;
        if (suffix.Length == 0)
        {
            return new SectionSpec { Path = path };
        }

        if (suffix == "MIME")
        {
            if (path.Count == 0)
            {
                throw new ImapSyntaxException("BODY[MIME] requires a part number.");
            }

            return new SectionSpec { Path = path, Suffix = "MIME" };
        }

        if (suffix is "HEADER" or "TEXT")
        {
            return new SectionSpec { Path = path, Suffix = suffix };
        }

        bool negate = suffix.StartsWith("HEADER.FIELDS.NOT", StringComparison.Ordinal);
        bool fields = negate || suffix.StartsWith("HEADER.FIELDS", StringComparison.Ordinal);
        if (!fields)
        {
            throw new ImapSyntaxException("Unsupported BODY section '" + section + "'.");
        }

        int open = suffix.IndexOf('(', StringComparison.Ordinal);
        int close = suffix.LastIndexOf(')');
        if (open < 0 || close <= open)
        {
            throw new ImapSyntaxException("HEADER.FIELDS requires a field list.");
        }

        List<string> headerFields = [];
        foreach (string field in suffix[(open + 1)..close].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            headerFields.Add(field.ToUpperInvariant());
        }

        if (headerFields.Count == 0)
        {
            throw new ImapSyntaxException("HEADER.FIELDS requires at least one field name.");
        }

        return new SectionSpec
        {
            Path = path,
            Suffix = negate ? "HEADER.FIELDS.NOT" : "HEADER.FIELDS",
            HeaderFieldsNot = negate,
            HeaderFields = headerFields,
        };
    }

    private static async Task WriteFetchResponseAsync(
        IMailStore store,
        IBlobStore blobs,
        ProtocolConnection connection,
        ImapSelectedMailbox mailbox,
        int index,
        Message message,
        List<FetchItem> items,
        bool autoFlags,
        CancellationToken cancellationToken)
    {
        using IDisposable lease = await connection.LockWritesAsync(cancellationToken).ConfigureAwait(false);
        ImapOutput output = new(connection);
        await output.WriteAsync(
            "* " + (index + 1).ToString(CultureInfo.InvariantCulture) + " FETCH (",
            cancellationToken).ConfigureAwait(false);
        bool first = true;
        foreach (FetchItem item in items)
        {
            if (!first)
            {
                await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            }

            first = false;
            await WriteItemAsync(blobs, output, mailbox, message, item, cancellationToken).ConfigureAwait(false);
        }

        if (autoFlags)
        {
            if (!first)
            {
                await output.WriteAsync(" ", cancellationToken).ConfigureAwait(false);
            }

            await output.WriteAsync("FLAGS " + mailbox.FormatFlags(message), cancellationToken).ConfigureAwait(false);
        }

        await output.WriteAsync(")\r\n", cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteItemAsync(
        IBlobStore blobs,
        ImapOutput output,
        ImapSelectedMailbox mailbox,
        Message message,
        FetchItem item,
        CancellationToken cancellationToken)
    {
        switch (item.Kind)
        {
            case FetchKind.Uid:
                await output.WriteAsync("UID " + message.LocalUid.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.Flags:
                await output.WriteAsync("FLAGS " + mailbox.FormatFlags(message), cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.InternalDate:
                await output.WriteAsync("INTERNALDATE \"" + FormatInternalDate(message.InternalDateUtc) + "\"", cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.Rfc822Size:
                await output.WriteAsync("RFC822.SIZE " + message.SizeBytes.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.Envelope:
                await output.WriteAsync("ENVELOPE ", cancellationToken).ConfigureAwait(false);
                await ImapEnvelopeFormatter.WriteAsync(output, message, cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.BodyStructure:
                await output.WriteAsync("BODYSTRUCTURE ", cancellationToken).ConfigureAwait(false);
                await ImapBodyStructureFormatter.WriteAsync(output, message, extended: true, cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.Body:
                await output.WriteAsync("BODY ", cancellationToken).ConfigureAwait(false);
                await ImapBodyStructureFormatter.WriteAsync(output, message, extended: false, cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.Rfc822:
                await output.WriteAsync("RFC822 ", cancellationToken).ConfigureAwait(false);
                await WriteWholeMessageAsync(blobs, output, message, cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.Rfc822Header:
                await output.WriteAsync("RFC822.HEADER ", cancellationToken).ConfigureAwait(false);
                await WriteHeaderOrTextAsync(blobs, output, message, header: true, cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.Rfc822Text:
                await output.WriteAsync("RFC822.TEXT ", cancellationToken).ConfigureAwait(false);
                await WriteHeaderOrTextAsync(blobs, output, message, header: false, cancellationToken).ConfigureAwait(false);
                break;
            case FetchKind.BodySection:
                await output.WriteAsync(item.ResponseName + " ", cancellationToken).ConfigureAwait(false);
                await WriteSectionAsync(blobs, output, message, item, cancellationToken).ConfigureAwait(false);
                break;
            default:
                break;
        }
    }

    private static string FormatInternalDate(DateTimeOffset value)
    {
        return value.UtcDateTime.ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " +0000";
    }

    private static async Task WriteWholeMessageAsync(
        IBlobStore blobs,
        ImapOutput output,
        Message message,
        CancellationToken cancellationToken)
    {
        await using Stream stream = await blobs
            .OpenReadAsync(message.AccountId, message.ContentHash, cancellationToken)
            .ConfigureAwait(false);
        long length = stream.CanSeek ? stream.Length : Math.Max(0, message.SizeBytes);
        await output.WriteStreamLiteralAsync(stream, length, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteHeaderOrTextAsync(
        IBlobStore blobs,
        ImapOutput output,
        Message message,
        bool header,
        CancellationToken cancellationToken)
    {
        await using Stream stream = await blobs
            .OpenReadAsync(message.AccountId, message.ContentHash, cancellationToken)
            .ConfigureAwait(false);
        byte[] headerBlock = await ReadHeaderBlockAsync(stream, cancellationToken).ConfigureAwait(false);
        if (header)
        {
            await output.WriteLiteralAsync(headerBlock, cancellationToken).ConfigureAwait(false);
            return;
        }

        long total = stream.CanSeek ? stream.Length : Math.Max(0, message.SizeBytes);
        long remaining = Math.Max(0, total - headerBlock.Length);
        await output.WriteStreamLiteralAsync(stream, remaining, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteSectionAsync(
        IBlobStore blobs,
        ImapOutput output,
        Message message,
        FetchItem item,
        CancellationToken cancellationToken)
    {
        SectionSpec spec = ParseSection(item.Section);
        if (spec.Path.Count == 0)
        {
            await WriteTopLevelSectionAsync(blobs, output, message, spec, item, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using Stream content = await blobs
            .OpenReadAsync(message.AccountId, message.ContentHash, cancellationToken)
            .ConfigureAwait(false);
        using MemoryStream buffer = new();
        await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        byte[] bytes = buffer.ToArray();
        byte[] result = ExtractPartSection(bytes, spec);
        byte[] slice = Slice(result, item.PartialOffset, item.PartialCount);
        await output.WriteLiteralAsync(slice, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteTopLevelSectionAsync(
        IBlobStore blobs,
        ImapOutput output,
        Message message,
        SectionSpec spec,
        FetchItem item,
        CancellationToken cancellationToken)
    {
        if (spec.Suffix.Length == 0)
        {
            await using Stream whole = await blobs
                .OpenReadAsync(message.AccountId, message.ContentHash, cancellationToken)
                .ConfigureAwait(false);
            long length = whole.CanSeek ? whole.Length : Math.Max(0, message.SizeBytes);
            long offset = Math.Min(item.PartialOffset ?? 0, length);
            long available = length - offset;
            long count = item.PartialCount is { } requested ? Math.Min(requested, available) : available;
            if (whole.CanSeek)
            {
                whole.Seek(offset, SeekOrigin.Begin);
            }
            else
            {
                await SkipAsync(whole, offset, cancellationToken).ConfigureAwait(false);
            }

            await output.WriteStreamLiteralAsync(whole, count, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using Stream stream = await blobs
            .OpenReadAsync(message.AccountId, message.ContentHash, cancellationToken)
            .ConfigureAwait(false);
        byte[] headerBlock = await ReadHeaderBlockAsync(stream, cancellationToken).ConfigureAwait(false);
        if (spec.Suffix == "HEADER")
        {
            byte[] slice = Slice(headerBlock, item.PartialOffset, item.PartialCount);
            await output.WriteLiteralAsync(slice, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (spec.Suffix == "TEXT")
        {
            long total = stream.CanSeek ? stream.Length : Math.Max(0, message.SizeBytes);
            long textStart = headerBlock.Length;
            long textLength = Math.Max(0, total - textStart);
            long offset = Math.Min(item.PartialOffset ?? 0, textLength);
            long available = textLength - offset;
            long count = item.PartialCount is { } requested ? Math.Min(requested, available) : available;
            if (stream.CanSeek)
            {
                stream.Seek(textStart + offset, SeekOrigin.Begin);
            }
            else
            {
                await SkipAsync(stream, offset, cancellationToken).ConfigureAwait(false);
            }

            await output.WriteStreamLiteralAsync(stream, count, cancellationToken).ConfigureAwait(false);
            return;
        }

        byte[] filtered = FilterHeaderFields(headerBlock, spec.HeaderFields, spec.HeaderFieldsNot);
        byte[] filteredSlice = Slice(filtered, item.PartialOffset, item.PartialCount);
        await output.WriteLiteralAsync(filteredSlice, cancellationToken).ConfigureAwait(false);
    }

    private static byte[] ExtractPartSection(byte[] messageBytes, SectionSpec spec)
    {
        using MimeMessage message = MimeMessage.Load(new MemoryStream(messageBytes, writable: false));
        MimeEntity? entity = message.Body;
        foreach (int partNumber in spec.Path)
        {
            if (entity is Multipart multipart)
            {
                if (partNumber < 1 || partNumber > multipart.Count)
                {
                    return [];
                }

                entity = multipart[partNumber - 1];
            }
            else if (entity is MessagePart messagePart && messagePart.Message?.Body is { } embeddedBody)
            {
                if (partNumber != 1)
                {
                    return [];
                }

                entity = embeddedBody;
            }
            else if (partNumber != 1)
            {
                return [];
            }
        }

        if (entity is null)
        {
            return [];
        }

        if (entity is MessagePart embeddedPart && embeddedPart.Message is { } embedded)
        {
            byte[] embeddedBytes = SerializeMessage(embedded);
            return ExtractFromSerialized(embeddedBytes, spec.Suffix, spec.HeaderFields, spec.HeaderFieldsNot, useEmbeddedMessage: true);
        }

        byte[] entityBytes = Serialize(entity);
        return ExtractFromSerialized(entityBytes, spec.Suffix, spec.HeaderFields, spec.HeaderFieldsNot, useEmbeddedMessage: false);
    }

    private static byte[] ExtractFromSerialized(
        byte[] serialized,
        string suffix,
        IReadOnlyList<string> headerFields,
        bool headerFieldsNot,
        bool useEmbeddedMessage)
    {
        int headerLength = FindHeaderLength(serialized);
        byte[] headerBlock = serialized[..Math.Min(headerLength, serialized.Length)];
        byte[] body = headerLength >= serialized.Length ? [] : serialized[headerLength..];
        if (suffix.Length == 0)
        {
            return body;
        }

        if (suffix == "MIME")
        {
            return headerBlock;
        }

        if (!useEmbeddedMessage)
        {
            if (suffix == "TEXT")
            {
                return body;
            }

            if (suffix == "HEADER")
            {
                return headerBlock;
            }

            return FilterHeaderFields(headerBlock, headerFields, headerFieldsNot);
        }

        if (suffix == "HEADER")
        {
            return headerBlock;
        }

        if (suffix == "TEXT")
        {
            return body;
        }

        return FilterHeaderFields(headerBlock, headerFields, headerFieldsNot);
    }

    private static byte[] Serialize(MimeEntity entity)
    {
        using MemoryStream stream = new();
        entity.WriteTo(stream);
        return stream.ToArray();
    }

    private static byte[] SerializeMessage(MimeMessage message)
    {
        using MemoryStream stream = new();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    private static async Task<byte[]> ReadHeaderBlockAsync(Stream stream, CancellationToken cancellationToken)
    {
        bool canSeek = stream.CanSeek;
        using MemoryStream header = new();
        byte[] buffer = new byte[canSeek ? 4096 : 1];
        byte[] tail = new byte[4];
        int tailCount = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            bool complete = false;
            for (int i = 0; i < read; i++)
            {
                byte value = buffer[i];
                header.WriteByte(value);
                if (tailCount < 4)
                {
                    tail[tailCount++] = value;
                }
                else
                {
                    tail[0] = tail[1];
                    tail[1] = tail[2];
                    tail[2] = tail[3];
                    tail[3] = value;
                }

                bool crlfcrlf = tailCount >= 4
                    && tail[tailCount - 4] == (byte)'\r'
                    && tail[tailCount - 3] == (byte)'\n'
                    && tail[tailCount - 2] == (byte)'\r'
                    && tail[tailCount - 1] == (byte)'\n';
                bool lflf = tailCount >= 2
                    && tail[tailCount - 2] == (byte)'\n'
                    && tail[tailCount - 1] == (byte)'\n';
                if (crlfcrlf || lflf)
                {
                    complete = true;
                    break;
                }

                if (header.Length >= MaxHeaderBlockBytes)
                {
                    complete = true;
                    break;
                }
            }

            if (complete)
            {
                break;
            }
        }

        if (canSeek)
        {
            stream.Position = header.Length;
        }

        return header.ToArray();
    }

    private static int FindHeaderLength(byte[] bytes)
    {
        for (int i = 0; i + 3 < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\r' && bytes[i + 1] == (byte)'\n' && bytes[i + 2] == (byte)'\r' && bytes[i + 3] == (byte)'\n')
            {
                return i + 4;
            }

            if (bytes[i] == (byte)'\n' && bytes[i + 1] == (byte)'\n')
            {
                return i + 2;
            }
        }

        return bytes.Length;
    }

    private static byte[] FilterHeaderFields(byte[] headerBlock, IReadOnlyList<string> fields, bool negate)
    {
        HashSet<string> wanted = new(fields, StringComparer.OrdinalIgnoreCase);
        using MemoryStream result = new();
        int position = 0;
        string? currentName = null;
        using MemoryStream currentGroup = new();

        void FlushGroup()
        {
            if (currentName is not null)
            {
                bool include = wanted.Contains(currentName);
                if (negate)
                {
                    include = !include;
                }

                if (include)
                {
                    result.Write(currentGroup.ToArray());
                }

                currentGroup.SetLength(0);
            }

            currentName = null;
        }

        while (position < headerBlock.Length)
        {
            int lineStart = position;
            while (position < headerBlock.Length && headerBlock[position] != (byte)'\n')
            {
                position++;
            }

            if (position < headerBlock.Length)
            {
                position++;
            }

            int lineEnd = position;
            if (lineStart >= lineEnd)
            {
                break;
            }

            byte first = headerBlock[lineStart];
            if (first is (byte)' ' or (byte)'\t')
            {
                currentGroup.Write(headerBlock, lineStart, lineEnd - lineStart);
                continue;
            }

            FlushGroup();
            int colon = Array.IndexOf(headerBlock, (byte)':', lineStart, lineEnd - lineStart);
            if (colon > lineStart)
            {
                currentName = Encoding.ASCII.GetString(headerBlock, lineStart, colon - lineStart).Trim();
            }
            else
            {
                currentName = string.Empty;
            }

            currentGroup.Write(headerBlock, lineStart, lineEnd - lineStart);
        }

        FlushGroup();
        result.Write("\r\n"u8);
        return result.ToArray();
    }

    private static byte[] Slice(byte[] data, long? offset, long? count)
    {
        long start = Math.Min(offset ?? 0, data.Length);
        long available = data.Length - start;
        long length = count is { } requested ? Math.Min(requested, available) : available;
        if (length <= 0)
        {
            return [];
        }

        return data.AsSpan((int)start, (int)length).ToArray();
    }

    private static async Task SkipAsync(Stream stream, long count, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[CopyBufferSize];
        long remaining = count;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            remaining -= read;
        }
    }
}
