using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MailBridge.Storage;

/// <summary>Runs the storage layer self check against a temporary directory.</summary>
internal static class SelfCheck
{
    /// <summary>Runs every storage assertion and returns a process exit code.</summary>
    /// <param name="cancellationToken">Cancels the self check.</param>
    /// <returns>Zero when every assertion passed, otherwise one.</returns>
    internal static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        string root = Path.Combine(Path.GetTempPath(), "mailbridge-storage-selftest-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(root);
        int total = 0;
        int failed = 0;

        void Check(string description, bool condition)
        {
            total++;
            if (condition)
            {
                Console.WriteLine("PASS  " + description);
            }
            else
            {
                failed++;
                Console.WriteLine("FAIL  " + description);
            }
        }

        try
        {
            string databasePath = Path.Combine(root, "mailbridge.db");
            string blobRoot = Path.Combine(root, "messages");
            SqliteMailStore store = new(databasePath, blobRoot);
            BlobStore blobs = new(blobRoot);
            IBlobStore blobInterface = blobs;

            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            Check("initialize creates the database file", File.Exists(databasePath));

            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            Check(
                "second initialize is a no-op that records four migrations",
                Convert.ToInt64(
                    await QueryScalarAsync(databasePath, "SELECT COUNT(*) FROM schema_version;", cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture) == 4);
            Check(
                "fresh store has no accounts",
                (await store.ListAccountsAsync(cancellationToken).ConfigureAwait(false)).Count == 0);

            DateTimeOffset created = new(2026, 12, 20, 10, 30, 0, TimeSpan.Zero);
            Account account = new(
                Guid.NewGuid(),
                "Self Check",
                "selftest@example.com",
                "mailcom",
                true,
                false,
                created,
                null,
                null,
                null,
                600000);
            Account added = await store.AddAccountAsync(account, cancellationToken).ConfigureAwait(false);
            Check(
                "account is added",
                added.Id == account.Id && added.Address == account.Address && added.Enabled && !added.Paused);
            Account? byAddress = await store.FindAccountByAddressAsync("SELFTEST@example.com", cancellationToken).ConfigureAwait(false);
            Check("account is found by address case insensitively", byAddress is not null && byAddress.Id == account.Id);
            Account? byId = await store.GetAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
            Check("account round trips through the store", byId == account);

            Account updatedAccount = account with { DisplayName = "Self Check Updated", Paused = true };
            await store.UpdateAccountAsync(updatedAccount, cancellationToken).ConfigureAwait(false);
            Account? reloadedAccount = await store.GetAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
            Check("account update is persisted", reloadedAccount == updatedAccount);
            Check(
                "account list is ordered and complete",
                (await store.ListAccountsAsync(cancellationToken).ConfigureAwait(false)) is [var only] && only.Id == account.Id);

            Folder inbox = new(
                Guid.NewGuid(),
                account.Id,
                "f-inbox",
                "Inbox",
                "INBOX",
                "INBOX",
                ["\\HasNoChildren"],
                true,
                true,
                false,
                null,
                1,
                1);
            Folder archive = new(
                Guid.NewGuid(),
                account.Id,
                "f-archive",
                "Archive",
                "Archive",
                "USER_DEFINED",
                [],
                false,
                false,
                false,
                null,
                7,
                500);
            Folder storedInbox = await store.UpsertFolderAsync(inbox, cancellationToken).ConfigureAwait(false);
            Folder storedArchive = await store.UpsertFolderAsync(archive, cancellationToken).ConfigureAwait(false);
            Check(
                "folders are upserted with their fields",
                storedInbox.Id == inbox.Id
                && storedInbox.Flags.Count == 1
                && storedInbox.Flags[0] == "\\HasNoChildren"
                && storedInbox.SystemFolder
                && storedArchive.UidNext == 500
                && storedArchive.UidValidity == 7);
            IReadOnlyList<Folder> folders = await store.ListFoldersAsync(account.Id, cancellationToken).ConfigureAwait(false);
            Check(
                "folders are listed by full name",
                folders.Count == 2
                && folders[0].FullName == "Archive"
                && folders[1].FullName == "INBOX");
            Folder upsertedInbox = await store.UpsertFolderAsync(inbox with { Name = "Inbox Renamed" }, cancellationToken).ConfigureAwait(false);
            Check(
                "folder upsert updates the known row",
                upsertedInbox.Id == inbox.Id && upsertedInbox.Name == "Inbox Renamed");
            Folder? foundFolder = await store.FindFolderByProviderIdAsync(account.Id, "f-archive", cancellationToken).ConfigureAwait(false);
            Check("folder is found by provider id", foundFolder is not null && foundFolder.Id == archive.Id);

            const int perTask = 25;
            Task<uint[]> firstTask = Task.Run(
                async () =>
                {
                    uint[] values = new uint[perTask];
                    for (int index = 0; index < perTask; index++)
                    {
                        values[index] = await store.AllocateUidAsync(inbox.Id, cancellationToken).ConfigureAwait(false);
                    }

                    return values;
                },
                cancellationToken);
            Task<uint[]> secondTask = Task.Run(
                async () =>
                {
                    uint[] values = new uint[perTask];
                    for (int index = 0; index < perTask; index++)
                    {
                        values[index] = await store.AllocateUidAsync(inbox.Id, cancellationToken).ConfigureAwait(false);
                    }

                    return values;
                },
                cancellationToken);
            uint[][] both = await Task.WhenAll(firstTask, secondTask).ConfigureAwait(false);
            uint[] allUids = [.. both[0], .. both[1]];
            uint[] sortedUids = [.. allUids];
            Array.Sort(sortedUids);
            Check("concurrent uid allocation returns distinct uids", allUids.Distinct().Count() == allUids.Length);
            Check(
                "concurrent uid allocation covers 1 to 50 without reuse",
                sortedUids.Length == perTask * 2 && sortedUids[0] == 1 && sortedUids[^1] == (uint)(perTask * 2));
            Check(
                "each allocation task received increasing uids",
                IsStrictlyIncreasing(both[0]) && IsStrictlyIncreasing(both[1]));
            Folder? afterAllocation = await store.FindFolderByProviderIdAsync(account.Id, "f-inbox", cancellationToken).ConfigureAwait(false);
            Check("uid_next is persisted after allocation", afterAllocation is not null && afterAllocation.UidNext == 51);
            Folder regressedFolder = await store.UpsertFolderAsync(inbox with { UidNext = 3 }, cancellationToken).ConfigureAwait(false);
            Check("folder upsert never lowers uid_next", regressedFolder.UidNext == 51);

            byte[] content = Encoding.UTF8.GetBytes(
                "From: sender@example.com\r\n"
                + "To: selfcheck@example.com\r\n"
                + "Subject: Self check message\r\n"
                + "Message-ID: <selftest@example.com>\r\n"
                + "\r\n"
                + "Hello from the storage self check.\r\n");
            string contentHash = await blobs.WriteAsync(account.Id, content, cancellationToken).ConfigureAwait(false);
            Check(
                "blob write returns the lowercase SHA-256 of the content",
                contentHash == Convert.ToHexStringLower(SHA256.HashData(content)));
            string expectedBlobPath = Path.Combine(
                blobRoot,
                account.Id.ToString("D", CultureInfo.InvariantCulture),
                contentHash[..2],
                contentHash[2..4],
                contentHash + ".eml");
            Check("blob is stored at the content addressed path", File.Exists(expectedBlobPath));
            Check(
                "blob write is idempotent",
                await blobs.WriteAsync(account.Id, content, cancellationToken).ConfigureAwait(false) == contentHash);
            Check(
                "blob exists reports true through IBlobStore",
                await blobInterface.ExistsAsync(account.Id, contentHash, cancellationToken).ConfigureAwait(false));
            await using (Stream blobStream = await blobs.OpenReadAsync(account.Id, contentHash, cancellationToken).ConfigureAwait(false))
            {
                byte[] roundTripped = await ReadAllBytesAsync(blobStream, cancellationToken).ConfigureAwait(false);
                Check("blob read returns the exact bytes", roundTripped.AsSpan().SequenceEqual(content));
            }

            DateTimeOffset date = new(2026, 12, 19, 8, 15, 30, TimeSpan.Zero);
            DateTimeOffset seen = new(2026, 12, 20, 10, 31, 0, TimeSpan.Zero);
            Message message = new(
                Guid.NewGuid(),
                account.Id,
                archive.Id,
                "provider-message-1",
                0,
                "Self check message",
                "sender@example.com",
                ["selfcheck@example.com"],
                [],
                [],
                "sender@example.com",
                "<selftest@example.com>",
                date,
                date,
                content.LongLength,
                false,
                false,
                null,
                null,
                IngestState.Pending,
                MessageFidelity.OriginalMime,
                contentHash,
                "{}",
                "{}",
                false,
                seen,
                seen);
            Message stored = await store.UpsertMessageAsync(message, cancellationToken).ConfigureAwait(false);
            Check("message upsert allocates the next local uid", stored.LocalUid == 500);
            Check(
                "message upsert stores the message fields",
                stored.Id == message.Id
                && stored.Subject == "Self check message"
                && stored.From == "sender@example.com"
                && stored.To.Count == 1
                && stored.DateUtc == date
                && stored.ContentHash == contentHash
                && stored.Ingest == IngestState.Pending
                && stored.Fidelity == MessageFidelity.OriginalMime
                && stored.PendingRead is null
                && !stored.IsLocallyDeleted);

            IReadOnlyList<Message> listed = await store.ListMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false);
            Check(
                "message is listed by local uid",
                listed.Count == 1 && listed[0].Id == stored.Id && listed[0].LocalUid == 500);
            Check(
                "message count agrees with the listing",
                await store.CountMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 1);
            Check(
                "unread count agrees with the listing",
                await store.CountUnreadMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 1);
            Message? byProvider = await store.FindMessageAsync(archive.Id, "provider-message-1", cancellationToken).ConfigureAwait(false);
            Check("message is found by provider id", byProvider is not null && byProvider.Id == stored.Id);
            Message? byUid = await store.FindMessageByUidAsync(archive.Id, 500, cancellationToken).ConfigureAwait(false);
            Check("message is found by local uid", byUid is not null && byUid.Id == stored.Id);

            Message reUpserted = await store.UpsertMessageAsync(
                message with { LocalUid = 0, Subject = "Self check message updated" },
                cancellationToken).ConfigureAwait(false);
            Check(
                "message re-upsert keeps its identity and local uid",
                reUpserted.Id == stored.Id && reUpserted.LocalUid == 500 && reUpserted.Subject == "Self check message updated");
            Check(
                "message re-upsert does not add a second row",
                await store.CountMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 1);

            Message readMessage = reUpserted with { IsRead = true, PendingRead = true };
            await store.UpdateMessageAsync(readMessage, cancellationToken).ConfigureAwait(false);
            Message? reloaded = await store.FindMessageAsync(archive.Id, "provider-message-1", cancellationToken).ConfigureAwait(false);
            Check(
                "message update persists read state and the pending flag",
                reloaded is not null
                && reloaded.IsRead
                && reloaded.PendingRead == true
                && reloaded.PendingFlagged is null
                && reloaded.LocalUid == 500
                && reloaded.Subject == "Self check message updated");
            IReadOnlyList<Message> pendingStates = await store
                .ListPendingMessageStatesAsync(account.Id, 10, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "pending message states are listed for the account",
                pendingStates.Count == 1 && pendingStates[0].Id == stored.Id && pendingStates[0].PendingRead == true);
            Check(
                "provider state echo clears the matching pending state",
                await store.ReconcileProviderMessageStateAsync(stored.Id, true, false, cancellationToken).ConfigureAwait(false)
                && (await store.FindMessageAsync(archive.Id, "provider-message-1", cancellationToken).ConfigureAwait(false))?.PendingRead is null);
            Check(
                "read state change lowers the unread count",
                await store.CountUnreadMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 0);

            // A local pending value that has not been accepted yet keeps winning over a provider listing
            // that still shows the old state.
            Message pendingRead = readMessage with { IsRead = true, PendingRead = true };
            await store.UpdateMessageAsync(pendingRead, cancellationToken).ConfigureAwait(false);
            bool staleListingIgnored = !await store
                .ReconcileProviderMessageStateAsync(stored.Id, false, false, cancellationToken)
                .ConfigureAwait(false)
                && await store.FindMessageAsync(archive.Id, "provider-message-1", cancellationToken).ConfigureAwait(false) is
                    { IsRead: true, PendingRead: true };
            Check(
                "unaccepted pending state is not overwritten by the provider listing",
                staleListingIgnored);

            // After the provider accepts the value, a listing that reports the other state is newer
            // provider state: it replaces the stale pending value instead of looping through another push.
            IReadOnlyList<PendingMessageState> pendingEntries = await store
                .ListPendingMessageStatePushesAsync(account.Id, 10, cancellationToken)
                .ConfigureAwait(false);
            bool readMarked = pendingEntries.Count == 1
                && !pendingEntries[0].ReadPushed
                && await store.MarkPendingStatePushedAsync(stored.Id, true, null, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<PendingMessageState> markedEntries = await store
                .ListPendingMessageStatePushesAsync(account.Id, 10, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "accepted pending state is recorded for the worker",
                readMarked && markedEntries.Count == 1 && markedEntries[0].ReadPushed);
            bool newerProviderStateWins = await store
                .ReconcileProviderMessageStateAsync(stored.Id, false, false, cancellationToken)
                .ConfigureAwait(false)
                && await store.FindMessageAsync(archive.Id, "provider-message-1", cancellationToken).ConfigureAwait(false) is
                    { IsRead: false, PendingRead: null };
            Check(
                "newer provider state replaces an accepted pending value",
                newerProviderStateWins);

            // A later local change clears the accepted marker so it is pushed as a new change.
            await store.UpdateMessageAsync(
                pendingRead with { IsRead = true, PendingRead = true },
                cancellationToken).ConfigureAwait(false);
            _ = await store.MarkPendingStatePushedAsync(stored.Id, true, null, cancellationToken).ConfigureAwait(false);
            await store.UpdateMessageAsync(
                pendingRead with { IsRead = false, PendingRead = false },
                cancellationToken).ConfigureAwait(false);
            IReadOnlyList<PendingMessageState> changedEntries = await store
                .ListPendingMessageStatePushesAsync(account.Id, 10, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "a changed local pending value is not marked as already accepted",
                changedEntries.Count == 1
                && changedEntries[0].Message.PendingRead == false
                && !changedEntries[0].ReadPushed);

            // Restore the read state the later checks expect.
            _ = await store.ReconcileProviderMessageStateAsync(stored.Id, false, false, cancellationToken).ConfigureAwait(false);
            _ = await store.ReconcileProviderMessageStateAsync(stored.Id, true, false, cancellationToken).ConfigureAwait(false);
            Check(
                "restored read state after pending checks",
                await store.FindMessageAsync(archive.Id, "provider-message-1", cancellationToken).ConfigureAwait(false) is
                    { IsRead: true, PendingRead: null }
                && await store.CountUnreadMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 0);
            await using (Stream messageStream = await store.OpenMessageContentAsync(readMessage, cancellationToken).ConfigureAwait(false))
            {
                byte[] roundTripped = await ReadAllBytesAsync(messageStream, cancellationToken).ConfigureAwait(false);
                Check(
                    "stored message content reads back through the store",
                    roundTripped.AsSpan().SequenceEqual(content));
            }

            Message deletedMessage = message with
            {
                Id = Guid.NewGuid(),
                ProviderMessageId = "provider-message-2",
                LocalUid = 0,
                Subject = "Deleted locally",
                ContentHash = string.Empty,
                IsLocallyDeleted = true,
            };
            Message storedDeleted = await store.UpsertMessageAsync(deletedMessage, cancellationToken).ConfigureAwait(false);
            Check("locally deleted message allocates its own uid", storedDeleted.LocalUid == 501);
            Check(
                "locally deleted message is excluded from the list",
                (await store.ListMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false)).Count == 1);
            Check(
                "locally deleted message is excluded from the counts",
                await store.CountMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 1);
            Message? foundDeleted = await store.FindMessageAsync(archive.Id, "provider-message-2", cancellationToken).ConfigureAwait(false);
            Check(
                "locally deleted message is still findable by provider id",
                foundDeleted is not null && foundDeleted.IsLocallyDeleted);

            Attachment attachment = new(
                Guid.NewGuid(),
                stored.Id,
                "att-1",
                "file.pdf",
                "application/pdf",
                1234,
                "<cid-1>",
                false,
                contentHash);
            Attachment storedAttachment = await store.UpsertAttachmentAsync(attachment, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<Attachment> attachments = await store.ListAttachmentsAsync(stored.Id, cancellationToken).ConfigureAwait(false);
            Check(
                "attachment upsert and list round trip",
                storedAttachment.Id == attachment.Id
                && storedAttachment.SizeBytes == 1234
                && attachments.Count == 1
                && attachments[0].ContentHash == contentHash
                && !attachments[0].IsInline);

            Guid ruleId = Guid.NewGuid();
            Guid destinationId = Guid.NewGuid();
            ForwardingRule rule = new(
                ruleId,
                account.Id,
                "Self check rule",
                true,
                10,
                created,
                new ForwardingMatch(
                    ["sender@example.com"],
                    ["example.com"],
                    [],
                    ["Self check"],
                    new Dictionary<string, string> { ["X-Test"] = "yes" },
                    [],
                    true,
                    10,
                    10000,
                    created.AddDays(-1),
                    null),
                new ForwardingMatch([], [], [], [], new Dictionary<string, string>(), [], null, null, null, null, null),
                [new ForwardingDestination(destinationId, ruleId, "dest@example.com", ForwardingFormat.AttachedEml, null)]);
            ForwardingRule storedRule = await store.UpsertForwardingRuleAsync(rule, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ForwardingRule> rules = await store.ListForwardingRulesAsync(account.Id, cancellationToken).ConfigureAwait(false);
            Check(
                "forwarding rule round trips through JSON",
                rules.Count == 1
                && storedRule.Id == ruleId
                && storedRule.Enabled
                && storedRule.Priority == 10
                && storedRule.Match.SenderAddresses.Count == 1
                && storedRule.Match.HeaderContains.TryGetValue("X-Test", out string? headerValue)
                && headerValue == "yes"
                && storedRule.Match.HasAttachments == true
                && storedRule.Match.MinimumSizeBytes == 10
                && storedRule.Match.ReceivedBefore is null
                && storedRule.Exclude.HeaderContains.Count == 0
                && storedRule.Destinations.Count == 1
                && storedRule.Destinations[0].Id == destinationId
                && storedRule.Destinations[0].Format == ForwardingFormat.AttachedEml);
            await store.RecordForwardDeliveryAsync(stored.Id, ruleId, destinationId, "Delivered", cancellationToken).ConfigureAwait(false);
            Check(
                "forwarding delivery is recorded",
                Convert.ToInt64(
                    await QueryScalarAsync(databasePath, "SELECT COUNT(*) FROM forwarding_deliveries;", cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture) == 1);

            byte[] outgoingContent = Encoding.UTF8.GetBytes(
                "From: selftest@example.com\r\n"
                + "To: friend@example.com\r\n"
                + "Subject: Outgoing self check\r\n"
                + "\r\n"
                + "Outgoing body.\r\n");
            string outgoingHash = await blobs.WriteAsync(account.Id, outgoingContent, cancellationToken).ConfigureAwait(false);
            DateTimeOffset outgoingCreated = created.AddMinutes(5);
            OutgoingMessage outgoing = new(
                Guid.NewGuid(),
                account.Id,
                "selftest@example.com",
                ["friend@example.com"],
                [],
                [],
                "Outgoing self check",
                outgoingHash,
                outgoingContent.LongLength,
                OutgoingState.Pending,
                0,
                null,
                outgoingCreated,
                null,
                "sub-1");
            OutgoingMessage enqueued = await store.EnqueueOutgoingAsync(outgoing, cancellationToken).ConfigureAwait(false);
            Check(
                "outgoing message is enqueued as pending",
                enqueued.Id == outgoing.Id
                && enqueued.State == OutgoingState.Pending
                && enqueued.CreatedUtc == outgoingCreated
                && enqueued.To.Count == 1
                && enqueued.SubmissionId == "sub-1"
                && enqueued.Attempts == 0);
            OutgoingMessage secondOutgoing = outgoing with
            {
                Id = Guid.NewGuid(),
                Subject = "Second outgoing",
                CreatedUtc = created.AddMinutes(10),
                SubmissionId = "sub-2",
            };
            await store.EnqueueOutgoingAsync(secondOutgoing, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<OutgoingMessage> pending = await store.ListOutgoingAsync(OutgoingState.Pending, 10, cancellationToken).ConfigureAwait(false);
            Check(
                "outgoing queue lists pending messages by created time",
                pending.Count == 2 && pending[0].Id == outgoing.Id && pending[1].Id == secondOutgoing.Id);

            OutgoingMessage processing = enqueued with
            {
                State = OutgoingState.Processing,
                Attempts = 1,
                NextAttemptUtc = outgoingCreated.AddSeconds(30),
            };
            await store.UpdateOutgoingAsync(processing, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<OutgoingMessage> stillPending = await store.ListOutgoingAsync(OutgoingState.Pending, 10, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<OutgoingMessage> inProcessing = await store.ListOutgoingAsync(OutgoingState.Processing, 10, cancellationToken).ConfigureAwait(false);
            Check(
                "outgoing state update moves the message between states",
                stillPending.Count == 1
                && stillPending[0].Id == secondOutgoing.Id
                && inProcessing.Count == 1
                && inProcessing[0].Id == outgoing.Id
                && inProcessing[0].Attempts == 1
                && inProcessing[0].NextAttemptUtc == outgoingCreated.AddSeconds(30));
            IReadOnlyList<OutgoingMessage> allOutgoing = await store.ListOutgoingAsync(null, 10, cancellationToken).ConfigureAwait(false);
            Check(
                "outgoing queue lists all states when state is null and honours the limit",
                allOutgoing.Count == 2
                && allOutgoing[0].Id == outgoing.Id
                && (await store.ListOutgoingAsync(null, 1, cancellationToken).ConfigureAwait(false)).Count == 1);
            await using (Stream outgoingStream = await store.OpenOutgoingContentAsync(processing, cancellationToken).ConfigureAwait(false))
            {
                byte[] roundTripped = await ReadAllBytesAsync(outgoingStream, cancellationToken).ConfigureAwait(false);
                Check("outgoing content reads back through the store", roundTripped.AsSpan().SequenceEqual(outgoingContent));
            }

            byte[] disposable = Encoding.UTF8.GetBytes("temporary payload for delete");
            string disposableHash = await blobs.WriteAsync(account.Id, disposable, cancellationToken).ConfigureAwait(false);
            bool existedBeforeDelete = await blobs.ExistsAsync(account.Id, disposableHash, cancellationToken).ConfigureAwait(false);
            await blobs.DeleteAsync(account.Id, disposableHash, cancellationToken).ConfigureAwait(false);
            Check(
                "blob delete removes the payload",
                existedBeforeDelete && !await blobs.ExistsAsync(account.Id, disposableHash, cancellationToken).ConfigureAwait(false));

            bool escapeRejected = false;
            try
            {
                await blobs.OpenReadAsync(account.Id, "../../escape", cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                escapeRejected = true;
            }

            Check("blob path rejects a hash that is not a valid SHA-256", escapeRejected);
            bool missingRejected = false;
            try
            {
                await blobs.OpenReadAsync(account.Id, new string('0', 64), cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                missingRejected = true;
            }

            Check("blob open throws a MailStoreException when the payload is missing", missingRejected);

            Check(
                "environment variable names are validated",
                SqliteMailStore.IsValidAccountEnvironmentName("MAILBRIDGE_PROBE_PASSWORD")
                && SqliteMailStore.IsValidAccountEnvironmentName("_custom")
                && !SqliteMailStore.IsValidAccountEnvironmentName("1INVALID")
                && !SqliteMailStore.IsValidAccountEnvironmentName("HAS-DASH")
                && !SqliteMailStore.IsValidAccountEnvironmentName("")
                && !SqliteMailStore.IsValidAccountEnvironmentName("HAS SPACE"));
            bool invalidEnvironmentNameRejected = false;
            try
            {
                await store.SetAccountEnvironmentAsync(account.Id, "not valid", "value", cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                invalidEnvironmentNameRejected = true;
            }

            Check("setting an invalid environment variable name is rejected", invalidEnvironmentNameRejected);
            await store.SetAccountEnvironmentAsync(account.Id, "mailbridge_probe_password", "provider-secret-value", cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AccountEnvironmentEntry> environmentEntries = await store
                .ListAccountEnvironmentAsync(account.Id, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "account environment variables are listed by normalized name without their value",
                environmentEntries is [var environmentEntry]
                && environmentEntry.Name == "MAILBRIDGE_PROBE_PASSWORD"
                && environmentEntry.Readable);
            Check(
                "account environment value is decrypted for the account",
                await store.GetAccountEnvironmentValueAsync(account.Id, "MAILBRIDGE_PROBE_PASSWORD", cancellationToken).ConfigureAwait(false)
                == "provider-secret-value");
            string storedEnvironmentValue = (await QueryScalarAsync(
                databasePath,
                "SELECT value FROM account_environment WHERE name = 'MAILBRIDGE_PROBE_PASSWORD';",
                cancellationToken).ConfigureAwait(false))?.ToString() ?? string.Empty;
            Check(
                "account environment value is encrypted at rest",
                storedEnvironmentValue.StartsWith("v1:", StringComparison.Ordinal)
                && !storedEnvironmentValue.Contains("provider-secret-value", StringComparison.Ordinal));
            await store.SetAccountEnvironmentAsync(account.Id, "MAILBRIDGE_PROBE_PASSWORD", "replacement-secret", cancellationToken).ConfigureAwait(false);
            Check(
                "account environment value can be replaced",
                await store.GetAccountEnvironmentValueAsync(account.Id, "MAILBRIDGE_PROBE_PASSWORD", cancellationToken).ConfigureAwait(false)
                == "replacement-secret"
                && (await store.ListAccountEnvironmentAsync(account.Id, cancellationToken).ConfigureAwait(false)).Count == 1);
            await store.SetAccountEnvironmentAsync(account.Id, "CUSTOM_SETTING", "custom-value", cancellationToken).ConfigureAwait(false);
            bool removedEnvironment = await store.RemoveAccountEnvironmentAsync(account.Id, "custom_setting", cancellationToken).ConfigureAwait(false);
            Check(
                "account environment value can be removed case insensitively",
                removedEnvironment
                && !await store.RemoveAccountEnvironmentAsync(account.Id, "CUSTOM_SETTING", cancellationToken).ConfigureAwait(false)
                && await store.GetAccountEnvironmentValueAsync(account.Id, "CUSTOM_SETTING", cancellationToken).ConfigureAwait(false) is null);

            string certificateDirectory = Path.Combine(root, "certs");
            Directory.CreateDirectory(certificateDirectory);
            byte[] certificateBytes = Encoding.UTF8.GetBytes("-----BEGIN CERTIFICATE-----\nselftest\n-----END CERTIFICATE-----\n");
            await File.WriteAllBytesAsync(
                Path.Combine(certificateDirectory, "mailbridge-self-signed.pem"),
                certificateBytes,
                cancellationToken).ConfigureAwait(false);

            string backupArchive = Path.Combine(root, "backup.zip");
            BackupManager backupManager = new(root, databasePath, blobRoot);
            BackupSummary createdBackup = await backupManager
                .CreateAsync(backupArchive, overwrite: false, "0.1.0", cancellationToken)
                .ConfigureAwait(false);
            long expectedMessages = Convert.ToInt64(
                await QueryScalarAsync(databasePath, "SELECT COUNT(*) FROM messages;", cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            long expectedAttachments = Convert.ToInt64(
                await QueryScalarAsync(databasePath, "SELECT COUNT(*) FROM attachments;", cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            long expectedOutgoing = Convert.ToInt64(
                await QueryScalarAsync(databasePath, "SELECT COUNT(*) FROM outgoing_queue;", cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            Check(
                "backup create writes an archive with the manifest counts",
                File.Exists(backupArchive)
                && createdBackup.Manifest.Format == BackupManager.FormatName
                && createdBackup.Manifest.FormatVersion == BackupManager.CurrentFormatVersion
                && createdBackup.Manifest.Migrations.Count == 4
                && createdBackup.Manifest.Counts.Accounts == 1
                && createdBackup.Manifest.Counts.Folders == 2
                && createdBackup.Manifest.Counts.Messages == expectedMessages
                && createdBackup.Manifest.Counts.Attachments == expectedAttachments
                && createdBackup.Manifest.Counts.OutgoingMessages == expectedOutgoing
                && createdBackup.Manifest.Counts.BlobFiles >= 2
                && createdBackup.Manifest.Counts.BlobBytes > 0
                && createdBackup.Manifest.Counts.CertificateFiles == 1
                && !createdBackup.Manifest.IncludesSecretsKey
                && createdBackup.Manifest.Entries.Any(static entry => entry.Path == "mailbridge.db")
                && createdBackup.Manifest.Entries.Any(static entry => entry.Path == "certs/mailbridge-self-signed.pem"));

            BackupSummary verifiedBackup = await backupManager.VerifyAsync(backupArchive, cancellationToken).ConfigureAwait(false);
            Check(
                "backup verify accepts the archive it just wrote",
                verifiedBackup.Manifest.Entries.Count == createdBackup.Manifest.Entries.Count
                && verifiedBackup.ArchiveBytes == createdBackup.ArchiveBytes
                && !verifiedBackup.Manifest.IncludesSecretsKey);

            bool duplicateBackupRejected = false;
            try
            {
                await backupManager.CreateAsync(backupArchive, overwrite: false, "0.1.0", cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                duplicateBackupRejected = true;
            }

            Check("backup create refuses to overwrite an existing archive without force", duplicateBackupRejected);
            BackupSummary overwrittenBackup = await backupManager
                .CreateAsync(backupArchive, overwrite: true, "0.1.0", cancellationToken)
                .ConfigureAwait(false);
            Check(
                "backup create overwrites an existing archive with force",
                overwrittenBackup.Manifest.Counts.Messages == createdBackup.Manifest.Counts.Messages);

            string restoreRoot = Path.Combine(root, "restored");
            string restoreDatabase = Path.Combine(restoreRoot, "mailbridge.db");
            string restoreBlobRoot = Path.Combine(restoreRoot, "messages");
            BackupManager restoreManager = new(restoreRoot, restoreDatabase, restoreBlobRoot);
            RestoreSummary restored = await restoreManager.RestoreAsync(backupArchive, force: false, cancellationToken).ConfigureAwait(false);
            Check(
                "restore into an empty directory succeeds without force",
                restored.PreRestoreDirectory is null && File.Exists(restoreDatabase));

            SqliteMailStore restoredStore = new(restoreDatabase, new BlobStore(restoreBlobRoot));
            await restoredStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
            Account? restoredAccount = await restoredStore.GetAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
            Check(
                "restored store keeps the accounts, folders and messages",
                restoredAccount is not null
                && restoredAccount.DisplayName == "Self Check Updated"
                && restoredAccount.Paused
                && (await restoredStore.ListFoldersAsync(account.Id, cancellationToken).ConfigureAwait(false)).Count == 2
                && await restoredStore.CountMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 1
                && (await restoredStore.ListOutgoingAsync(null, 10, cancellationToken).ConfigureAwait(false)).Count == 2);
            Message? restoredMessage = await restoredStore
                .FindMessageAsync(archive.Id, "provider-message-1", cancellationToken)
                .ConfigureAwait(false);
            bool restoredContentMatches = false;
            if (restoredMessage is not null)
            {
                await using Stream restoredStream = await restoredStore
                    .OpenMessageContentAsync(restoredMessage, cancellationToken)
                    .ConfigureAwait(false);
                byte[] roundTripped = await ReadAllBytesAsync(restoredStream, cancellationToken).ConfigureAwait(false);
                restoredContentMatches = roundTripped.AsSpan().SequenceEqual(content);
            }

            Check("restored message content matches the original bytes", restoredContentMatches);
            IReadOnlyList<AccountEnvironmentEntry> restoredEnvironment = await restoredStore
                .ListAccountEnvironmentAsync(account.Id, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "restored environment variables from another instance need re-entry",
                restoredEnvironment is [var restoredVariable]
                && restoredVariable.Name == "MAILBRIDGE_PROBE_PASSWORD"
                && !restoredVariable.Readable
                && await restoredStore.GetAccountEnvironmentValueAsync(account.Id, "MAILBRIDGE_PROBE_PASSWORD", cancellationToken).ConfigureAwait(false) is null);
            await restoredStore.SetAccountEnvironmentAsync(account.Id, "MAILBRIDGE_PROBE_PASSWORD", "new-instance-secret", cancellationToken).ConfigureAwait(false);
            Check(
                "a restored environment variable can be re-entered on the new instance",
                await restoredStore.GetAccountEnvironmentValueAsync(account.Id, "MAILBRIDGE_PROBE_PASSWORD", cancellationToken).ConfigureAwait(false)
                == "new-instance-secret"
                && (await restoredStore.ListAccountEnvironmentAsync(account.Id, cancellationToken).ConfigureAwait(false)) is [var reentered] && reentered.Readable);
            byte[] restoredCertificate = await File.ReadAllBytesAsync(
                Path.Combine(restoreRoot, "certs", "mailbridge-self-signed.pem"),
                cancellationToken).ConfigureAwait(false);
            Check("restored certificate matches the original bytes", restoredCertificate.AsSpan().SequenceEqual(certificateBytes));

            string sourceKeyPath = Path.Combine(root, "secrets", "account-secrets.key");
            byte[] sourceKeyBytes = await File.ReadAllBytesAsync(sourceKeyPath, cancellationToken).ConfigureAwait(false);
            string secretsArchivePath = Path.Combine(root, "backup-secrets.zip");
            BackupSummary secretsBackup = await backupManager
                .CreateAsync(
                    secretsArchivePath,
                    overwrite: false,
                    "0.1.0",
                    cancellationToken,
                    progress: null,
                    includeSecrets: true)
                .ConfigureAwait(false);
            BackupSummary verifiedSecretsBackup = await backupManager
                .VerifyAsync(secretsArchivePath, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "backup includes the account secrets key only when requested",
                sourceKeyBytes.Length == AccountSecretProtector.KeySizeBytes
                && !ArchiveContainsEntry(backupArchive, BackupManager.SecretsKeyEntryName)
                && ArchiveContainsEntry(secretsArchivePath, BackupManager.SecretsKeyEntryName)
                && secretsBackup.Manifest.IncludesSecretsKey
                && verifiedSecretsBackup.Manifest.IncludesSecretsKey
                && verifiedSecretsBackup.Manifest.Entries.Any(static entry => entry.Path == BackupManager.SecretsKeyEntryName));

            string restoredKeyPath = Path.Combine(restoreRoot, "secrets", "account-secrets.key");
            byte[] restoredKeyBytes = await File.ReadAllBytesAsync(restoredKeyPath, cancellationToken).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            bool nonEmptyTargetRejected = false;
            try
            {
                await restoreManager.RestoreAsync(backupArchive, force: false, cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                nonEmptyTargetRejected = true;
            }

            Check("restore refuses a non-empty target without force", nonEmptyTargetRejected);
            RestoreSummary forcedRestore = await restoreManager.RestoreAsync(backupArchive, force: true, cancellationToken).ConfigureAwait(false);
            Check(
                "restore with force moves the previous data to a pre-restore folder",
                forcedRestore.PreRestoreDirectory is not null
                && File.Exists(Path.Combine(forcedRestore.PreRestoreDirectory, "mailbridge.db"))
                && File.Exists(restoreDatabase));
            byte[] keyAfterPlainRestore = await File.ReadAllBytesAsync(restoredKeyPath, cancellationToken).ConfigureAwait(false);
            Check(
                "restoring an archive without the key leaves the existing key untouched",
                !forcedRestore.Manifest.IncludesSecretsKey
                && keyAfterPlainRestore.AsSpan().SequenceEqual(restoredKeyBytes)
                && forcedRestore.PreRestoreDirectory is not null
                && !File.Exists(Path.Combine(forcedRestore.PreRestoreDirectory, "secrets", "account-secrets.key")));

            RestoreSummary secretsRestore = await restoreManager
                .RestoreAsync(secretsArchivePath, force: true, cancellationToken)
                .ConfigureAwait(false);
            bool oldKeyPreserved = secretsRestore.PreRestoreDirectory is not null
                && File.Exists(Path.Combine(secretsRestore.PreRestoreDirectory, "secrets", "account-secrets.key"));
            byte[] preRestoreKeyBytes = oldKeyPreserved
                ? await File.ReadAllBytesAsync(
                    Path.Combine(secretsRestore.PreRestoreDirectory!, "secrets", "account-secrets.key"),
                    cancellationToken).ConfigureAwait(false)
                : [];
            byte[] keyAfterSecretsRestore = await File.ReadAllBytesAsync(restoredKeyPath, cancellationToken).ConfigureAwait(false);
            await restoredStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AccountEnvironmentEntry> secretsRestoredEnvironment = await restoredStore
                .ListAccountEnvironmentAsync(account.Id, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "restoring an archive with the key replaces the local key and keeps environment values readable",
                secretsRestore.Manifest.IncludesSecretsKey
                && oldKeyPreserved
                && preRestoreKeyBytes.AsSpan().SequenceEqual(restoredKeyBytes)
                && keyAfterSecretsRestore.AsSpan().SequenceEqual(sourceKeyBytes)
                && secretsRestoredEnvironment is [var secretsVariable]
                && secretsVariable.Name == "MAILBRIDGE_PROBE_PASSWORD"
                && secretsVariable.Readable
                && await restoredStore
                    .GetAccountEnvironmentValueAsync(account.Id, "MAILBRIDGE_PROBE_PASSWORD", cancellationToken)
                    .ConfigureAwait(false) == "replacement-secret");

            string corruptedArchive = Path.Combine(root, "corrupted.zip");
            File.Copy(backupArchive, corruptedArchive, overwrite: true);
            using (ZipArchive corruptedZip = ZipFile.Open(corruptedArchive, ZipArchiveMode.Update))
            {
                ZipArchiveEntry payloadEntry = corruptedZip.Entries
                    .First(static entry => entry.FullName.StartsWith("messages/", StringComparison.Ordinal));
                using Stream payloadStream = payloadEntry.Open();
                using MemoryStream buffer = new();
                payloadStream.CopyTo(buffer);
                byte[] payloadBytes = buffer.ToArray();
                payloadBytes[0] ^= 0xFF;
                payloadStream.SetLength(0);
                payloadStream.Write(payloadBytes, 0, payloadBytes.Length);
            }

            bool corruptedRejected = false;
            try
            {
                await backupManager.VerifyAsync(corruptedArchive, cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                corruptedRejected = true;
            }

            Check("backup verify rejects a corrupted payload", corruptedRejected);

            string keylessRoot = Path.Combine(root, "keyless");
            string keylessDatabase = Path.Combine(keylessRoot, "mailbridge.db");
            string keylessMessages = Path.Combine(keylessRoot, "messages");
            SqliteMailStore keylessStore = new(keylessDatabase, new BlobStore(keylessMessages));
            await keylessStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
            BackupManager keylessManager = new(keylessRoot, keylessDatabase, keylessMessages);
            string keylessArchive = Path.Combine(root, "backup-keyless.zip");
            BackupSummary keylessBackup = await keylessManager
                .CreateAsync(keylessArchive, overwrite: false, "0.1.0", cancellationToken, progress: null, includeSecrets: true)
                .ConfigureAwait(false);
            Check(
                "backup include-secrets succeeds without a key and omits it",
                File.Exists(keylessArchive)
                && !keylessBackup.Manifest.IncludesSecretsKey
                && !ArchiveContainsEntry(keylessArchive, BackupManager.SecretsKeyEntryName)
                && (await keylessManager.VerifyAsync(keylessArchive, cancellationToken).ConfigureAwait(false)).Manifest.IncludesSecretsKey == false);

            string traversalArchive = Path.Combine(root, "traversal.zip");
            File.Copy(backupArchive, traversalArchive, overwrite: true);
            using (ZipArchive traversalZip = ZipFile.Open(traversalArchive, ZipArchiveMode.Update))
            {
                ZipArchiveEntry escapeEntry = traversalZip.CreateEntry("../escape.txt");
                using Stream escapeStream = escapeEntry.Open();
                escapeStream.WriteByte(0x41);
            }

            bool traversalRejected = false;
            try
            {
                await backupManager.VerifyAsync(traversalArchive, cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                traversalRejected = true;
            }

            Check("backup verify rejects an archive with a path traversal entry", traversalRejected);

            string settingsTestRoot = Path.Combine(root, "settings-test");
            InstanceSettingsFile settingsFile = new(settingsTestRoot);
            settingsFile.ApplyChanges(new Dictionary<string, string?>
            {
                [InstanceSettingsCatalog.IntervalSeconds] = "45",
                [InstanceSettingsCatalog.LogMinimumLevel] = "Warning",
                [InstanceSettingsCatalog.BackupDirectory] = "backups-two",
            });
            IReadOnlyDictionary<string, string?> storedSettings = settingsFile.ReadValues();
            Check(
                "settings file stores only the keys that were written",
                settingsFile.Exists
                && storedSettings.Count == 3
                && storedSettings[InstanceSettingsCatalog.IntervalSeconds] == "45"
                && storedSettings[InstanceSettingsCatalog.LogMinimumLevel] == "Warning"
                && storedSettings[InstanceSettingsCatalog.BackupDirectory] == "backups-two");
            settingsFile.ApplyChanges(new Dictionary<string, string?>
            {
                [InstanceSettingsCatalog.IntervalSeconds] = null,
            });
            IReadOnlyDictionary<string, string?> afterRemoval = settingsFile.ReadValues();
            Check(
                "removing a settings key drops it and its empty section",
                !afterRemoval.ContainsKey(InstanceSettingsCatalog.IntervalSeconds)
                && afterRemoval.ContainsKey(InstanceSettingsCatalog.LogMinimumLevel)
                && !File.ReadAllText(settingsFile.Path).Contains("Synchronization", StringComparison.Ordinal));

            IReadOnlyList<InstanceSettingError> settingsErrors = InstanceSettingsCatalog.Validate(new Dictionary<string, string?>
            {
                [InstanceSettingsCatalog.QuickPollSeconds] = "3",
                [InstanceSettingsCatalog.MinRequestDelayMilliseconds] = "500",
                [InstanceSettingsCatalog.MaxRequestDelayMilliseconds] = "100",
            });
            Check(
                "settings validation rejects the quick poll gap and a maximum delay below the minimum",
                settingsErrors.Any(static error => error.Key == InstanceSettingsCatalog.QuickPollSeconds)
                && settingsErrors.Any(static error => error.Key == InstanceSettingsCatalog.MaxRequestDelayMilliseconds));
            InstanceSettingDescriptor? logDescriptor = InstanceSettingsCatalog.Find(InstanceSettingsCatalog.LogMinimumLevel);
            Check(
                "choice settings are normalized case insensitively",
                logDescriptor is not null
                && InstanceSettingsCatalog.TryNormalize(logDescriptor, "warning", out string normalizedLog, out _)
                && normalizedLog == "Warning");

            MailBridgeOptions fingerprintOptions = new();
            string fingerprintOne = InstanceSettingsCatalog.ComputeFingerprint(fingerprintOptions);
            fingerprintOptions.Synchronization.IntervalSeconds = 45;
            string fingerprintTwo = InstanceSettingsCatalog.ComputeFingerprint(fingerprintOptions);
            Check("settings fingerprint changes when a service setting changes", fingerprintOne != fingerprintTwo);

            string? resolvedBackup = InstanceSettingsCatalog.ResolveBackupDirectory("backups-two", settingsTestRoot, Path.Combine(settingsTestRoot, "messages"), Path.Combine(settingsTestRoot, "profiles"), out _);
            string? rejectedBackup = InstanceSettingsCatalog.ResolveBackupDirectory("messages", settingsTestRoot, Path.Combine(settingsTestRoot, "messages"), Path.Combine(settingsTestRoot, "profiles"), out string? rejectedBackupError);
            Check(
                "backup folder resolves relative to the data directory and rejects the messages folder",
                resolvedBackup is not null
                && string.Equals(Path.GetFullPath(resolvedBackup), Path.GetFullPath(Path.Combine(settingsTestRoot, "backups-two")))
                && rejectedBackup is null
                && !string.IsNullOrEmpty(rejectedBackupError));

            string pointerPath = Path.Combine(root, "pointer", "data-directory.json");
            string pointerTarget = Path.Combine(root, "pointer-target");
            string pointerPrevious = Path.Combine(root, "pointer-previous");
            DataDirectoryPointer.Write(
                new DataDirectoryPointer
                {
                    DataDirectory = pointerTarget,
                    PreviousDataDirectory = pointerPrevious,
                    MigratedUtc = DateTimeOffset.UtcNow,
                },
                pointerPath);
            DataDirectoryPointer? pointerRead = DataDirectoryPointer.Read(pointerPath);
            Check(
                "data directory pointer round trips with its previous directory",
                pointerRead is not null
                && string.Equals(Path.GetFullPath(pointerRead.DataDirectory!), Path.GetFullPath(pointerTarget))
                && string.Equals(Path.GetFullPath(pointerRead.PreviousDataDirectory!), Path.GetFullPath(pointerPrevious)));

            string? savedDataDirEnvironment = Environment.GetEnvironmentVariable(MailBridgePaths.DataDirectoryEnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(MailBridgePaths.DataDirectoryEnvironmentVariable, null);
                DataDirectoryResolution pointerResolution = MailBridgePaths.ResolveDataDirectoryWithSource([], pointerPath);
                DataDirectoryResolution argumentResolution = MailBridgePaths.ResolveDataDirectoryWithSource(["--data-dir", Path.Combine(root, "argument-target")], pointerPath);
                Environment.SetEnvironmentVariable(MailBridgePaths.DataDirectoryEnvironmentVariable, Path.Combine(root, "environment-target"));
                DataDirectoryResolution environmentResolution = MailBridgePaths.ResolveDataDirectoryWithSource([], pointerPath);
                Check(
                    "data directory resolution order is argument, environment, pointer, default",
                    pointerResolution.Source == DataDirectorySource.Pointer
                    && pointerResolution.PreviouslyUsedDirectory is not null
                    && argumentResolution.Source == DataDirectorySource.Argument
                    && environmentResolution.Source == DataDirectorySource.Environment);
            }
            finally
            {
                Environment.SetEnvironmentVariable(MailBridgePaths.DataDirectoryEnvironmentVariable, savedDataDirEnvironment);
            }

            DataDirectoryPointer.ClearPreviousDirectory(pointerPath);
            DataDirectoryPointer? pointerAfterClear = DataDirectoryPointer.Read(pointerPath);
            Check(
                "clearing the previous directory keeps the current pointer",
                pointerAfterClear is not null
                && string.Equals(Path.GetFullPath(pointerAfterClear.DataDirectory!), Path.GetFullPath(pointerTarget))
                && string.IsNullOrEmpty(pointerAfterClear.PreviousDataDirectory));

            string settingsJsonPath = Path.Combine(root, "settings.json");
            string settingsJsonContent = "{\"MailBridge\":{\"Synchronization\":{\"IntervalSeconds\":45}}}";
            await File.WriteAllTextAsync(settingsJsonPath, settingsJsonContent, cancellationToken).ConfigureAwait(false);
            string settingsArchivePath = Path.Combine(root, "backup-settings.zip");
            BackupSummary settingsBackup = await backupManager
                .CreateAsync(settingsArchivePath, overwrite: false, "0.1.0", cancellationToken, progress: null, includeSettings: true)
                .ConfigureAwait(false);
            BackupSummary verifiedSettingsBackup = await backupManager.VerifyAsync(settingsArchivePath, cancellationToken).ConfigureAwait(false);
            Check(
                "backup includes the settings file only when requested",
                !createdBackup.Manifest.IncludesSettings
                && !ArchiveContainsEntry(backupArchive, BackupManager.SettingsEntryName)
                && ArchiveContainsEntry(settingsArchivePath, BackupManager.SettingsEntryName)
                && settingsBackup.Manifest.IncludesSettings
                && verifiedSettingsBackup.Manifest.IncludesSettings
                && verifiedSettingsBackup.Manifest.Entries.Any(static entry => entry.Path == BackupManager.SettingsEntryName));

            string restoredSettingsPath = Path.Combine(restoreRoot, "settings.json");
            string oldSettingsContent = "{\"MailBridge\":{\"Synchronization\":{\"IntervalSeconds\":99}}}";
            await File.WriteAllTextAsync(restoredSettingsPath, oldSettingsContent, cancellationToken).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            RestoreSummary settingsRestore = await restoreManager
                .RestoreAsync(settingsArchivePath, force: true, cancellationToken)
                .ConfigureAwait(false);
            string restoredSettingsContent = await File.ReadAllTextAsync(restoredSettingsPath, cancellationToken).ConfigureAwait(false);
            string? movedOldSettings = settingsRestore.PreRestoreDirectory is null
                ? null
                : Path.Combine(settingsRestore.PreRestoreDirectory, "settings.json");
            Check(
                "restoring an archive with settings replaces settings.json and keeps the old file",
                settingsRestore.Manifest.IncludesSettings
                && restoredSettingsContent == settingsJsonContent
                && movedOldSettings is not null
                && File.Exists(movedOldSettings)
                && await File.ReadAllTextAsync(movedOldSettings, cancellationToken).ConfigureAwait(false) == oldSettingsContent);

            string keepSettingsContent = "{\"MailBridge\":{\"Synchronization\":{\"IntervalSeconds\":77}}}";
            await File.WriteAllTextAsync(restoredSettingsPath, keepSettingsContent, cancellationToken).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            RestoreSummary plainRestore = await restoreManager
                .RestoreAsync(backupArchive, force: true, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "restoring an archive without settings leaves settings.json untouched",
                !plainRestore.Manifest.IncludesSettings
                && await File.ReadAllTextAsync(restoredSettingsPath, cancellationToken).ConfigureAwait(false) == keepSettingsContent);

            string migrationSource = Path.Combine(root, "migration-source");
            string migrationSourceDatabase = Path.Combine(migrationSource, "mailbridge.db");
            string migrationSourceMessages = Path.Combine(migrationSource, "messages");
            string migrationSourceProfiles = Path.Combine(migrationSource, "profiles");
            string migrationSourceLogs = Path.Combine(migrationSource, "logs");
            string migrationSourceBackups = Path.Combine(migrationSource, "backups");
            SqliteMailStore migrationStore = new(migrationSourceDatabase, new BlobStore(migrationSourceMessages));
            await migrationStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
            Account migrationAccount = new(
                Guid.NewGuid(),
                "Migration",
                "migration@example.com",
                "mailcom",
                true,
                false,
                DateTimeOffset.UtcNow,
                null,
                null,
                null,
                600000);
            await migrationStore.AddAccountAsync(migrationAccount, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(migrationSourceProfiles);
            await File.WriteAllTextAsync(Path.Combine(migrationSourceProfiles, "profile.txt"), "profile-state", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(migrationSource, "settings.json"), "{\"MailBridge\":{}}", cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(migrationSourceBackups);
            await File.WriteAllBytesAsync(Path.Combine(migrationSourceBackups, "one.zip"), [1, 2, 3], cancellationToken).ConfigureAwait(false);
            MailBridgePaths migrationPaths = new(
                migrationSource,
                migrationSourceDatabase,
                migrationSourceMessages,
                migrationSourceLogs,
                migrationSourceProfiles);
            DataDirectoryMigrator migrator = new(migrationPaths, migrationSourceBackups);

            string migrationTargetOne = Path.Combine(root, "migration-target-one");
            MigrationTargetValidation nestedTarget = DataDirectoryMigrator.ValidateTarget(migrationSource, Path.Combine(migrationSource, "nested"), 0);
            MigrationTargetValidation relativeTarget = DataDirectoryMigrator.ValidateTarget(migrationSource, "relative-target", 0);
            string nonEmptyTarget = Path.Combine(root, "migration-target-nonempty");
            Directory.CreateDirectory(nonEmptyTarget);
            await File.WriteAllTextAsync(Path.Combine(nonEmptyTarget, "existing.txt"), "keep", cancellationToken).ConfigureAwait(false);
            MigrationTargetValidation nonEmptyValidation = DataDirectoryMigrator.ValidateTarget(migrationSource, nonEmptyTarget, 0);
            MigrationTargetValidation validTarget = DataDirectoryMigrator.ValidateTarget(migrationSource, migrationTargetOne, 0);
            Check(
                "migration rejects a nested, relative or non-empty target",
                !nestedTarget.Valid && !relativeTarget.Valid && !nonEmptyValidation.Valid && validTarget.Valid);

            MigrationResult migrationWithoutBackups = await migrator
                .MigrateAsync(migrationTargetOne, includeBackups: false, cancellationToken)
                .ConfigureAwait(false);
            SqliteMailStore migratedStore = new(Path.Combine(migrationTargetOne, "mailbridge.db"), new BlobStore(Path.Combine(migrationTargetOne, "messages")));
            Account? migratedAccount = await migratedStore.GetAccountAsync(migrationAccount.Id, cancellationToken).ConfigureAwait(false);
            Check(
                "migration copies the database, settings and profiles and verifies the copy",
                migrationWithoutBackups.CopiedFiles > 0
                && migratedAccount is not null
                && migratedAccount.Address == migrationAccount.Address
                && File.Exists(Path.Combine(migrationTargetOne, "settings.json"))
                && File.Exists(Path.Combine(migrationTargetOne, "profiles", "profile.txt"))
                && !File.Exists(Path.Combine(migrationTargetOne, "backups", "one.zip"))
                && migrationWithoutBackups.Plan.CopyBackups == false
                && migrationWithoutBackups.Plan.BackupFolderInsideDataDirectory);

            string migrationTargetTwo = Path.Combine(root, "migration-target-two");
            MigrationResult migrationWithBackups = await migrator
                .MigrateAsync(migrationTargetTwo, includeBackups: true, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "migration copies the backup folder when asked and leaves the source untouched",
                migrationWithBackups.Plan.CopyBackups
                && File.Exists(Path.Combine(migrationTargetTwo, "backups", "one.zip"))
                && File.Exists(Path.Combine(migrationSourceBackups, "one.zip"))
                && File.Exists(migrationSourceDatabase)
                && File.Exists(Path.Combine(migrationSourceProfiles, "profile.txt")));

            await store.RemoveAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
            Check(
                "removing the account removes the account row",
                await store.GetAccountAsync(account.Id, cancellationToken).ConfigureAwait(false) is null);
            Check(
                "removing the account keeps the stored mail",
                await store.CountMessagesAsync(archive.Id, cancellationToken).ConfigureAwait(false) == 1);
            Check(
                "removing the account keeps the folders",
                (await store.ListFoldersAsync(account.Id, cancellationToken).ConfigureAwait(false)).Count == 2);
            Check(
                "removing the account removes its environment variables",
                Convert.ToInt64(
                    await QueryScalarAsync(databasePath, "SELECT COUNT(*) FROM account_environment;", cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture) == 0);

            await ExecuteSqlAsync(databasePath, "UPDATE schema_version SET checksum = 'tampered';", cancellationToken).ConfigureAwait(false);
            bool mismatchRejected = false;
            try
            {
                await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MailStoreException)
            {
                mismatchRejected = true;
            }

            Check("a changed migration checksum is rejected, not ignored", mismatchRejected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failed++;
            Console.WriteLine("FAIL  unexpected " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            bool removed = TryDeleteDirectory(root);
            total++;
            if (removed)
            {
                Console.WriteLine("PASS  temporary directory is removed");
            }
            else
            {
                failed++;
                Console.WriteLine("FAIL  temporary directory is removed");
            }
        }

        Console.WriteLine(
            "SelfCheck: " + total.ToString(CultureInfo.InvariantCulture) + " assertions, "
            + failed.ToString(CultureInfo.InvariantCulture) + " failed.");
        return failed == 0 ? 0 : 1;
    }

    private static bool IsStrictlyIncreasing(uint[] values)
    {
        for (int index = 1; index < values.Length; index++)
        {
            if (values[index] <= values[index - 1])
            {
                return false;
            }
        }

        return values.Length > 0;
    }

    private static bool ArchiveContainsEntry(string archivePath, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        return archive.GetEntry(entryName) is not null;
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task<object?> QueryScalarAsync(string databasePath, string sql, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenRawAsync(databasePath, cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteSqlAsync(string databasePath, string sql, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenRawAsync(databasePath, cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SqliteConnection> OpenRawAsync(string databasePath, CancellationToken cancellationToken)
    {
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = databasePath,
            Cache = SqliteCacheMode.Shared,
        };
        SqliteConnection connection = new(builder.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static bool TryDeleteDirectory(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return !Directory.Exists(path);
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }

        return !Directory.Exists(path);
    }
}
