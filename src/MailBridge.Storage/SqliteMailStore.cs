using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using Microsoft.Data.Sqlite;

namespace MailBridge.Storage;

/// <summary>
/// SQLite backed implementation of <see cref="IMailStore"/>. One connection is opened per operation,
/// and every operation runs with WAL, foreign keys, a five second busy timeout and full synchronous durability.
/// </summary>
public sealed class SqliteMailStore : IMailStore, IPendingStateTrackingStore
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
    private const int MaxAttempts = 10;
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    private const string AccountColumns =
        "id, display_name, address, provider_id, enabled, paused, created_utc, last_human_login_utc, "
        + "local_password_hash, local_password_salt, local_password_iterations";

    private const string FolderColumns =
        "id, account_id, provider_folder_id, name, full_name, type, flags_json, is_system_folder, "
        + "pop3_include, is_virtual, parent_id, uid_validity, uid_next, total_messages, unread_messages";

    private const string MessageColumns =
        "id, account_id, folder_id, provider_message_id, local_uid, subject, from_address, "
        + "to_addresses_json, cc_addresses_json, bcc_addresses_json, reply_to, message_id_header, "
        + "date_utc, internal_date_utc, size_bytes, is_read, is_flagged, pending_read, pending_flagged, "
        + "ingest_state, fidelity, content_hash, envelope, body_structure, is_locally_deleted, "
        + "first_seen_utc, last_seen_utc";

    private const string MessageColumnsAliased =
        "m.id, m.account_id, m.folder_id, m.provider_message_id, m.local_uid, m.subject, m.from_address, "
        + "m.to_addresses_json, m.cc_addresses_json, m.bcc_addresses_json, m.reply_to, m.message_id_header, "
        + "m.date_utc, m.internal_date_utc, m.size_bytes, m.is_read, m.is_flagged, m.pending_read, m.pending_flagged, "
        + "m.ingest_state, m.fidelity, m.content_hash, m.envelope, m.body_structure, m.is_locally_deleted, "
        + "m.first_seen_utc, m.last_seen_utc";

    private const string AttachmentColumns =
        "id, message_id, provider_attachment_id, file_name, content_type, size_bytes, content_id, "
        + "is_inline, content_hash";

    private const string OutgoingColumns =
        "id, account_id, from_address, to_addresses_json, cc_addresses_json, bcc_addresses_json, "
        + "subject, content_hash, size_bytes, state, attempts, next_attempt_utc, created_utc, "
        + "last_error, submission_id";

    private const string ForwardingRuleColumns =
        "id, account_id, name, enabled, priority, activated_utc, match_json, exclude_json, destinations_json";

    private const string UpsertAccountSql = """
        INSERT INTO accounts (
            id, display_name, address, provider_id, enabled, paused, created_utc,
            last_human_login_utc, local_password_hash, local_password_salt, local_password_iterations)
        VALUES (
            @id, @display_name, @address, @provider_id, @enabled, @paused, @created_utc,
            @last_human_login_utc, @local_password_hash, @local_password_salt, @local_password_iterations)
        ON CONFLICT (id) DO UPDATE SET
            display_name = excluded.display_name,
            address = excluded.address,
            provider_id = excluded.provider_id,
            enabled = excluded.enabled,
            paused = excluded.paused,
            created_utc = excluded.created_utc,
            last_human_login_utc = excluded.last_human_login_utc,
            local_password_hash = excluded.local_password_hash,
            local_password_salt = excluded.local_password_salt,
            local_password_iterations = excluded.local_password_iterations;
        """;

    private const string UpdateAccountSql = """
        UPDATE accounts SET
            display_name = @display_name,
            address = @address,
            provider_id = @provider_id,
            enabled = @enabled,
            paused = @paused,
            created_utc = @created_utc,
            last_human_login_utc = @last_human_login_utc,
            local_password_hash = @local_password_hash,
            local_password_salt = @local_password_salt,
            local_password_iterations = @local_password_iterations
        WHERE id = @id;
        """;

    private const string UpsertFolderSql = """
        INSERT INTO folders (
            id, account_id, provider_folder_id, name, full_name, type, flags_json,
            is_system_folder, pop3_include, is_virtual, parent_id, uid_validity, uid_next,
            total_messages, unread_messages)
        VALUES (
            @id, @account_id, @provider_folder_id, @name, @full_name, @type, @flags_json,
            @is_system_folder, @pop3_include, @is_virtual, @parent_id, @uid_validity, @uid_next,
            @total_messages, @unread_messages)
        ON CONFLICT (id) DO UPDATE SET
            account_id = excluded.account_id,
            provider_folder_id = excluded.provider_folder_id,
            name = excluded.name,
            full_name = excluded.full_name,
            type = excluded.type,
            flags_json = excluded.flags_json,
            is_system_folder = excluded.is_system_folder,
            pop3_include = excluded.pop3_include,
            is_virtual = excluded.is_virtual,
            parent_id = excluded.parent_id,
            uid_validity = excluded.uid_validity,
            uid_next = MAX(uid_next, excluded.uid_next),
            total_messages = excluded.total_messages,
            unread_messages = excluded.unread_messages;
        """;

    private const string UpsertMessageSql = """
        INSERT INTO messages (
            id, account_id, folder_id, provider_message_id, local_uid, subject, from_address,
            to_addresses_json, cc_addresses_json, bcc_addresses_json, reply_to, message_id_header,
            date_utc, internal_date_utc, size_bytes, is_read, is_flagged, pending_read, pending_flagged,
            ingest_state, fidelity, content_hash, envelope, body_structure, is_locally_deleted,
            first_seen_utc, last_seen_utc)
        VALUES (
            @id, @account_id, @folder_id, @provider_message_id, @local_uid, @subject, @from_address,
            @to_addresses_json, @cc_addresses_json, @bcc_addresses_json, @reply_to, @message_id_header,
            @date_utc, @internal_date_utc, @size_bytes, @is_read, @is_flagged, @pending_read, @pending_flagged,
            @ingest_state, @fidelity, @content_hash, @envelope, @body_structure, @is_locally_deleted,
            @first_seen_utc, @last_seen_utc)
        ON CONFLICT (id) DO UPDATE SET
            account_id = excluded.account_id,
            folder_id = excluded.folder_id,
            provider_message_id = excluded.provider_message_id,
            local_uid = excluded.local_uid,
            subject = excluded.subject,
            from_address = excluded.from_address,
            to_addresses_json = excluded.to_addresses_json,
            cc_addresses_json = excluded.cc_addresses_json,
            bcc_addresses_json = excluded.bcc_addresses_json,
            reply_to = excluded.reply_to,
            message_id_header = excluded.message_id_header,
            date_utc = excluded.date_utc,
            internal_date_utc = excluded.internal_date_utc,
            size_bytes = excluded.size_bytes,
            is_read = excluded.is_read,
            is_flagged = excluded.is_flagged,
            pending_read = excluded.pending_read,
            pending_flagged = excluded.pending_flagged,
            pushed_read = CASE WHEN @pending_read IS NOT NULL AND pending_read = @pending_read THEN pushed_read ELSE NULL END,
            pushed_flagged = CASE WHEN @pending_flagged IS NOT NULL AND pending_flagged = @pending_flagged THEN pushed_flagged ELSE NULL END,
            ingest_state = excluded.ingest_state,
            fidelity = excluded.fidelity,
            content_hash = excluded.content_hash,
            envelope = excluded.envelope,
            body_structure = excluded.body_structure,
            is_locally_deleted = excluded.is_locally_deleted,
            first_seen_utc = excluded.first_seen_utc,
            last_seen_utc = excluded.last_seen_utc;
        """;

    private const string UpdateMessageSql = """
        UPDATE messages SET
            account_id = @account_id,
            folder_id = @folder_id,
            provider_message_id = @provider_message_id,
            local_uid = @local_uid,
            subject = @subject,
            from_address = @from_address,
            to_addresses_json = @to_addresses_json,
            cc_addresses_json = @cc_addresses_json,
            bcc_addresses_json = @bcc_addresses_json,
            reply_to = @reply_to,
            message_id_header = @message_id_header,
            date_utc = @date_utc,
            internal_date_utc = @internal_date_utc,
            size_bytes = @size_bytes,
            is_read = @is_read,
            is_flagged = @is_flagged,
            pending_read = @pending_read,
            pending_flagged = @pending_flagged,
            pushed_read = CASE WHEN @pending_read IS NOT NULL AND pending_read = @pending_read THEN pushed_read ELSE NULL END,
            pushed_flagged = CASE WHEN @pending_flagged IS NOT NULL AND pending_flagged = @pending_flagged THEN pushed_flagged ELSE NULL END,
            ingest_state = @ingest_state,
            fidelity = @fidelity,
            content_hash = @content_hash,
            envelope = @envelope,
            body_structure = @body_structure,
            is_locally_deleted = @is_locally_deleted,
            first_seen_utc = @first_seen_utc,
            last_seen_utc = @last_seen_utc
        WHERE id = @id;
        """;

    private const string UpsertAttachmentSql = """
        INSERT INTO attachments (
            id, message_id, provider_attachment_id, file_name, content_type, size_bytes,
            content_id, is_inline, content_hash)
        VALUES (
            @id, @message_id, @provider_attachment_id, @file_name, @content_type, @size_bytes,
            @content_id, @is_inline, @content_hash)
        ON CONFLICT (id) DO UPDATE SET
            message_id = excluded.message_id,
            provider_attachment_id = excluded.provider_attachment_id,
            file_name = excluded.file_name,
            content_type = excluded.content_type,
            size_bytes = excluded.size_bytes,
            content_id = excluded.content_id,
            is_inline = excluded.is_inline,
            content_hash = excluded.content_hash;
        """;

    private const string UpsertOutgoingSql = """
        INSERT INTO outgoing_queue (
            id, account_id, from_address, to_addresses_json, cc_addresses_json, bcc_addresses_json,
            subject, content_hash, size_bytes, state, attempts, next_attempt_utc, created_utc,
            last_error, submission_id)
        VALUES (
            @id, @account_id, @from_address, @to_addresses_json, @cc_addresses_json, @bcc_addresses_json,
            @subject, @content_hash, @size_bytes, @state, @attempts, @next_attempt_utc, @created_utc,
            @last_error, @submission_id)
        ON CONFLICT (id) DO UPDATE SET
            account_id = excluded.account_id,
            from_address = excluded.from_address,
            to_addresses_json = excluded.to_addresses_json,
            cc_addresses_json = excluded.cc_addresses_json,
            bcc_addresses_json = excluded.bcc_addresses_json,
            subject = excluded.subject,
            content_hash = excluded.content_hash,
            size_bytes = excluded.size_bytes,
            state = excluded.state,
            attempts = excluded.attempts,
            next_attempt_utc = excluded.next_attempt_utc,
            created_utc = excluded.created_utc,
            last_error = excluded.last_error,
            submission_id = excluded.submission_id;
        """;

    private const string UpdateOutgoingSql = """
        UPDATE outgoing_queue SET
            account_id = @account_id,
            from_address = @from_address,
            to_addresses_json = @to_addresses_json,
            cc_addresses_json = @cc_addresses_json,
            bcc_addresses_json = @bcc_addresses_json,
            subject = @subject,
            content_hash = @content_hash,
            size_bytes = @size_bytes,
            state = @state,
            attempts = @attempts,
            next_attempt_utc = @next_attempt_utc,
            created_utc = @created_utc,
            last_error = @last_error,
            submission_id = @submission_id
        WHERE id = @id;
        """;

    private const string UpsertForwardingRuleSql = """
        INSERT INTO forwarding_rules (
            id, account_id, name, enabled, priority, activated_utc, match_json, exclude_json, destinations_json)
        VALUES (
            @id, @account_id, @name, @enabled, @priority, @activated_utc, @match_json, @exclude_json, @destinations_json)
        ON CONFLICT (id) DO UPDATE SET
            account_id = excluded.account_id,
            name = excluded.name,
            enabled = excluded.enabled,
            priority = excluded.priority,
            activated_utc = excluded.activated_utc,
            match_json = excluded.match_json,
            exclude_json = excluded.exclude_json,
            destinations_json = excluded.destinations_json;
        """;

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.General)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly BlobStore _blobs;
    private readonly AccountSecretProtector _secretProtector;

    /// <summary>Initializes a store that uses the given metadata database and payload store.</summary>
    /// <param name="databasePath">The path of the SQLite metadata database.</param>
    /// <param name="blobs">The payload store the message and outgoing content is read from.</param>
    public SqliteMailStore(string databasePath, BlobStore blobs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(blobs);
        _databasePath = Path.GetFullPath(databasePath);
        _blobs = blobs;
        string databaseDirectory = Path.GetDirectoryName(_databasePath)
            ?? throw new MailStoreException("SqliteMailStore: the database path '" + databasePath + "' has no directory.");
        _secretProtector = new AccountSecretProtector(Path.Combine(databaseDirectory, "secrets", "account-secrets.key"));
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = _databasePath,
            Cache = SqliteCacheMode.Shared,
        };
        _connectionString = builder.ToString();
    }

    /// <summary>Initializes a store that uses the given metadata database and payload root directory.</summary>
    /// <param name="databasePath">The path of the SQLite metadata database.</param>
    /// <param name="blobRoot">The root directory of the payload store.</param>
    public SqliteMailStore(string databasePath, string blobRoot)
        : this(databasePath, new BlobStore(blobRoot))
    {
    }

    /// <summary>The payload store used for message and outgoing content.</summary>
    public BlobStore Blobs => _blobs;

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        // A restore can replace the secrets key file underneath a long-lived store, so always re-read it.
        _secretProtector.ResetKeyCache();
        string? directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await RunAsync(
            "InitializeAsync",
            async (connection, ct) =>
            {
                await VerifyQuickCheckAsync(connection, ct).ConfigureAwait(false);
                await new MigrationRunner().ApplyAsync(connection, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Account>> ListAccountsAsync(CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<Account>>(
            "ListAccountsAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + AccountColumns + " FROM accounts ORDER BY address, id;");
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<Account> accounts = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    accounts.Add(ReadAccount(reader));
                }

                return accounts;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Account?> FindAccountByAddressAsync(string address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        return RunAsync<Account?>(
            "FindAccountByAddressAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + AccountColumns + " FROM accounts WHERE address = @address COLLATE NOCASE LIMIT 1;");
                Bind(command, "@address", address);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAccount(reader) : null;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Account?> GetAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        return RunAsync<Account?>(
            "GetAccountAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + AccountColumns + " FROM accounts WHERE id = @id LIMIT 1;");
                Bind(command, "@id", FormatId(accountId));
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAccount(reader) : null;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Account> AddAccountAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return RunAsync(
            "AddAccountAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                await using (SqliteCommand insert = CreateCommand(connection, transaction, UpsertAccountSql))
                {
                    BindAccount(insert, account);
                    await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                Account stored = await FindAccountCoreAsync(connection, transaction, account.Id, ct).ConfigureAwait(false)
                    ?? throw new MailStoreException("AddAccountAsync: account '" + FormatId(account.Id) + "' was not stored.");
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return stored;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task UpdateAccountAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return RunAsync(
            "UpdateAccountAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(connection, null, UpdateAccountSql);
                BindAccount(command, account);
                int rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (rows == 0)
                {
                    throw new MailStoreException("UpdateAccountAsync: account '" + FormatId(account.Id) + "' was not found.");
                }
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task RemoveAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        return RunAsync(
            "RemoveAccountAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(connection, null, "DELETE FROM accounts WHERE id = @id;");
                Bind(command, "@id", FormatId(accountId));
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Folder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<Folder>>(
            "ListFoldersAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + FolderColumns + " FROM folders WHERE account_id = @account_id "
                    + "ORDER BY full_name, provider_folder_id, id;");
                Bind(command, "@account_id", FormatId(accountId));
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<Folder> folders = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    folders.Add(ReadFolder(reader));
                }

                return folders;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Folder?> FindFolderByProviderIdAsync(Guid accountId, string providerFolderId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(providerFolderId);
        return RunAsync<Folder?>(
            "FindFolderByProviderIdAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + FolderColumns + " FROM folders "
                    + "WHERE account_id = @account_id AND provider_folder_id = @provider_folder_id LIMIT 1;");
                Bind(command, "@account_id", FormatId(accountId));
                Bind(command, "@provider_folder_id", providerFolderId);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadFolder(reader) : null;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Folder> UpsertFolderAsync(Folder folder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return RunAsync(
            "UpsertFolderAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                Guid targetId = folder.Id;
                await using (SqliteCommand find = CreateCommand(
                    connection,
                    transaction,
                    "SELECT id FROM folders WHERE account_id = @account_id AND provider_folder_id = @provider_folder_id LIMIT 1;"))
                {
                    Bind(find, "@account_id", FormatId(folder.AccountId));
                    Bind(find, "@provider_folder_id", folder.ProviderFolderId);
                    object? existing = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (existing is string existingId)
                    {
                        targetId = Guid.Parse(existingId);
                    }
                }

                await using (SqliteCommand upsert = CreateCommand(connection, transaction, UpsertFolderSql))
                {
                    BindFolder(upsert, targetId, folder);
                    await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                Folder stored = await FindFolderCoreAsync(connection, transaction, targetId, ct).ConfigureAwait(false)
                    ?? throw new MailStoreException("UpsertFolderAsync: folder '" + FormatId(targetId) + "' was not stored.");
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return stored;
            },
            cancellationToken);
    }

    /// <summary>Counts the stored attachments of an account, for the dashboard summary.</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The number of attachment rows belonging to the account's messages.</returns>
    public Task<int> CountAttachmentsAsync(Guid accountId, CancellationToken cancellationToken)
    {
        return RunAsync(
            "CountAttachmentsAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT COUNT(*) FROM attachments a JOIN messages m ON m.id = a.message_id WHERE m.account_id = @account_id;");
                Bind(command, "@account_id", FormatId(accountId));
                object? result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return result is long count ? (int)count : 0;
            },
            cancellationToken);
    }

    /// <summary>Lists the most recently stored messages across all folders, newest first, for the dashboard.</summary>
    /// <param name="limit">The maximum number of messages.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The most recently stored messages.</returns>
    public Task<IReadOnlyList<Message>> ListRecentMessagesAsync(int limit, CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<Message>>(
            "ListRecentMessagesAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + MessageColumns + " FROM messages WHERE is_locally_deleted = 0 ORDER BY first_seen_utc DESC, id LIMIT @limit;");
                Bind(command, "@limit", Math.Clamp(limit, 1, 200));
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<Message> messages = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    messages.Add(ReadMessage(reader));
                }

                return messages;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Message>> ListMessagesAsync(Guid folderId, CancellationToken cancellationToken)
    {
        return ListMessagesAsync(folderId, int.MaxValue, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Message>> ListMessagesAsync(Guid folderId, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return RunAsync<IReadOnlyList<Message>>(
            "ListMessagesAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + MessageColumns + " FROM messages "
                    + "WHERE folder_id = @folder_id AND is_locally_deleted = 0 ORDER BY local_uid LIMIT @limit;");
                Bind(command, "@folder_id", FormatId(folderId));
                Bind(command, "@limit", limit);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<Message> messages = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    messages.Add(ReadMessage(reader));
                }

                return messages;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> CountMessagesAsync(Guid folderId, CancellationToken cancellationToken)
    {
        return RunAsync(
            "CountMessagesAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT COUNT(*) FROM messages WHERE folder_id = @folder_id AND is_locally_deleted = 0;");
                Bind(command, "@folder_id", FormatId(folderId));
                object? value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> CountUnreadMessagesAsync(Guid folderId, CancellationToken cancellationToken)
    {
        return RunAsync(
            "CountUnreadMessagesAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT COUNT(*) FROM messages "
                    + "WHERE folder_id = @folder_id AND is_locally_deleted = 0 AND is_read = 0;");
                Bind(command, "@folder_id", FormatId(folderId));
                object? value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Message>> ListPendingMessageStatesAsync(Guid accountId, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return RunAsync<IReadOnlyList<Message>>(
            "ListPendingMessageStatesAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + MessageColumnsAliased + " FROM messages m "
                    + "JOIN folders f ON f.id = m.folder_id "
                    + "WHERE m.account_id = @account_id AND f.account_id = @account_id "
                    + "AND m.is_locally_deleted = 0 "
                    + "AND (m.pending_read IS NOT NULL OR m.pending_flagged IS NOT NULL) "
                    + "ORDER BY m.first_seen_utc, m.id LIMIT @limit;");
                Bind(command, "@account_id", FormatId(accountId));
                Bind(command, "@limit", limit);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<Message> messages = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    messages.Add(ReadMessage(reader));
                }

                return messages;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<PendingMessageState>> ListPendingMessageStatePushesAsync(
        Guid accountId,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return RunAsync<IReadOnlyList<PendingMessageState>>(
            "ListPendingMessageStatePushesAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + MessageColumnsAliased + ", m.pushed_read, m.pushed_flagged FROM messages m "
                    + "JOIN folders f ON f.id = m.folder_id "
                    + "WHERE m.account_id = @account_id AND f.account_id = @account_id "
                    + "AND m.is_locally_deleted = 0 "
                    + "AND (m.pending_read IS NOT NULL OR m.pending_flagged IS NOT NULL) "
                    + "ORDER BY m.first_seen_utc, m.id LIMIT @limit;");
                Bind(command, "@account_id", FormatId(accountId));
                Bind(command, "@limit", limit);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<PendingMessageState> messages = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    Message message = ReadMessage(reader);
                    bool? pushedRead = GetNullableBool(reader, "pushed_read");
                    bool? pushedFlagged = GetNullableBool(reader, "pushed_flagged");
                    messages.Add(new PendingMessageState(
                        message,
                        pushedRead is not null
                            && message.PendingRead is not null
                            && pushedRead == message.PendingRead,
                        pushedFlagged is not null
                            && message.PendingFlagged is not null
                            && pushedFlagged == message.PendingFlagged));
                }

                return messages;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> MarkPendingStatePushedAsync(
        Guid messageId,
        bool? readValue,
        bool? flaggedValue,
        CancellationToken cancellationToken)
    {
        return RunAsync(
            "MarkPendingStatePushedAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    """
                    UPDATE messages
                    SET pushed_read = CASE
                            WHEN @read_value IS NOT NULL AND pending_read = @read_value THEN @read_value
                            ELSE pushed_read END,
                        pushed_flagged = CASE
                            WHEN @flagged_value IS NOT NULL AND pending_flagged = @flagged_value THEN @flagged_value
                            ELSE pushed_flagged END
                    WHERE id = @id
                      AND ((@read_value IS NOT NULL AND pending_read = @read_value)
                        OR (@flagged_value IS NOT NULL AND pending_flagged = @flagged_value));
                    """);
                Bind(command, "@id", FormatId(messageId));
                Bind(command, "@read_value", ToDbValue(readValue));
                Bind(command, "@flagged_value", ToDbValue(flaggedValue));
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Message?> FindMessageAsync(Guid folderId, string providerMessageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(providerMessageId);
        return RunAsync<Message?>(
            "FindMessageAsync",
            (connection, ct) => FindMessageCoreAsync(connection, null, folderId, providerMessageId, ct),
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Message?> FindMessageByUidAsync(Guid folderId, uint localUid, CancellationToken cancellationToken)
    {
        return RunAsync<Message?>(
            "FindMessageByUidAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + MessageColumns + " FROM messages WHERE folder_id = @folder_id AND local_uid = @local_uid LIMIT 1;");
                Bind(command, "@folder_id", FormatId(folderId));
                Bind(command, "@local_uid", (long)localUid);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMessage(reader) : null;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Message> UpsertMessageAsync(Message message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RunAsync(
            "UpsertMessageAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

                Message? existing = await FindMessageCoreAsync(
                    connection,
                    transaction,
                    message.FolderId,
                    message.ProviderMessageId,
                    ct).ConfigureAwait(false);
                existing ??= await FindMessageByIdCoreAsync(connection, transaction, message.Id, ct).ConfigureAwait(false);

                Guid targetId = existing?.Id ?? message.Id;
                uint localUid;
                if (message.LocalUid != 0)
                {
                    localUid = message.LocalUid;
                }
                else if (existing is not null)
                {
                    localUid = existing.LocalUid;
                }
                else
                {
                    localUid = await AllocateUidCoreAsync(connection, transaction, message.FolderId, "UpsertMessageAsync", ct)
                        .ConfigureAwait(false);
                }

                await using (SqliteCommand upsert = CreateCommand(connection, transaction, UpsertMessageSql))
                {
                    BindMessage(upsert, targetId, localUid, message);
                    await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await AdjustBlobReferencesAsync(
                    connection,
                    transaction,
                    message.AccountId,
                    existing?.ContentHash,
                    message.AccountId,
                    message.ContentHash,
                    message.SizeBytes,
                    ct).ConfigureAwait(false);

                Message stored = await FindMessageByIdCoreAsync(connection, transaction, targetId, ct).ConfigureAwait(false)
                    ?? throw new MailStoreException("UpsertMessageAsync: message '" + FormatId(targetId) + "' was not stored.");
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return stored;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task UpdateMessageAsync(Message message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RunAsync(
            "UpdateMessageAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                Guid oldAccountId;
                string oldContentHash;
                await using (SqliteCommand find = CreateCommand(
                    connection,
                    transaction,
                    "SELECT account_id, content_hash FROM messages WHERE id = @id LIMIT 1;"))
                {
                    Bind(find, "@id", FormatId(message.Id));
                    await using SqliteDataReader reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        throw new MailStoreException("UpdateMessageAsync: message '" + FormatId(message.Id) + "' was not found.");
                    }

                    oldAccountId = Guid.Parse(reader.GetString(0));
                    oldContentHash = reader.GetString(1);
                }

                await using (SqliteCommand update = CreateCommand(connection, transaction, UpdateMessageSql))
                {
                    BindMessage(update, message.Id, message.LocalUid, message);
                    await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await AdjustBlobReferencesAsync(
                    connection,
                    transaction,
                    oldAccountId,
                    oldContentHash,
                    message.AccountId,
                    message.ContentHash,
                    message.SizeBytes,
                    ct).ConfigureAwait(false);

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Attachment>> ListAttachmentsAsync(Guid messageId, CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<Attachment>>(
            "ListAttachmentsAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + AttachmentColumns + " FROM attachments WHERE message_id = @message_id "
                    + "ORDER BY provider_attachment_id, id;");
                Bind(command, "@message_id", FormatId(messageId));
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<Attachment> attachments = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    attachments.Add(ReadAttachment(reader));
                }

                return attachments;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Attachment> UpsertAttachmentAsync(Attachment attachment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        return RunAsync(
            "UpsertAttachmentAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                Guid targetId = attachment.Id;
                await using (SqliteCommand find = CreateCommand(
                    connection,
                    transaction,
                    "SELECT id FROM attachments WHERE message_id = @message_id AND provider_attachment_id = @provider_attachment_id LIMIT 1;"))
                {
                    Bind(find, "@message_id", FormatId(attachment.MessageId));
                    Bind(find, "@provider_attachment_id", attachment.ProviderAttachmentId);
                    object? existing = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (existing is string existingId)
                    {
                        targetId = Guid.Parse(existingId);
                    }
                }

                await using (SqliteCommand upsert = CreateCommand(connection, transaction, UpsertAttachmentSql))
                {
                    BindAttachment(upsert, targetId, attachment);
                    await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                Attachment stored;
                await using (SqliteCommand select = CreateCommand(
                    connection,
                    transaction,
                    "SELECT " + AttachmentColumns + " FROM attachments WHERE id = @id LIMIT 1;"))
                {
                    Bind(select, "@id", FormatId(targetId));
                    await using SqliteDataReader reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    stored = await reader.ReadAsync(ct).ConfigureAwait(false)
                        ? ReadAttachment(reader)
                        : throw new MailStoreException("UpsertAttachmentAsync: attachment '" + FormatId(targetId) + "' was not stored.");
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return stored;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<uint> AllocateUidAsync(Guid folderId, CancellationToken cancellationToken)
    {
        return RunAsync(
            "AllocateUidAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                uint uid = await AllocateUidCoreAsync(connection, transaction, folderId, "AllocateUidAsync", ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return uid;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Stream> OpenMessageContentAsync(Message message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return OpenContentAsync("OpenMessageContentAsync", message.AccountId, message.ContentHash, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<OutgoingMessage> EnqueueOutgoingAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RunAsync(
            "EnqueueOutgoingAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                await using (SqliteCommand upsert = CreateCommand(connection, transaction, UpsertOutgoingSql))
                {
                    BindOutgoing(upsert, message);
                    await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                OutgoingMessage stored = await FindOutgoingCoreAsync(connection, transaction, message.Id, ct).ConfigureAwait(false)
                    ?? throw new MailStoreException("EnqueueOutgoingAsync: outgoing message '" + FormatId(message.Id) + "' was not stored.");
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return stored;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<OutgoingMessage>> ListOutgoingAsync(OutgoingState? state, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return RunAsync<IReadOnlyList<OutgoingMessage>>(
            "ListOutgoingAsync",
            async (connection, ct) =>
            {
                string filter = state.HasValue ? "WHERE state = @state " : string.Empty;
                // Retries are selected by due time: a missing next attempt is due immediately, and an
                // earlier due time sorts first so not-yet-due retries cannot fill the page and starve
                // the ones that are due.
                string orderBy = state == OutgoingState.RetryScheduled
                    ? "ORDER BY COALESCE(next_attempt_utc, ''), created_utc, id "
                    : "ORDER BY created_utc, id ";
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + OutgoingColumns + " FROM outgoing_queue " + filter
                    + orderBy + "LIMIT @limit;");
                if (state.HasValue)
                {
                    Bind(command, "@state", state.Value.ToString());
                }

                Bind(command, "@limit", limit);
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<OutgoingMessage> messages = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    messages.Add(ReadOutgoingMessage(reader));
                }

                return messages;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> ReconcileProviderMessageStateAsync(
        Guid messageId,
        bool providerRead,
        bool providerFlagged,
        CancellationToken cancellationToken)
    {
        return RunAsync(
            "ReconcileProviderMessageStateAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    """
                    UPDATE messages
                    SET is_read = CASE
                            WHEN pending_read IS NULL
                                OR pending_read = @provider_read
                                OR (pushed_read IS NOT NULL AND pushed_read = pending_read)
                            THEN @provider_read
                            ELSE is_read END,
                        pending_read = CASE
                            WHEN pending_read IS NULL
                                OR pending_read = @provider_read
                                OR (pushed_read IS NOT NULL AND pushed_read = pending_read)
                            THEN NULL
                            ELSE pending_read END,
                        pushed_read = CASE
                            WHEN pending_read IS NULL
                                OR pending_read = @provider_read
                                OR (pushed_read IS NOT NULL AND pushed_read = pending_read)
                            THEN NULL
                            ELSE pushed_read END,
                        is_flagged = CASE
                            WHEN pending_flagged IS NULL
                                OR pending_flagged = @provider_flagged
                                OR (pushed_flagged IS NOT NULL AND pushed_flagged = pending_flagged)
                            THEN @provider_flagged
                            ELSE is_flagged END,
                        pending_flagged = CASE
                            WHEN pending_flagged IS NULL
                                OR pending_flagged = @provider_flagged
                                OR (pushed_flagged IS NOT NULL AND pushed_flagged = pending_flagged)
                            THEN NULL
                            ELSE pending_flagged END,
                        pushed_flagged = CASE
                            WHEN pending_flagged IS NULL
                                OR pending_flagged = @provider_flagged
                                OR (pushed_flagged IS NOT NULL AND pushed_flagged = pending_flagged)
                            THEN NULL
                            ELSE pushed_flagged END,
                        last_seen_utc = @last_seen_utc
                    WHERE id = @id
                      AND ((pending_read IS NULL AND is_read != @provider_read)
                        OR (pending_read IS NOT NULL AND (pending_read = @provider_read
                            OR (pushed_read IS NOT NULL AND pushed_read = pending_read)))
                        OR (pending_flagged IS NULL AND is_flagged != @provider_flagged)
                        OR (pending_flagged IS NOT NULL AND (pending_flagged = @provider_flagged
                            OR (pushed_flagged IS NOT NULL AND pushed_flagged = pending_flagged))));
                    """);
                Bind(command, "@id", FormatId(messageId));
                Bind(command, "@provider_read", ToDbValue(providerRead));
                Bind(command, "@provider_flagged", ToDbValue(providerFlagged));
                Bind(command, "@last_seen_utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> CountOutgoingAsync(IReadOnlyCollection<OutgoingState> states, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(states);
        if (states.Count == 0)
        {
            return Task.FromResult(0);
        }

        return RunAsync(
            "CountOutgoingAsync",
            async (connection, ct) =>
            {
                List<OutgoingState> uniqueStates = states.Distinct().ToList();
                string placeholders = string.Join(", ", uniqueStates.Select((_, index) => "@state" + index.ToString(CultureInfo.InvariantCulture)));
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT COUNT(*) FROM outgoing_queue WHERE state IN (" + placeholders + ");");
                for (int index = 0; index < uniqueStates.Count; index++)
                {
                    Bind(command, "@state" + index.ToString(CultureInfo.InvariantCulture), uniqueStates[index].ToString());
                }

                object? value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task UpdateOutgoingAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return RunAsync(
            "UpdateOutgoingAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(connection, null, UpdateOutgoingSql);
                BindOutgoing(command, message);
                int rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (rows == 0)
                {
                    throw new MailStoreException("UpdateOutgoingAsync: outgoing message '" + FormatId(message.Id) + "' was not found.");
                }
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<Stream> OpenOutgoingContentAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return OpenContentAsync("OpenOutgoingContentAsync", message.AccountId, message.ContentHash, cancellationToken);
    }

    /// <summary>Checks whether a string is a valid per-account environment variable name.</summary>
    /// <param name="name">The candidate name.</param>
    /// <returns>Whether the trimmed name starts with a letter or underscore and contains only letters, digits and underscores.</returns>
    public static bool IsValidAccountEnvironmentName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string trimmed = name.Trim();
        if (trimmed.Length > 128)
        {
            return false;
        }

        for (int index = 0; index < trimmed.Length; index++)
        {
            char character = trimmed[index];
            bool letter = character is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';
            bool digit = character is >= '0' and <= '9';
            if (index == 0 ? !letter : !(letter || digit))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<AccountEnvironmentEntry>> ListAccountEnvironmentAsync(Guid accountId, CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<AccountEnvironmentEntry>>(
            "ListAccountEnvironmentAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT name, value, updated_utc FROM account_environment WHERE account_id = @account_id ORDER BY name;");
                Bind(command, "@account_id", FormatId(accountId));
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<AccountEnvironmentEntry> entries = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    string name = reader.GetString(0);
                    string protectedValue = reader.GetString(1);
                    DateTimeOffset updated = ParseTimestamp(reader.GetString(2));
                    bool readable = _secretProtector.TryUnprotect(accountId, name, protectedValue, out _);
                    entries.Add(new AccountEnvironmentEntry(name, readable, updated));
                }

                return entries;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task SetAccountEnvironmentAsync(Guid accountId, string name, string value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (!IsValidAccountEnvironmentName(name))
        {
            throw new MailStoreException(
                "SetAccountEnvironmentAsync: '" + name + "' is not a valid environment variable name. Use letters, digits and underscores, starting with a letter or underscore.");
        }

        if (string.IsNullOrEmpty(value))
        {
            throw new MailStoreException("SetAccountEnvironmentAsync: an environment variable value is required.");
        }

        if (value.Length > 65536)
        {
            throw new MailStoreException("SetAccountEnvironmentAsync: the environment variable value is too long (the limit is 65536 characters).");
        }

        string normalizedName = NormalizeAccountEnvironmentName(name);
        string protectedValue = _secretProtector.Protect(accountId, normalizedName, value);
        return RunAsync(
            "SetAccountEnvironmentAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    """
                    INSERT INTO account_environment (account_id, name, value, updated_utc)
                    VALUES (@account_id, @name, @value, @updated_utc)
                    ON CONFLICT (account_id, name) DO UPDATE SET
                        value = excluded.value,
                        updated_utc = excluded.updated_utc;
                    """);
                Bind(command, "@account_id", FormatId(accountId));
                Bind(command, "@name", normalizedName);
                Bind(command, "@value", protectedValue);
                Bind(command, "@updated_utc", FormatTimestamp(DateTimeOffset.UtcNow));
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> RemoveAccountEnvironmentAsync(Guid accountId, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        string normalizedName = NormalizeAccountEnvironmentName(name);
        return RunAsync(
            "RemoveAccountEnvironmentAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "DELETE FROM account_environment WHERE account_id = @account_id AND name = @name;");
                Bind(command, "@account_id", FormatId(accountId));
                Bind(command, "@name", normalizedName);
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string?> GetAccountEnvironmentValueAsync(Guid accountId, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        string normalizedName = NormalizeAccountEnvironmentName(name);
        return RunAsync<string?>(
            "GetAccountEnvironmentValueAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT value FROM account_environment WHERE account_id = @account_id AND name = @name LIMIT 1;");
                Bind(command, "@account_id", FormatId(accountId));
                Bind(command, "@name", normalizedName);
                object? result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (result is not string protectedValue)
                {
                    return null;
                }

                if (_secretProtector.TryUnprotect(accountId, normalizedName, protectedValue, out string? value))
                {
                    return value;
                }

                MailBridgeLog.Warn(
                    "Account",
                    "The stored environment variable " + normalizedName
                    + " could not be decrypted with this instance's account secret key and is ignored. Re-enter it for the account.");
                return null;
            },
            cancellationToken);
    }

    private static string NormalizeAccountEnvironmentName(string name)
    {
        return name.Trim().ToUpperInvariant();
    }

    /// <inheritdoc/>
    public Task RecordForwardDeliveryAsync(Guid messageId, Guid ruleId, Guid destinationId, string state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        return RunAsync(
            "RecordForwardDeliveryAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    """
                    INSERT INTO forwarding_deliveries (message_id, rule_id, destination_id, state, updated_utc)
                    VALUES (@message_id, @rule_id, @destination_id, @state, @updated_utc)
                    ON CONFLICT (message_id, rule_id, destination_id) DO UPDATE SET
                        state = excluded.state,
                        updated_utc = excluded.updated_utc;
                    """);
                Bind(command, "@message_id", FormatId(messageId));
                Bind(command, "@rule_id", FormatId(ruleId));
                Bind(command, "@destination_id", FormatId(destinationId));
                Bind(command, "@state", state);
                Bind(command, "@updated_utc", FormatTimestamp(DateTimeOffset.UtcNow));
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ForwardingRule>> ListForwardingRulesAsync(Guid accountId, CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<ForwardingRule>>(
            "ListForwardingRulesAsync",
            async (connection, ct) =>
            {
                await using SqliteCommand command = CreateCommand(
                    connection,
                    null,
                    "SELECT " + ForwardingRuleColumns + " FROM forwarding_rules WHERE account_id = @account_id "
                    + "ORDER BY priority, id;");
                Bind(command, "@account_id", FormatId(accountId));
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<ForwardingRule> rules = [];
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rules.Add(ReadForwardingRule(reader));
                }

                return rules;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<ForwardingRule> UpsertForwardingRuleAsync(ForwardingRule rule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(rule.Match);
        ArgumentNullException.ThrowIfNull(rule.Exclude);
        ArgumentNullException.ThrowIfNull(rule.Destinations);
        return RunAsync(
            "UpsertForwardingRuleAsync",
            async (connection, ct) =>
            {
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                await using (SqliteCommand upsert = CreateCommand(connection, transaction, UpsertForwardingRuleSql))
                {
                    Bind(upsert, "@id", FormatId(rule.Id));
                    Bind(upsert, "@account_id", FormatId(rule.AccountId));
                    Bind(upsert, "@name", rule.Name);
                    Bind(upsert, "@enabled", ToDbValue(rule.Enabled));
                    Bind(upsert, "@priority", rule.Priority);
                    Bind(upsert, "@activated_utc", FormatTimestamp(rule.ActivatedUtc));
                    Bind(upsert, "@match_json", JsonSerializer.Serialize(rule.Match, _jsonOptions));
                    Bind(upsert, "@exclude_json", JsonSerializer.Serialize(rule.Exclude, _jsonOptions));
                    Bind(upsert, "@destinations_json", JsonSerializer.Serialize(rule.Destinations, _jsonOptions));
                    await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                ForwardingRule stored;
                await using (SqliteCommand select = CreateCommand(
                    connection,
                    transaction,
                    "SELECT " + ForwardingRuleColumns + " FROM forwarding_rules WHERE id = @id LIMIT 1;"))
                {
                    Bind(select, "@id", FormatId(rule.Id));
                    await using SqliteDataReader reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    stored = await reader.ReadAsync(ct).ConfigureAwait(false)
                        ? ReadForwardingRule(reader)
                        : throw new MailStoreException("UpsertForwardingRuleAsync: rule '" + FormatId(rule.Id) + "' was not stored.");
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return stored;
            },
            cancellationToken);
    }

    private async Task<T> RunAsync<T>(
        string operation,
        Func<SqliteConnection, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using SqliteConnection connection = new(_connectionString);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await ConfigureConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
                return await action(connection, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (IsTransient(ex) && attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException ex)
            {
                throw new MailStoreException(operation + " failed: " + ex.Message, ex);
            }
        }
    }

    private async Task RunAsync(
        string operation,
        Func<SqliteConnection, CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        await RunAsync<bool>(
            operation,
            async (connection, ct) =>
            {
                await action(connection, ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsTransient(SqliteException exception)
    {
        return exception.SqliteErrorCode is SqliteBusy or SqliteLocked;
    }

    private static async Task ConfigureConnectionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifyQuickCheckAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (!string.Equals(result as string, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new MailStoreException(
                "InitializeAsync: database quick_check failed: " + (result?.ToString() ?? "no result"));
        }
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static void Bind(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static string FormatId(Guid id)
    {
        return id.ToString("D", CultureInfo.InvariantCulture);
    }

    private static string FormatTimestamp(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset ParseTimestamp(string text)
    {
        return DateTimeOffset.Parse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    private static object ToDbValue(bool value)
    {
        return value ? 1L : 0L;
    }

    private static object? ToDbValue(bool? value)
    {
        return value.HasValue ? ToDbValue(value.Value) : null;
    }

    private static string SerializeStringList(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return JsonSerializer.Serialize(values, _jsonOptions);
    }

    private static IReadOnlyList<string> DeserializeStringList(string json)
    {
        return JsonSerializer.Deserialize<List<string>>(json, _jsonOptions) ?? [];
    }

    private static string GetString(SqliteDataReader reader, string column)
    {
        return reader.GetString(reader.GetOrdinal(column));
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static long GetInt64(SqliteDataReader reader, string column)
    {
        return reader.GetInt64(reader.GetOrdinal(column));
    }

    private static uint GetUInt32(SqliteDataReader reader, string column)
    {
        return checked((uint)GetInt64(reader, column));
    }

    private static bool GetBool(SqliteDataReader reader, string column)
    {
        return GetInt64(reader, column) != 0;
    }

    private static bool? GetNullableBool(SqliteDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal) != 0;
    }

    private static DateTimeOffset GetTimestamp(SqliteDataReader reader, string column)
    {
        return ParseTimestamp(GetString(reader, column));
    }

    private static DateTimeOffset? GetNullableTimestamp(SqliteDataReader reader, string column)
    {
        string? text = GetNullableString(reader, column);
        return text is null ? null : ParseTimestamp(text);
    }

    private static int? GetNullableInt(SqliteDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : checked((int)reader.GetInt64(ordinal));
    }

    private static Guid? GetNullableGuid(SqliteDataReader reader, string column)
    {
        string? text = GetNullableString(reader, column);
        return text is null ? null : Guid.Parse(text);
    }

    private static Account ReadAccount(SqliteDataReader reader)
    {
        return new Account(
            Guid.Parse(GetString(reader, "id")),
            GetString(reader, "display_name"),
            GetString(reader, "address"),
            GetString(reader, "provider_id"),
            GetBool(reader, "enabled"),
            GetBool(reader, "paused"),
            GetTimestamp(reader, "created_utc"),
            GetNullableTimestamp(reader, "last_human_login_utc"),
            GetNullableString(reader, "local_password_hash"),
            GetNullableString(reader, "local_password_salt"),
            checked((int)GetInt64(reader, "local_password_iterations")));
    }

    private static void BindAccount(SqliteCommand command, Account account)
    {
        Bind(command, "@id", FormatId(account.Id));
        Bind(command, "@display_name", account.DisplayName);
        Bind(command, "@address", account.Address);
        Bind(command, "@provider_id", account.ProviderId);
        Bind(command, "@enabled", ToDbValue(account.Enabled));
        Bind(command, "@paused", ToDbValue(account.Paused));
        Bind(command, "@created_utc", FormatTimestamp(account.CreatedUtc));
        Bind(command, "@last_human_login_utc", account.LastHumanLoginUtc.HasValue ? FormatTimestamp(account.LastHumanLoginUtc.Value) : null);
        Bind(command, "@local_password_hash", account.LocalPasswordHash);
        Bind(command, "@local_password_salt", account.LocalPasswordSalt);
        Bind(command, "@local_password_iterations", account.LocalPasswordIterations);
    }

    private static Folder ReadFolder(SqliteDataReader reader)
    {
        return new Folder(
            Guid.Parse(GetString(reader, "id")),
            Guid.Parse(GetString(reader, "account_id")),
            GetString(reader, "provider_folder_id"),
            GetString(reader, "name"),
            GetString(reader, "full_name"),
            GetString(reader, "type"),
            DeserializeStringList(GetString(reader, "flags_json")),
            GetBool(reader, "is_system_folder"),
            GetBool(reader, "pop3_include"),
            GetBool(reader, "is_virtual"),
            GetNullableGuid(reader, "parent_id"),
            GetUInt32(reader, "uid_validity"),
            GetUInt32(reader, "uid_next"),
            GetNullableInt(reader, "total_messages"),
            GetNullableInt(reader, "unread_messages"));
    }

    private static void BindFolder(SqliteCommand command, Guid id, Folder folder)
    {
        Bind(command, "@id", FormatId(id));
        Bind(command, "@account_id", FormatId(folder.AccountId));
        Bind(command, "@provider_folder_id", folder.ProviderFolderId);
        Bind(command, "@name", folder.Name);
        Bind(command, "@full_name", folder.FullName);
        Bind(command, "@type", folder.Type);
        Bind(command, "@flags_json", SerializeStringList(folder.Flags));
        Bind(command, "@is_system_folder", ToDbValue(folder.SystemFolder));
        Bind(command, "@pop3_include", ToDbValue(folder.Pop3Include));
        Bind(command, "@is_virtual", ToDbValue(folder.Virtual));
        Bind(command, "@parent_id", folder.ParentId.HasValue ? FormatId(folder.ParentId.Value) : null);
        Bind(command, "@uid_validity", (long)folder.UidValidity);
        Bind(command, "@uid_next", (long)folder.UidNext);
        Bind(command, "@total_messages", folder.TotalMessages.HasValue ? (long)folder.TotalMessages.Value : null);
        Bind(command, "@unread_messages", folder.UnreadMessages.HasValue ? (long)folder.UnreadMessages.Value : null);
    }

    private static Message ReadMessage(SqliteDataReader reader)
    {
        return new Message(
            Guid.Parse(GetString(reader, "id")),
            Guid.Parse(GetString(reader, "account_id")),
            Guid.Parse(GetString(reader, "folder_id")),
            GetString(reader, "provider_message_id"),
            GetUInt32(reader, "local_uid"),
            GetString(reader, "subject"),
            GetString(reader, "from_address"),
            DeserializeStringList(GetString(reader, "to_addresses_json")),
            DeserializeStringList(GetString(reader, "cc_addresses_json")),
            DeserializeStringList(GetString(reader, "bcc_addresses_json")),
            GetString(reader, "reply_to"),
            GetString(reader, "message_id_header"),
            GetTimestamp(reader, "date_utc"),
            GetTimestamp(reader, "internal_date_utc"),
            GetInt64(reader, "size_bytes"),
            GetBool(reader, "is_read"),
            GetBool(reader, "is_flagged"),
            GetNullableBool(reader, "pending_read"),
            GetNullableBool(reader, "pending_flagged"),
            Enum.Parse<IngestState>(GetString(reader, "ingest_state"), ignoreCase: false),
            Enum.Parse<MessageFidelity>(GetString(reader, "fidelity"), ignoreCase: false),
            GetString(reader, "content_hash"),
            GetString(reader, "envelope"),
            GetString(reader, "body_structure"),
            GetBool(reader, "is_locally_deleted"),
            GetTimestamp(reader, "first_seen_utc"),
            GetTimestamp(reader, "last_seen_utc"));
    }

    private static void BindMessage(SqliteCommand command, Guid id, uint localUid, Message message)
    {
        Bind(command, "@id", FormatId(id));
        Bind(command, "@account_id", FormatId(message.AccountId));
        Bind(command, "@folder_id", FormatId(message.FolderId));
        Bind(command, "@provider_message_id", message.ProviderMessageId);
        Bind(command, "@local_uid", (long)localUid);
        Bind(command, "@subject", message.Subject);
        Bind(command, "@from_address", message.From);
        Bind(command, "@to_addresses_json", SerializeStringList(message.To));
        Bind(command, "@cc_addresses_json", SerializeStringList(message.Cc));
        Bind(command, "@bcc_addresses_json", SerializeStringList(message.Bcc));
        Bind(command, "@reply_to", message.ReplyTo);
        Bind(command, "@message_id_header", message.MessageIdHeader);
        Bind(command, "@date_utc", FormatTimestamp(message.DateUtc));
        Bind(command, "@internal_date_utc", FormatTimestamp(message.InternalDateUtc));
        Bind(command, "@size_bytes", message.SizeBytes);
        Bind(command, "@is_read", ToDbValue(message.IsRead));
        Bind(command, "@is_flagged", ToDbValue(message.IsFlagged));
        Bind(command, "@pending_read", ToDbValue(message.PendingRead));
        Bind(command, "@pending_flagged", ToDbValue(message.PendingFlagged));
        Bind(command, "@ingest_state", message.Ingest.ToString());
        Bind(command, "@fidelity", message.Fidelity.ToString());
        Bind(command, "@content_hash", message.ContentHash);
        Bind(command, "@envelope", message.Envelope);
        Bind(command, "@body_structure", message.BodyStructure);
        Bind(command, "@is_locally_deleted", ToDbValue(message.IsLocallyDeleted));
        Bind(command, "@first_seen_utc", FormatTimestamp(message.FirstSeenUtc));
        Bind(command, "@last_seen_utc", FormatTimestamp(message.LastSeenUtc));
    }

    private static Attachment ReadAttachment(SqliteDataReader reader)
    {
        return new Attachment(
            Guid.Parse(GetString(reader, "id")),
            Guid.Parse(GetString(reader, "message_id")),
            GetString(reader, "provider_attachment_id"),
            GetString(reader, "file_name"),
            GetString(reader, "content_type"),
            GetInt64(reader, "size_bytes"),
            GetString(reader, "content_id"),
            GetBool(reader, "is_inline"),
            GetString(reader, "content_hash"));
    }

    private static void BindAttachment(SqliteCommand command, Guid id, Attachment attachment)
    {
        Bind(command, "@id", FormatId(id));
        Bind(command, "@message_id", FormatId(attachment.MessageId));
        Bind(command, "@provider_attachment_id", attachment.ProviderAttachmentId);
        Bind(command, "@file_name", attachment.FileName);
        Bind(command, "@content_type", attachment.ContentType);
        Bind(command, "@size_bytes", attachment.SizeBytes);
        Bind(command, "@content_id", attachment.ContentId);
        Bind(command, "@is_inline", ToDbValue(attachment.IsInline));
        Bind(command, "@content_hash", attachment.ContentHash);
    }

    private static OutgoingMessage ReadOutgoingMessage(SqliteDataReader reader)
    {
        return new OutgoingMessage(
            Guid.Parse(GetString(reader, "id")),
            Guid.Parse(GetString(reader, "account_id")),
            GetString(reader, "from_address"),
            DeserializeStringList(GetString(reader, "to_addresses_json")),
            DeserializeStringList(GetString(reader, "cc_addresses_json")),
            DeserializeStringList(GetString(reader, "bcc_addresses_json")),
            GetString(reader, "subject"),
            GetString(reader, "content_hash"),
            GetInt64(reader, "size_bytes"),
            Enum.Parse<OutgoingState>(GetString(reader, "state"), ignoreCase: false),
            checked((int)GetInt64(reader, "attempts")),
            GetNullableTimestamp(reader, "next_attempt_utc"),
            GetTimestamp(reader, "created_utc"),
            GetNullableString(reader, "last_error"),
            GetNullableString(reader, "submission_id"));
    }

    private static void BindOutgoing(SqliteCommand command, OutgoingMessage message)
    {
        Bind(command, "@id", FormatId(message.Id));
        Bind(command, "@account_id", FormatId(message.AccountId));
        Bind(command, "@from_address", message.From);
        Bind(command, "@to_addresses_json", SerializeStringList(message.To));
        Bind(command, "@cc_addresses_json", SerializeStringList(message.Cc));
        Bind(command, "@bcc_addresses_json", SerializeStringList(message.Bcc));
        Bind(command, "@subject", message.Subject);
        Bind(command, "@content_hash", message.ContentHash);
        Bind(command, "@size_bytes", message.SizeBytes);
        Bind(command, "@state", message.State.ToString());
        Bind(command, "@attempts", message.Attempts);
        Bind(command, "@next_attempt_utc", message.NextAttemptUtc.HasValue ? FormatTimestamp(message.NextAttemptUtc.Value) : null);
        Bind(command, "@created_utc", FormatTimestamp(message.CreatedUtc));
        Bind(command, "@last_error", message.LastError);
        Bind(command, "@submission_id", message.SubmissionId);
    }

    private static ForwardingRule ReadForwardingRule(SqliteDataReader reader)
    {
        ForwardingMatch match = JsonSerializer.Deserialize<ForwardingMatch>(GetString(reader, "match_json"), _jsonOptions)
            ?? EmptyForwardingMatch();
        ForwardingMatch exclude = JsonSerializer.Deserialize<ForwardingMatch>(GetString(reader, "exclude_json"), _jsonOptions)
            ?? EmptyForwardingMatch();
        IReadOnlyList<ForwardingDestination> destinations =
            JsonSerializer.Deserialize<List<ForwardingDestination>>(GetString(reader, "destinations_json"), _jsonOptions) ?? [];
        return new ForwardingRule(
            Guid.Parse(GetString(reader, "id")),
            Guid.Parse(GetString(reader, "account_id")),
            GetString(reader, "name"),
            GetBool(reader, "enabled"),
            checked((int)GetInt64(reader, "priority")),
            GetTimestamp(reader, "activated_utc"),
            match,
            exclude,
            destinations);
    }

    private static ForwardingMatch EmptyForwardingMatch()
    {
        return new ForwardingMatch([], [], [], [], new Dictionary<string, string>(), [], null, null, null, null, null);
    }

    private static async Task<Account?> FindAccountCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid accountId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = CreateCommand(
            connection,
            transaction,
            "SELECT " + AccountColumns + " FROM accounts WHERE id = @id LIMIT 1;");
        Bind(command, "@id", FormatId(accountId));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadAccount(reader) : null;
    }

    private static async Task<Folder?> FindFolderCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid folderId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = CreateCommand(
            connection,
            transaction,
            "SELECT " + FolderColumns + " FROM folders WHERE id = @id LIMIT 1;");
        Bind(command, "@id", FormatId(folderId));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadFolder(reader) : null;
    }

    private static async Task<Message?> FindMessageCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid folderId,
        string providerMessageId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = CreateCommand(
            connection,
            transaction,
            "SELECT " + MessageColumns + " FROM messages "
            + "WHERE folder_id = @folder_id AND provider_message_id = @provider_message_id LIMIT 1;");
        Bind(command, "@folder_id", FormatId(folderId));
        Bind(command, "@provider_message_id", providerMessageId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadMessage(reader) : null;
    }

    private static async Task<Message?> FindMessageByIdCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = CreateCommand(
            connection,
            transaction,
            "SELECT " + MessageColumns + " FROM messages WHERE id = @id LIMIT 1;");
        Bind(command, "@id", FormatId(messageId));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadMessage(reader) : null;
    }

    private static async Task<OutgoingMessage?> FindOutgoingCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid outgoingId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = CreateCommand(
            connection,
            transaction,
            "SELECT " + OutgoingColumns + " FROM outgoing_queue WHERE id = @id LIMIT 1;");
        Bind(command, "@id", FormatId(outgoingId));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadOutgoingMessage(reader) : null;
    }

    private static async Task<uint> AllocateUidCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid folderId,
        string operation,
        CancellationToken cancellationToken)
    {
        long current;
        await using (SqliteCommand select = CreateCommand(
            connection,
            transaction,
            "SELECT uid_next FROM folders WHERE id = @id LIMIT 1;"))
        {
            Bind(select, "@id", FormatId(folderId));
            object? value = await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (value is null || value is DBNull)
            {
                throw new MailStoreException(operation + ": folder '" + FormatId(folderId) + "' was not found.");
            }

            current = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        uint allocated;
        if (current < 1)
        {
            allocated = 1;
        }
        else if (current > uint.MaxValue)
        {
            throw new MailStoreException(operation + ": folder '" + FormatId(folderId) + "' has exhausted its local UID space.");
        }
        else
        {
            allocated = (uint)current;
        }

        long next = (long)allocated + 1;
        await using (SqliteCommand update = CreateCommand(
            connection,
            transaction,
            "UPDATE folders SET uid_next = @uid_next WHERE id = @id;"))
        {
            Bind(update, "@uid_next", next);
            Bind(update, "@id", FormatId(folderId));
            int rows = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rows != 1)
            {
                throw new MailStoreException(operation + ": folder '" + FormatId(folderId) + "' was not found.");
            }
        }

        return allocated;
    }

    private static async Task AdjustBlobReferencesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid oldAccountId,
        string? oldContentHash,
        Guid newAccountId,
        string newContentHash,
        long sizeBytes,
        CancellationToken cancellationToken)
    {
        bool oldValid = BlobStore.IsValidHash(oldContentHash);
        bool newValid = BlobStore.IsValidHash(newContentHash);
        bool unchanged = oldValid && newValid
            && oldAccountId == newAccountId
            && string.Equals(oldContentHash, newContentHash, StringComparison.Ordinal);
        if (unchanged || (!oldValid && !newValid))
        {
            return;
        }

        if (oldValid)
        {
            await using SqliteCommand decrement = CreateCommand(
                connection,
                transaction,
                "UPDATE message_blobs SET ref_count = MAX(ref_count - 1, 0) "
                + "WHERE account_id = @account_id AND content_hash = @content_hash;");
            Bind(decrement, "@account_id", FormatId(oldAccountId));
            Bind(decrement, "@content_hash", oldContentHash);
            await decrement.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (newValid)
        {
            await using SqliteCommand increment = CreateCommand(
                connection,
                transaction,
                """
                INSERT INTO message_blobs (account_id, content_hash, size_bytes, relative_path, ref_count, created_utc)
                VALUES (@account_id, @content_hash, @size_bytes, @relative_path, 1, @created_utc)
                ON CONFLICT (account_id, content_hash) DO UPDATE SET
                    ref_count = ref_count + 1,
                    size_bytes = excluded.size_bytes;
                """);
            Bind(increment, "@account_id", FormatId(newAccountId));
            Bind(increment, "@content_hash", newContentHash);
            Bind(increment, "@size_bytes", sizeBytes);
            Bind(increment, "@relative_path", BlobStore.GetRelativePath(newAccountId, newContentHash));
            Bind(increment, "@created_utc", FormatTimestamp(DateTimeOffset.UtcNow));
            await increment.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<Stream> OpenContentAsync(
        string operation,
        Guid accountId,
        string contentHash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(contentHash))
        {
            throw new MailStoreException(operation + ": the stored message has no content hash.");
        }

        bool exists = await _blobs.ExistsAsync(accountId, contentHash, cancellationToken).ConfigureAwait(false);
        if (!exists)
        {
            throw new MailStoreException(
                operation + ": content '" + contentHash + "' for account '"
                + FormatId(accountId) + "' is not stored.");
        }

        return await _blobs.OpenReadAsync(accountId, contentHash, cancellationToken).ConfigureAwait(false);
    }
}
