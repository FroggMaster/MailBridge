using System.Globalization;
using MailBridge.Core.Domain;

namespace MailBridge.Protocols.Imap;

/// <summary>
/// Evaluates IMAP SEARCH criteria against the metadata snapshot of the selected mailbox. The store's message
/// metadata is used for every criterion; payload files are never opened, so BODY and TEXT match the metadata
/// fields (subject, addresses and message identifier) rather than the stored message body.
/// </summary>
internal static class ImapSearch
{
    /// <summary>Evaluates a parsed search expression against the selected mailbox.</summary>
    /// <param name="mailbox">The selected mailbox.</param>
    /// <param name="criteria">The search criteria arguments.</param>
    /// <returns>The matching messages in sequence order.</returns>
    public static List<Message> Match(ImapSelectedMailbox mailbox, IReadOnlyList<ImapArgument> criteria)
    {
        uint maxUid = mailbox.Messages.Count == 0 ? 0 : mailbox.Messages.Max(static message => message.LocalUid);
        int index = 0;
        Func<int, Message, bool> predicate = ParseGroup(mailbox, criteria, ref index, maxUid);
        List<Message> matches = [];
        for (int position = 0; position < mailbox.Messages.Count; position++)
        {
            if (predicate(position, mailbox.Messages[position]))
            {
                matches.Add(mailbox.Messages[position]);
            }
        }

        return matches;
    }

    private static Func<int, Message, bool> ParseGroup(
        ImapSelectedMailbox mailbox,
        IReadOnlyList<ImapArgument> args,
        ref int index,
        uint maxUid)
    {
        List<Func<int, Message, bool>> keys = [];
        while (index < args.Count)
        {
            if (args[index].IsListEnd)
            {
                index++;
                break;
            }

            keys.Add(ParseKey(mailbox, args, ref index, maxUid));
        }

        if (keys.Count == 0)
        {
            return static (_, _) => true;
        }

        if (keys.Count == 1)
        {
            return keys[0];
        }

        return (sequence, message) =>
        {
            foreach (Func<int, Message, bool> key in keys)
            {
                if (!key(sequence, message))
                {
                    return false;
                }
            }

            return true;
        };
    }

    private static Func<int, Message, bool> ParseKey(
        ImapSelectedMailbox mailbox,
        IReadOnlyList<ImapArgument> args,
        ref int index,
        uint maxUid)
    {
        if (index >= args.Count)
        {
            throw new ImapSyntaxException("A search criterion is missing.");
        }

        ImapArgument token = args[index++];
        if (token.IsListStart)
        {
            return ParseGroup(mailbox, args, ref index, maxUid);
        }

        if (token.IsListEnd)
        {
            throw new ImapSyntaxException("Unexpected closing parenthesis in search criteria.");
        }

        string text = token.Text;
        string keyword = text.ToUpperInvariant();
        switch (keyword)
        {
            case "ALL":
                return static (_, _) => true;
            case "UNSEEN":
                return static (_, message) => !ImapSelectedMailbox.IsSeen(message);
            case "SEEN":
                return static (_, message) => ImapSelectedMailbox.IsSeen(message);
            case "FLAGGED":
                return static (_, message) => ImapSelectedMailbox.IsFlagged(message);
            case "UNFLAGGED":
                return static (_, message) => !ImapSelectedMailbox.IsFlagged(message);
            case "DELETED":
                return (_, message) => mailbox.Deleted.Contains(message.Id);
            case "UNDELETED":
                return (_, message) => !mailbox.Deleted.Contains(message.Id);
            case "ANSWERED":
                return (_, message) => mailbox.Answered.Contains(message.Id);
            case "UNANSWERED":
                return (_, message) => !mailbox.Answered.Contains(message.Id);
            case "DRAFT":
                return (_, message) => mailbox.Draft.Contains(message.Id);
            case "UNDRAFT":
                return (_, message) => !mailbox.Draft.Contains(message.Id);
            case "NEW":
                return static (_, message) => !ImapSelectedMailbox.IsSeen(message);
            case "RECENT":
                return static (_, _) => false;
            case "OLD":
                return static (_, _) => true;
            case "FROM":
            {
                string value = NextString(args, ref index, "FROM");
                return (_, message) => Contains(message.From, value);
            }

            case "TO":
            {
                string value = NextString(args, ref index, "TO");
                return (_, message) => ContainsAny(message.To, value);
            }

            case "CC":
            {
                string value = NextString(args, ref index, "CC");
                return (_, message) => ContainsAny(message.Cc, value);
            }

            case "BCC":
            {
                string value = NextString(args, ref index, "BCC");
                return (_, message) => ContainsAny(message.Bcc, value);
            }

            case "SUBJECT":
            {
                string value = NextString(args, ref index, "SUBJECT");
                return (_, message) => Contains(message.Subject, value);
            }

            case "BODY":
            case "TEXT":
            {
                string value = NextString(args, ref index, keyword);
                return (_, message) => ContainsMetadata(message, value);
            }

            case "HEADER":
            {
                string field = NextString(args, ref index, "HEADER");
                string value = NextString(args, ref index, "HEADER");
                return (_, message) => MatchesHeader(message, field, value);
            }

            case "SINCE":
            {
                DateTime date = ParseDate(NextString(args, ref index, "SINCE"));
                return (_, message) => message.InternalDateUtc.UtcDateTime.Date >= date.Date;
            }

            case "BEFORE":
            {
                DateTime date = ParseDate(NextString(args, ref index, "BEFORE"));
                return (_, message) => message.InternalDateUtc.UtcDateTime.Date < date.Date;
            }

            case "ON":
            {
                DateTime date = ParseDate(NextString(args, ref index, "ON"));
                return (_, message) => message.InternalDateUtc.UtcDateTime.Date == date.Date;
            }

            case "SENTSINCE":
            {
                DateTime date = ParseDate(NextString(args, ref index, "SENTSINCE"));
                return (_, message) => message.DateUtc.UtcDateTime.Date >= date.Date;
            }

            case "SENTBEFORE":
            {
                DateTime date = ParseDate(NextString(args, ref index, "SENTBEFORE"));
                return (_, message) => message.DateUtc.UtcDateTime.Date < date.Date;
            }

            case "SENTON":
            {
                DateTime date = ParseDate(NextString(args, ref index, "SENTON"));
                return (_, message) => message.DateUtc.UtcDateTime.Date == date.Date;
            }

            case "LARGER":
            {
                long size = ParseNumber(NextString(args, ref index, "LARGER"), "LARGER");
                return (_, message) => message.SizeBytes > size;
            }

            case "SMALLER":
            {
                long size = ParseNumber(NextString(args, ref index, "SMALLER"), "SMALLER");
                return (_, message) => message.SizeBytes < size;
            }

            case "UID":
            {
                ImapSequenceSet set = ImapSequenceSet.Parse(NextString(args, ref index, "UID"));
                return (_, message) => set.Contains(message.LocalUid, maxUid);
            }

            case "KEYWORD":
            {
                string value = NextString(args, ref index, "KEYWORD");
                return (_, message) => mailbox.Keywords.TryGetValue(message.Id, out HashSet<string>? set) && set.Contains(value);
            }

            case "UNKEYWORD":
            {
                string value = NextString(args, ref index, "UNKEYWORD");
                return (_, message) => !(mailbox.Keywords.TryGetValue(message.Id, out HashSet<string>? set) && set.Contains(value));
            }

            case "NOT":
            {
                Func<int, Message, bool> inner = ParseKey(mailbox, args, ref index, maxUid);
                return (sequence, message) => !inner(sequence, message);
            }

            case "OR":
            {
                Func<int, Message, bool> left = ParseKey(mailbox, args, ref index, maxUid);
                Func<int, Message, bool> right = ParseKey(mailbox, args, ref index, maxUid);
                return (sequence, message) => left(sequence, message) || right(sequence, message);
            }

            default:
            {
                if (token.Kind == ImapArgumentKind.Atom && LooksLikeSequenceSet(text))
                {
                    ImapSequenceSet set = ImapSequenceSet.Parse(text);
                    return (sequence, _) => set.Contains((uint)(sequence + 1), (uint)mailbox.Messages.Count);
                }

                throw new ImapSyntaxException("Unknown search criterion '" + text + "'.");
            }
        }
    }

