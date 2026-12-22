using MailBridge.Core.Domain;

namespace MailBridge.Protocols.Imap;

/// <summary>The snapshot and session flags of the currently selected mailbox.</summary>
internal sealed class ImapSelectedMailbox
{
    /// <summary>Initializes a new instance of the <see cref="ImapSelectedMailbox"/> class.</summary>
    /// <param name="folder">The selected folder.</param>
    /// <param name="messages">The non-deleted messages in the folder, in sequence order.</param>
    /// <param name="readOnly">Whether the mailbox was selected with EXAMINE.</param>
    public ImapSelectedMailbox(Folder folder, List<Message> messages, bool readOnly)
    {
        Folder = folder;
        Messages = messages;
        ReadOnly = readOnly;
        UidValidity = folder.UidValidity == 0 ? 1 : folder.UidValidity;
        uint highestUid = messages.Count == 0 ? 0 : messages.Max(static message => message.LocalUid);
        if (folder.UidNext > 0)
        {
            UidNext = folder.UidNext;
        }
        else
        {
            UidNext = highestUid == uint.MaxValue ? highestUid : highestUid + 1;
            if (UidNext == 0)
            {
                UidNext = 1;
            }
        }
    }

    /// <summary>The selected folder.</summary>
    public Folder Folder { get; }

    /// <summary>The messages in sequence order. Sequence number is the index plus one.</summary>
    public List<Message> Messages { get; set; }

    /// <summary>Whether the mailbox is read only.</summary>
    public bool ReadOnly { get; }

    /// <summary>The mailbox UIDVALIDITY.</summary>
    public uint UidValidity { get; }

    /// <summary>The next UID to be assigned in the mailbox.</summary>
    public uint UidNext { get; set; }

    /// <summary>Messages flagged <c>\Deleted</c> in this session.</summary>
    public HashSet<Guid> Deleted { get; } = [];

    /// <summary>Messages flagged <c>\Answered</c> in this session.</summary>
    public HashSet<Guid> Answered { get; } = [];

    /// <summary>Messages flagged <c>\Draft</c> in this session.</summary>
    public HashSet<Guid> Draft { get; } = [];

    /// <summary>Custom keywords per message.</summary>
    public Dictionary<Guid, HashSet<string>> Keywords { get; } = [];

    /// <summary>The standard flags advertised by SELECT.</summary>
    public static IReadOnlyList<string> StandardFlags { get; } =
    [
        "\\Answered",
        "\\Flagged",
        "\\Deleted",
        "\\Seen",
        "\\Draft",
    ];

    /// <summary>Determines whether a message is seen, honouring a pending local read state.</summary>
    /// <param name="message">The message.</param>
    /// <returns>Whether the message has the <c>\Seen</c> flag.</returns>
    public static bool IsSeen(Message message)
    {
        return message.PendingRead ?? message.IsRead;
    }

    /// <summary>Determines whether a message is flagged, honouring a pending local flag state.</summary>
    /// <param name="message">The message.</param>
    /// <returns>Whether the message has the <c>\Flagged</c> flag.</returns>
    public static bool IsFlagged(Message message)
    {
        return message.PendingFlagged ?? message.IsFlagged;
    }

    /// <summary>Determines whether a message has a named flag or keyword.</summary>
    /// <param name="message">The message.</param>
    /// <param name="flag">The flag or keyword name.</param>
    /// <returns>Whether the flag is set.</returns>
    public bool HasFlag(Message message, string flag)
    {
        return flag.ToUpperInvariant() switch
        {
            "\\SEEN" => IsSeen(message),
            "\\FLAGGED" => IsFlagged(message),
            "\\DELETED" => Deleted.Contains(message.Id),
            "\\ANSWERED" => Answered.Contains(message.Id),
            "\\DRAFT" => Draft.Contains(message.Id),
            "\\RECENT" => false,
            _ => Keywords.TryGetValue(message.Id, out HashSet<string>? set) && set.Contains(flag),
        };
    }

