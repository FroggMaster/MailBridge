using MailBridge.Core.Domain;

namespace MailBridge.Core.Abstractions;

/// <summary>The archive of stored mail, and the state that goes with it.</summary>
public interface IMailStore
{
    /// <summary>Opens the store and applies any pending schema migrations.</summary>
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>Lists the accounts.</summary>
    Task<IReadOnlyList<Account>> ListAccountsAsync(CancellationToken cancellationToken);

    /// <summary>Finds an account by its address.</summary>
    Task<Account?> FindAccountByAddressAsync(string address, CancellationToken cancellationToken);

    /// <summary>Finds an account by its identifier.</summary>
    Task<Account?> GetAccountAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Adds an account.</summary>
    Task<Account> AddAccountAsync(Account account, CancellationToken cancellationToken);

    /// <summary>Updates an account.</summary>
    Task UpdateAccountAsync(Account account, CancellationToken cancellationToken);

    /// <summary>Removes an account. The stored mail is not removed with it.</summary>
    Task RemoveAccountAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Lists the folders of an account, ordered by their full path.</summary>
    Task<IReadOnlyList<Folder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Finds a folder by the provider's identifier.</summary>
    Task<Folder?> FindFolderByProviderIdAsync(Guid accountId, string providerFolderId, CancellationToken cancellationToken);

    /// <summary>Adds a folder, or updates it if it is already known.</summary>
    Task<Folder> UpsertFolderAsync(Folder folder, CancellationToken cancellationToken);

    /// <summary>Lists the messages of a folder that are not locally deleted, oldest first.</summary>
    Task<IReadOnlyList<Message>> ListMessagesAsync(Guid folderId, CancellationToken cancellationToken);

    /// <summary>Lists up to the requested number of messages of a folder that are not locally deleted, oldest first.</summary>
    Task<IReadOnlyList<Message>> ListMessagesAsync(Guid folderId, int limit, CancellationToken cancellationToken);

    /// <summary>Counts the messages of a folder that are not locally deleted.</summary>
    Task<int> CountMessagesAsync(Guid folderId, CancellationToken cancellationToken);

    /// <summary>Counts the unread messages of a folder that are not locally deleted.</summary>
    Task<int> CountUnreadMessagesAsync(Guid folderId, CancellationToken cancellationToken);

    /// <summary>Lists the non-deleted messages of an account that have a pending read or flagged change, oldest first.</summary>
    /// <param name="accountId">The account whose messages are listed.</param>
    /// <param name="limit">The maximum number of messages.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The messages with pending changes, ordered by first seen time and identifier.</returns>
    Task<IReadOnlyList<Message>> ListPendingMessageStatesAsync(Guid accountId, int limit, CancellationToken cancellationToken);

    /// <summary>Finds a message by the provider's identifier within a folder.</summary>
    Task<Message?> FindMessageAsync(Guid folderId, string providerMessageId, CancellationToken cancellationToken);

    /// <summary>Finds a message by its local UID within a folder.</summary>
    Task<Message?> FindMessageByUidAsync(Guid folderId, uint localUid, CancellationToken cancellationToken);

    /// <summary>Stores a message, allocating a local UID if it does not have one.</summary>
    Task<Message> UpsertMessageAsync(Message message, CancellationToken cancellationToken);

    /// <summary>Updates the stored state of a message.</summary>
    Task UpdateMessageAsync(Message message, CancellationToken cancellationToken);

    /// <summary>Reconciles provider read and flag state without overwriting newer pending local changes.</summary>
    Task<bool> ReconcileProviderMessageStateAsync(
        Guid messageId,
        bool providerRead,
        bool providerFlagged,
        CancellationToken cancellationToken);

    /// <summary>Lists the attachments of a message.</summary>
    Task<IReadOnlyList<Attachment>> ListAttachmentsAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>Stores an attachment.</summary>
    Task<Attachment> UpsertAttachmentAsync(Attachment attachment, CancellationToken cancellationToken);

    /// <summary>Allocates the next local UID of a folder.</summary>
    Task<uint> AllocateUidAsync(Guid folderId, CancellationToken cancellationToken);

    /// <summary>Reads the stored bytes of a message.</summary>
    Task<Stream> OpenMessageContentAsync(Message message, CancellationToken cancellationToken);

    /// <summary>Adds a message to the outgoing queue.</summary>
    Task<OutgoingMessage> EnqueueOutgoingAsync(OutgoingMessage message, CancellationToken cancellationToken);

    /// <summary>Lists the outgoing messages in a state, oldest first.</summary>
    Task<IReadOnlyList<OutgoingMessage>> ListOutgoingAsync(OutgoingState? state, int limit, CancellationToken cancellationToken);

    /// <summary>Counts outgoing messages in the supplied states.</summary>
    Task<int> CountOutgoingAsync(IReadOnlyCollection<OutgoingState> states, CancellationToken cancellationToken);

    /// <summary>Updates an outgoing message.</summary>
    Task UpdateOutgoingAsync(OutgoingMessage message, CancellationToken cancellationToken);

    /// <summary>Reads the stored bytes of an outgoing message.</summary>
    Task<Stream> OpenOutgoingContentAsync(OutgoingMessage message, CancellationToken cancellationToken);

    /// <summary>Records the delivery state of a forwarded message.</summary>
    Task RecordForwardDeliveryAsync(Guid messageId, Guid ruleId, Guid destinationId, string state, CancellationToken cancellationToken);

    /// <summary>Lists the forwarding rules of an account.</summary>
    Task<IReadOnlyList<ForwardingRule>> ListForwardingRulesAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Adds or updates a forwarding rule.</summary>
    Task<ForwardingRule> UpsertForwardingRuleAsync(ForwardingRule rule, CancellationToken cancellationToken);

    /// <summary>Lists the environment variables stored for an account, ordered by name, without their values.</summary>
    Task<IReadOnlyList<AccountEnvironmentEntry>> ListAccountEnvironmentAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Sets or replaces an environment variable for an account.</summary>
    Task SetAccountEnvironmentAsync(Guid accountId, string name, string value, CancellationToken cancellationToken);

    /// <summary>Removes an environment variable from an account.</summary>
    /// <returns>Whether a variable with that name existed.</returns>
    Task<bool> RemoveAccountEnvironmentAsync(Guid accountId, string name, CancellationToken cancellationToken);

    /// <summary>Reads the decrypted value of an environment variable, or null when it is not set or cannot be decrypted.</summary>
    Task<string?> GetAccountEnvironmentValueAsync(Guid accountId, string name, CancellationToken cancellationToken);
}
