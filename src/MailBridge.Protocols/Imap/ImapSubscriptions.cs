using System.Collections.Concurrent;

namespace MailBridge.Protocols.Imap;

/// <summary>Tracks which mailboxes an account has unsubscribed from for LSUB responses.</summary>
internal sealed class ImapSubscriptions
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _unsubscribed = new();

    /// <summary>Determines whether a mailbox is unsubscribed for an account.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="fullName">The mailbox full name.</param>
    /// <returns>Whether the mailbox is unsubscribed.</returns>
    public bool IsUnsubscribed(Guid accountId, string fullName)
    {
        return _unsubscribed.TryGetValue(accountId, out ConcurrentDictionary<string, byte>? names)
            && names.ContainsKey(fullName);
    }

    /// <summary>Marks a mailbox as subscribed, undoing an earlier unsubscribe.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="fullName">The mailbox full name.</param>
    public void Subscribe(Guid accountId, string fullName)
    {
        if (_unsubscribed.TryGetValue(accountId, out ConcurrentDictionary<string, byte>? names))
        {
            names.TryRemove(fullName, out _);
        }
    }

    /// <summary>Marks a mailbox as unsubscribed.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="fullName">The mailbox full name.</param>
    public void Unsubscribe(Guid accountId, string fullName)
    {
        ConcurrentDictionary<string, byte> names = _unsubscribed.GetOrAdd(
            accountId,
            static _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        names.TryAdd(fullName, 0);
    }
}