    private static string NextString(IReadOnlyList<ImapArgument> args, ref int index, string key)
    {
        if (index >= args.Count)
        {
            throw new ImapSyntaxException("The search criterion '" + key + "' is missing its argument.");
        }

        ImapArgument argument = args[index++];
        if (argument.IsListStart || argument.IsListEnd)
        {
            throw new ImapSyntaxException("The search criterion '" + key + "' has an invalid argument.");
        }

        return argument.Text;
    }

    private static bool LooksLikeSequenceSet(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (char character in text)
        {
            if (character is not ((>= '0' and <= '9') or ':' or ',' or '*'))
            {
                return false;
            }
        }

        return true;
    }

    private static DateTime ParseDate(string text)
    {
        string trimmed = text.Trim();
        string[] formats = ["d-MMM-yyyy", "dd-MMM-yyyy", "yyyy-MM-dd"];
        if (DateTime.TryParseExact(
            trimmed,
            formats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTime date))
        {
            return date;
        }

        throw new ImapSyntaxException("Invalid search date '" + trimmed + "'.");
    }

    private static long ParseNumber(string text, string key)
    {
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value >= 0)
        {
            return value;
        }

        throw new ImapSyntaxException("The search criterion '" + key + "' has an invalid number.");
    }

    private static bool Contains(string? value, string search)
    {
        return value is not null && value.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAny(IReadOnlyList<string> values, string search)
    {
        foreach (string value in values)
        {
            if (value.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsMetadata(Message message, string search)
    {
        if (Contains(message.Subject, search)
            || Contains(message.From, search)
            || Contains(message.ReplyTo, search)
            || Contains(message.MessageIdHeader, search)
            || ContainsAny(message.To, search)
            || ContainsAny(message.Cc, search)
            || ContainsAny(message.Bcc, search))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesHeader(Message message, string field, string value)
    {
        string normalized = field.Trim().ToUpperInvariant();
        string? headerValue = normalized switch
        {
            "FROM" => message.From,
            "TO" => string.Join(", ", message.To),
            "CC" => string.Join(", ", message.Cc),
            "BCC" => string.Join(", ", message.Bcc),
            "REPLY-TO" => message.ReplyTo,
            "SUBJECT" => message.Subject,
            "DATE" => ImapEnvelopeFormatter.FormatDate(message.DateUtc),
            "MESSAGE-ID" => message.MessageIdHeader,
            _ => null,
        };
        if (headerValue is null)
        {
            return false;
        }

        if (value.Length == 0)
        {
            return headerValue.Length > 0;
        }

        return headerValue.Contains(value, StringComparison.OrdinalIgnoreCase);
    }
}