    /// <summary>Lists the flags and keywords set on a message.</summary>
    /// <param name="message">The message.</param>
    /// <returns>The flag names.</returns>
    public List<string> GetFlags(Message message)
    {
        List<string> flags = [];
        if (IsSeen(message))
        {
            flags.Add("\\Seen");
        }

        if (IsFlagged(message))
        {
            flags.Add("\\Flagged");
        }

        if (Deleted.Contains(message.Id))
        {
            flags.Add("\\Deleted");
        }

        if (Answered.Contains(message.Id))
        {
            flags.Add("\\Answered");
        }

        if (Draft.Contains(message.Id))
        {
            flags.Add("\\Draft");
        }

        if (Keywords.TryGetValue(message.Id, out HashSet<string>? keywords))
        {
            flags.AddRange(keywords.OrderBy(static value => value, StringComparer.OrdinalIgnoreCase));
        }

        return flags;
    }

    /// <summary>Formats the flags of a message as an IMAP flag list.</summary>
    /// <param name="message">The message.</param>
    /// <returns>The parenthesized flag list.</returns>
    public string FormatFlags(Message message)
    {
        List<string> flags = GetFlags(message);
        return flags.Count == 0 ? "()" : "(" + string.Join(' ', flags) + ")";
    }

    /// <summary>
    /// Applies a STORE change to the session flags. The persisted read and flagged state is returned for the
    /// caller to write through the store.
    /// </summary>
    /// <param name="message">The message to update.</param>
    /// <param name="mode">The store mode: <c>FLAGS</c>, <c>+FLAGS</c> or <c>-FLAGS</c>.</param>
    /// <param name="flags">The flags supplied by the client.</param>
    /// <param name="newSeen">Whether the resulting <c>\Seen</c> state differs from the stored state.</param>
    /// <param name="newFlagged">Whether the resulting <c>\Flagged</c> state differs from the stored state.</param>
    /// <returns>The updated message with the persisted state when it changed; otherwise null.</returns>
    public Message? ApplyStore(
        Message message,
        string mode,
        IReadOnlyList<string> flags,
        out bool newSeen,
        out bool newFlagged)
    {
        bool seen = IsSeen(message);
        bool flagged = IsFlagged(message);
        newSeen = seen;
        newFlagged = flagged;

        if (string.Equals(mode, "FLAGS", StringComparison.OrdinalIgnoreCase))
        {
            newSeen = false;
            newFlagged = false;
            Deleted.Remove(message.Id);
            Answered.Remove(message.Id);
            Draft.Remove(message.Id);
            Keywords.Remove(message.Id);
        }

        bool add = !string.Equals(mode, "-FLAGS", StringComparison.OrdinalIgnoreCase);
        foreach (string rawFlag in flags)
        {
            string flag = rawFlag.Trim();
            if (flag.Length == 0)
            {
                continue;
            }

            switch (flag.ToUpperInvariant())
            {
                case "\\SEEN":
                    newSeen = add;
                    break;
                case "\\FLAGGED":
                    newFlagged = add;
                    break;
                case "\\DELETED":
                    if (add)
                    {
                        Deleted.Add(message.Id);
                    }
                    else
                    {
                        Deleted.Remove(message.Id);
                    }

                    break;
                case "\\ANSWERED":
                    if (add)
                    {
                        Answered.Add(message.Id);
                    }
                    else
                    {
                        Answered.Remove(message.Id);
                    }

                    break;
                case "\\DRAFT":
                    if (add)
                    {
                        Draft.Add(message.Id);
                    }
                    else
                    {
                        Draft.Remove(message.Id);
                    }

                    break;
                case "\\RECENT":
                    break;
                default:
                    if (add)
                    {
                        if (!Keywords.TryGetValue(message.Id, out HashSet<string>? set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            Keywords[message.Id] = set;
                        }

                        set.Add(flag);
                    }
                    else if (Keywords.TryGetValue(message.Id, out HashSet<string>? existing))
                    {
                        existing.Remove(flag);
                        if (existing.Count == 0)
                        {
                            Keywords.Remove(message.Id);
                        }
                    }

                    break;
            }
        }

        if (newSeen != seen || newFlagged != flagged)
        {
            return message with
            {
                IsRead = newSeen,
                PendingRead = newSeen != seen ? newSeen : message.PendingRead,
                IsFlagged = newFlagged,
                PendingFlagged = newFlagged != flagged ? newFlagged : message.PendingFlagged,
            };
        }

        return null;
    }
}
