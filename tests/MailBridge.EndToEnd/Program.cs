using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MailBridge.Application;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Mime;
using MailBridge.Core.Security;
using MailBridge.Protocols;
using MailBridge.Service;
using MailBridge.Storage;
using MailBridge.Sync;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using AuthenticationException = MailKit.Security.AuthenticationException;

namespace MailBridge.EndToEnd;

/// <summary>Runs the end to end integration test against the real storage, protocol and application layers.</summary>
internal static class Program
{
    private const string AccountAddress = "e2e@example.test";
    private const string PeerAddress = "peer@example.test";
    private const string Password = "local-secret-123";

    /// <summary>Runs the end to end test and returns zero when every assertion passed.</summary>
    /// <param name="args">The command line arguments, which are unused.</param>
    /// <returns>Zero when every assertion passed, otherwise one.</returns>
    public static async Task<int> Main(string[] args)
    {
        _ = args;
        return await RunAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        int passed = 0;
        int failed = 0;
        object gate = new();

        void Check(string name, bool condition, string detail)
        {
            lock (gate)
            {
                if (condition)
                {
                    passed++;
                }
                else
                {
                    failed++;
                }
            }

            Console.Out.WriteLine((condition ? "[PASS] " : "[FAIL] ") + name + ": " + detail);
            Console.Out.Flush();
        }

        string tempRoot = Path.Combine(
            Path.GetTempPath(),
            "mailbridge-e2e",
            Guid.NewGuid().ToString("N"));
        string messagesDirectory = Path.Combine(tempRoot, "messages");
        string databasePath = Path.Combine(tempRoot, "mailbridge.db");
        string dataDirectory = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(tempRoot);

        ImapServer? imapServer = null;
        SmtpServer? smtpServer = null;
        try
        {
            BlobStore blobs = new(messagesDirectory);
            SqliteMailStore store = new(databasePath, blobs);
            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);

            AccountStateTracker states = new();
            ApplicationServices services = new(store, states);

            OperationResult addResult = await services
                .AddAccountAsync(new AddAccountRequest(AccountAddress, "E2E Test"), cancellationToken)
                .ConfigureAwait(false);
            Check("storage.account.add", addResult.Succeeded, addResult.Message);

            Account? account = await store.FindAccountByAddressAsync(AccountAddress, cancellationToken).ConfigureAwait(false);
            Check(
                "storage.account.read",
                account is not null
                && string.Equals(account.Address, AccountAddress, StringComparison.OrdinalIgnoreCase)
                && account.Enabled
                && !account.Paused,
                account is null
                    ? "account not found"
                    : "id=" + account.Id.ToString("N", CultureInfo.InvariantCulture)
                        + " address=" + account.Address
                        + " enabled=" + account.Enabled.ToString(CultureInfo.InvariantCulture)
                        + " paused=" + account.Paused.ToString(CultureInfo.InvariantCulture));
            if (account is null)
            {
                throw new InvalidOperationException("The test account could not be read back from the store.");
            }

            OperationResult passwordResult = await services
                .SetPasswordAsync(account.Id, Password, cancellationToken)
                .ConfigureAwait(false);
            Check("storage.password.set", passwordResult.Succeeded, passwordResult.Message);

            Account? withPassword = await store.FindAccountByAddressAsync(AccountAddress, cancellationToken).ConfigureAwait(false);
            bool passwordHashed = withPassword is not null
                && !string.IsNullOrEmpty(withPassword.LocalPasswordHash)
                && !string.IsNullOrEmpty(withPassword.LocalPasswordSalt)
                && withPassword.LocalPasswordIterations > 0
                && !string.Equals(withPassword.LocalPasswordHash, Password, StringComparison.Ordinal)
                && !withPassword.LocalPasswordHash!.Contains(Password, StringComparison.Ordinal)
                && PasswordHasher.Verify(
                    Password,
                    withPassword.LocalPasswordHash!,
                    withPassword.LocalPasswordSalt!,
                    withPassword.LocalPasswordIterations);
            Check(
                "storage.password.hashed",
                passwordHashed,
                withPassword is null
                    ? "account not found"
                    : "hashLength=" + (withPassword.LocalPasswordHash?.Length ?? 0).ToString(CultureInfo.InvariantCulture)
                        + " saltLength=" + (withPassword.LocalPasswordSalt?.Length ?? 0).ToString(CultureInfo.InvariantCulture)
                        + " iterations=" + withPassword.LocalPasswordIterations.ToString(CultureInfo.InvariantCulture)
                        + " plaintextEqualsHash=" + string.Equals(withPassword.LocalPasswordHash, Password, StringComparison.Ordinal).ToString(CultureInfo.InvariantCulture));

            ServiceStatus initialStatus = await services
                .GetStatusAsync(DateTimeOffset.UtcNow, [], cancellationToken)
                .ConfigureAwait(false);
            Check(
                "application.status.initial",
                initialStatus.Accounts.Count == 1
                && initialStatus.StoredMessages == 0
                && initialStatus.QueuedMessages == 0
                && initialStatus.Accounts[0].Address == AccountAddress
                && initialStatus.Accounts[0].MessagesStored == 0
                && initialStatus.Accounts[0].Folders == 0,
                "accounts=" + initialStatus.Accounts.Count.ToString(CultureInfo.InvariantCulture)
                    + " storedMessages=" + initialStatus.StoredMessages.ToString(CultureInfo.InvariantCulture)
                    + " queuedMessages=" + initialStatus.QueuedMessages.ToString(CultureInfo.InvariantCulture)
                    + " accountMessages=" + (initialStatus.Accounts.Count > 0
                        ? initialStatus.Accounts[0].MessagesStored.ToString(CultureInfo.InvariantCulture)
                        : "n/a")
                    + " accountFolders=" + (initialStatus.Accounts.Count > 0
                        ? initialStatus.Accounts[0].Folders.ToString(CultureInfo.InvariantCulture)
                        : "n/a"));

            Func<string, string, bool> authenticate = (username, password) =>
            {
                Account? candidate = store
                    .FindAccountByAddressAsync(username.Trim(), CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                return candidate is not null
                    && candidate.Enabled
                    && !string.IsNullOrEmpty(candidate.LocalPasswordHash)
                    && !string.IsNullOrEmpty(candidate.LocalPasswordSalt)
                    && candidate.LocalPasswordIterations > 0
                    && PasswordHasher.Verify(
                        password,
                        candidate.LocalPasswordHash!,
                        candidate.LocalPasswordSalt!,
                        candidate.LocalPasswordIterations);
            };
            Func<string, string, bool> senderAllowed = (authenticatedAddress, envelopeSender) =>
                string.Equals(authenticatedAddress.Trim(), envelopeSender.Trim(), StringComparison.OrdinalIgnoreCase);

            ImapOptions imapOptions = new()
            {
                BindAddress = "127.0.0.1",
                Port = 0,
                Enabled = true,
                MaxConnections = 8,
                IdleTimeoutSeconds = 60,
                ServerName = "MailBridge",
            };
            SmtpOptions smtpOptions = new()
            {
                BindAddress = "127.0.0.1",
                Port = 0,
                Enabled = true,
                MaxConnections = 8,
                IdleTimeoutSeconds = 60,
                MaxMessageSizeBytes = 1024 * 1024,
            };
            SecurityOptions securityOptions = new() { GenerateSelfSignedCertificate = true };

            imapServer = new ImapServer(
                store,
                blobs,
                imapOptions,
                authenticate,
                securityOptions,
                dataDirectory,
                implicitTls: true,
                allowStartTls: false);
            smtpServer = new SmtpServer(
                store,
                blobs,
                smtpOptions,
                authenticate,
                senderAllowed,
                securityOptions,
                dataDirectory,
                implicitTls: false,
                allowStartTls: true);

            await imapServer.StartAsync(cancellationToken).ConfigureAwait(false);
            await smtpServer.StartAsync(cancellationToken).ConfigureAwait(false);
            int imapPort = ParsePort(imapServer.Endpoint);
            int smtpPort = ParsePort(smtpServer.Endpoint);
            Check(
                "listener.imap.started",
                imapServer.IsRunning
                && imapPort > 0
                && imapServer.Protocol == "IMAP"
                && imapServer.Endpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal),
                "protocol=" + imapServer.Protocol
                    + " endpoint=" + imapServer.Endpoint
                    + " port=" + imapPort.ToString(CultureInfo.InvariantCulture)
                    + " isRunning=" + imapServer.IsRunning.ToString(CultureInfo.InvariantCulture));
            Check(
                "listener.smtp.started",
                smtpServer.IsRunning
                && smtpPort > 0
                && smtpServer.Protocol == "SMTP"
                && smtpServer.Endpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal),
                "protocol=" + smtpServer.Protocol
                    + " endpoint=" + smtpServer.Endpoint
                    + " port=" + smtpPort.ToString(CultureInfo.InvariantCulture)
                    + " isRunning=" + smtpServer.IsRunning.ToString(CultureInfo.InvariantCulture));
            async Task<ImapClient> ConnectImapAuthedAsync()
            {
                ImapClient client = new();
                client.ServerCertificateValidationCallback = AcceptSelfSigned;
                await client.ConnectAsync("127.0.0.1", imapPort, SecureSocketOptions.SslOnConnect, cancellationToken)
                    .ConfigureAwait(false);
                await client.AuthenticateAsync(AccountAddress, Password, cancellationToken).ConfigureAwait(false);
                return client;
            }

            async Task<IMailFolder> OpenInboxAsync(ImapClient client)
            {
                IList<IMailFolder> folders = await client
                    .GetFoldersAsync(client.PersonalNamespaces[0], StatusItems.None, false, cancellationToken)
                    .ConfigureAwait(false);
                IMailFolder inboxFolder = folders.FirstOrDefault(
                    static folder => string.Equals(folder.FullName, "INBOX", StringComparison.OrdinalIgnoreCase))
                    ?? client.Inbox;
                await inboxFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
                return inboxFolder;
            }

            async Task DisconnectImapAsync(ImapClient client)
            {
                try
                {
                    if (client.IsConnected)
                    {
                        await client.DisconnectAsync(quit: true, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or ImapProtocolException or ObjectDisposedException)
                {
                }
            }

            using ImapClient imap = new();
            imap.ServerCertificateValidationCallback = AcceptSelfSigned;
            await imap.ConnectAsync("127.0.0.1", imapPort, SecureSocketOptions.SslOnConnect, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "imap.connect.implicit-tls",
                imap.IsConnected && imap.IsSecure,
                "connected=" + imap.IsConnected.ToString(CultureInfo.InvariantCulture)
                    + " secure=" + imap.IsSecure.ToString(CultureInfo.InvariantCulture));
            Check(
                "listener.tls-certificate-cached",
                File.Exists(Path.Combine(dataDirectory, "certs", "mailbridge-self-signed.pem")),
                "cached certificate exists=" + File.Exists(Path.Combine(dataDirectory, "certs", "mailbridge-self-signed.pem"))
                    + " under " + Path.Combine(dataDirectory, "certs"));

            bool wrongPasswordRejected = false;
            string wrongPasswordDetail = string.Empty;
            try
            {
                await imap.AuthenticateAsync(AccountAddress, "definitely-the-wrong-password", cancellationToken)
                    .ConfigureAwait(false);
                wrongPasswordDetail = "authentication unexpectedly succeeded";
            }
            catch (AuthenticationException ex)
            {
                wrongPasswordRejected = true;
                wrongPasswordDetail = "AuthenticationException: " + ex.Message;
            }
            catch (ImapCommandException ex)
            {
                wrongPasswordRejected = true;
                wrongPasswordDetail = "ImapCommandException: " + ex.Message;
            }

            Check("imap.auth.wrong-password", wrongPasswordRejected, wrongPasswordDetail);
            await imap.DisconnectAsync(quit: true, cancellationToken).ConfigureAwait(false);

            using ImapClient imapAuthed = await ConnectImapAuthedAsync().ConfigureAwait(false);
            Check(
                "imap.auth.correct",
                imapAuthed.IsAuthenticated,
                "authenticated=" + imapAuthed.IsAuthenticated.ToString(CultureInfo.InvariantCulture)
                    + " capabilities=" + string.Join(",", imapAuthed.Capabilities));

            FolderNamespaceCollection namespaces = imapAuthed.PersonalNamespaces;
            IMailFolder initialInbox = await imapAuthed
                .GetFolderAsync("INBOX", cancellationToken)
                .ConfigureAwait(false);
            IList<IMailFolder> initialFolders = await imapAuthed
                .GetFoldersAsync(imapAuthed.PersonalNamespaces[0], StatusItems.None, false, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "imap.list.initial",
                namespaces.Count > 0 && initialFolders.Count == 0,
                "namespaces=" + namespaces.Count.ToString(CultureInfo.InvariantCulture)
                    + " folders=" + initialFolders.Count.ToString(CultureInfo.InvariantCulture)
                    + " inboxFullName=" + initialInbox.FullName);

            DateTimeOffset messageDate = new(2024, 1, 2, 10, 0, 0, TimeSpan.Zero);
            const string messageIdHeader = "<e2e-hello@example.test>";
            byte[] attachmentContent = Encoding.UTF8.GetBytes("Attachment text for the end to end test.\r\n");
            byte[] mime = MimeBuilder.Build(new MimeBuilderInput(
                MessageId: messageIdHeader,
                From: AccountAddress,
                To: [PeerAddress],
                Cc: [],
                Bcc: [],
                ReplyTo: string.Empty,
                Subject: "End to end hello",
                DateUtc: messageDate,
                HtmlBody: Encoding.UTF8.GetBytes("<p>Hello from the MailBridge end to end test.</p>"),
                PlainTextBody: null,
                Attachments: [new MimeAttachment("note.txt", "text/plain; charset=utf-8", attachmentContent)],
                ProviderId: "mailcom",
                ProviderMessageId: "e2e-provider-1",
                CapturedAtUtc: messageDate));
            using MimeMessage builtMimeMessage = MimeMessage.Load(new MemoryStream(mime, writable: false));
            string attachmentContentType = (builtMimeMessage.Body as Multipart)?
                .LastOrDefault()?.ContentType.MimeType ?? "text/plain";

            Guid folderId = Guid.NewGuid();
            Folder inboxRow = new(
                folderId,
                account.Id,
                "INBOX",
                "INBOX",
                "INBOX",
                "INBOX",
                [],
                true,
                true,
                false,
                null,
                1,
                1);
            Folder storedFolder = await store.UpsertFolderAsync(inboxRow, cancellationToken).ConfigureAwait(false);
            uint uid = await store.AllocateUidAsync(storedFolder.Id, cancellationToken).ConfigureAwait(false);

            string contentHash = await blobs.WriteAsync(account.Id, mime, cancellationToken).ConfigureAwait(false);
            string attachmentHash = await blobs.WriteAsync(account.Id, attachmentContent, cancellationToken).ConfigureAwait(false);
            string dateText = messageDate.ToUniversalTime()
                .ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture) + "+0000";
            string envelope = ImapStructure.BuildEnvelope(
                dateText,
                "End to end hello",
                AccountAddress,
                [PeerAddress],
                [],
                [],
                string.Empty,
                messageIdHeader);
            string bodyStructure = ImapStructure.BuildBodyStructure(mime);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            Message messageRow = new(
                Guid.NewGuid(),
                account.Id,
                storedFolder.Id,
                "e2e-provider-1",
                uid,
                "End to end hello",
                AccountAddress,
                [PeerAddress],
                [],
                [],
                string.Empty,
                messageIdHeader,
                messageDate,
                messageDate,
                mime.LongLength,
                false,
                false,
                null,
                null,
                IngestState.Complete,
                MessageFidelity.Reconstructed,
                contentHash,
                envelope,
                bodyStructure,
                false,
                now,
                now);
            Message storedMessage = await store.UpsertMessageAsync(messageRow, cancellationToken).ConfigureAwait(false);
            Attachment attachmentRow = new(
                Guid.NewGuid(),
                storedMessage.Id,
                "e2e-attachment-1",
                "note.txt",
                attachmentContentType,
                attachmentContent.LongLength,
                string.Empty,
                false,
                attachmentHash);
            Attachment storedAttachment = await store.UpsertAttachmentAsync(attachmentRow, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<Attachment> attachments = await store.ListAttachmentsAsync(storedMessage.Id, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "storage.seed.message",
                uid == 1
                && storedFolder.UidValidity == 1
                && storedFolder.UidNext == 1
                && storedMessage.LocalUid == 1
                && storedMessage.SizeBytes == mime.LongLength
                && storedMessage.ContentHash == contentHash
                && storedFolder.ProviderFolderId == "INBOX"
                && storedFolder.FullName == "INBOX"
                && storedFolder.Type == "INBOX"
                && storedFolder.Flags.Count == 0
                && storedAttachment.MessageId == storedMessage.Id
                && storedAttachment.FileName == "note.txt"
                && storedAttachment.ContentType == attachmentContentType
                && string.Equals(attachmentContentType, "text/plain", StringComparison.OrdinalIgnoreCase)
                && attachments.Count == 1
                && await blobs.ExistsAsync(account.Id, contentHash, cancellationToken).ConfigureAwait(false),
                "uid=" + uid.ToString(CultureInfo.InvariantCulture)
                    + " localUid=" + storedMessage.LocalUid.ToString(CultureInfo.InvariantCulture)
                    + " mimeBytes=" + mime.LongLength.ToString(CultureInfo.InvariantCulture)
                    + " storedSize=" + storedMessage.SizeBytes.ToString(CultureInfo.InvariantCulture)
                    + " attachmentContentType=" + attachmentContentType
                    + " bodyStructure=" + bodyStructure
                    + " envelope=" + envelope);

            IList<IMailFolder> afterSeedFolders = await imapAuthed
                .GetFoldersAsync(imapAuthed.PersonalNamespaces[0], StatusItems.None, false, cancellationToken)
                .ConfigureAwait(false);
            IMailFolder inbox = afterSeedFolders.FirstOrDefault(
                static folder => string.Equals(folder.FullName, "INBOX", StringComparison.OrdinalIgnoreCase))
                ?? imapAuthed.Inbox;
            Check(
                "imap.list",
                afterSeedFolders.Count == 1
                && string.Equals(inbox.FullName, "INBOX", StringComparison.OrdinalIgnoreCase),
                "folders=" + afterSeedFolders.Count.ToString(CultureInfo.InvariantCulture)
                    + " names=[" + string.Join(",", afterSeedFolders.Select(static folder => folder.FullName)) + "]"
                    + " delimiter=" + inbox.DirectorySeparator);

            await inbox.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            Check(
                "imap.select.inbox",
                inbox.IsOpen
                && inbox.Count == 1
                && inbox.UidValidity == 1
                && inbox.UidNext is { } selectedUidNext
                && selectedUidNext.Id == 2,
                "isOpen=" + inbox.IsOpen.ToString(CultureInfo.InvariantCulture)
                    + " count=" + inbox.Count.ToString(CultureInfo.InvariantCulture)
                    + " uidValidity=" + inbox.UidValidity.ToString(CultureInfo.InvariantCulture)
                    + " uidNext=" + (inbox.UidNext?.ToString() ?? "(null)")
                    + " access=" + inbox.Access);

            bool summaryFetchFailed;
            try
            {
                IList<IMessageSummary> summaries = await inbox
                    .FetchAsync(
                        [new UniqueId(uid)],
                        MessageSummaryItems.UniqueId
                            | MessageSummaryItems.Flags
                            | MessageSummaryItems.Envelope
                            | MessageSummaryItems.BodyStructure
                            | MessageSummaryItems.Size,
                        cancellationToken)
                    .ConfigureAwait(false);
                IMessageSummary? summary = summaries.FirstOrDefault();
                Check(
                    "imap.fetch.summary",
                    summaries.Count == 1
                    && summary is not null
                    && summary.UniqueId.Id == uid
                    && summary.Envelope is not null
                    && string.Equals(summary.Envelope.Subject, "End to end hello", StringComparison.Ordinal)
                    && summary.Envelope.From.Mailboxes.Any(static mailbox => mailbox.Address == AccountAddress)
                    && summary.Envelope.To.Mailboxes.Any(static mailbox => mailbox.Address == PeerAddress)
                    && summary.Size == mime.LongLength
                    && summary.Body is not null,
                    summary is null
                        ? "summaries=" + summaries.Count.ToString(CultureInfo.InvariantCulture)
                        : "summaries=" + summaries.Count.ToString(CultureInfo.InvariantCulture)
                            + " uid=" + summary.UniqueId.Id.ToString(CultureInfo.InvariantCulture)
                            + " flags=[" + summary.Flags + "]"
                            + " subject=" + (summary.Envelope?.Subject ?? "(null)")
                            + " from=" + string.Join(",", summary.Envelope?.From.Mailboxes.Select(static mailbox => mailbox.Address) ?? [])
                            + " to=" + string.Join(",", summary.Envelope?.To.Mailboxes.Select(static mailbox => mailbox.Address) ?? [])
                            + " size=" + Convert.ToString(summary.Size, CultureInfo.InvariantCulture)
                            + " bodyType=" + (summary.Body?.GetType().Name ?? "(null)")
                            + " body=" + (summary.Body?.ToString() ?? "(null)"));
                summaryFetchFailed = false;
            }
            catch (Exception ex) when (ex is ImapProtocolException or FormatException or IOException or InvalidOperationException)
            {
                summaryFetchFailed = true;
                Check(
                    "imap.fetch.summary",
                    false,
                    "Fetch(UID FLAGS ENVELOPE BODYSTRUCTURE RFC822.SIZE) failed: "
                        + ex.GetType().Name + ": " + ex.Message);
            }

            if (summaryFetchFailed)
            {
                using (ImapClient metadataClient = await ConnectImapAuthedAsync().ConfigureAwait(false))
                {
                    try
                    {
                        IMailFolder metadataInbox = await OpenInboxAsync(metadataClient).ConfigureAwait(false);
                        IList<IMessageSummary> metadata = await metadataInbox
                            .FetchAsync(
                                [new UniqueId(uid)],
                                MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Size,
                                cancellationToken)
                            .ConfigureAwait(false);
                        IMessageSummary? metadataSummary = metadata.FirstOrDefault();
                        Check(
                            "imap.fetch.uid-flags-size",
                            metadata.Count == 1
                            && metadataSummary is not null
                            && metadataSummary.UniqueId.Id == uid
                            && metadataSummary.Flags == MessageFlags.None
                            && metadataSummary.Size == mime.LongLength,
                            metadataSummary is null
                                ? "summaries=" + metadata.Count.ToString(CultureInfo.InvariantCulture)
                                : "uid=" + metadataSummary.UniqueId.Id.ToString(CultureInfo.InvariantCulture)
                                    + " flags=[" + metadataSummary.Flags + "]"
                                    + " size=" + Convert.ToString(metadataSummary.Size, CultureInfo.InvariantCulture)
                                    + " storedBytes=" + mime.LongLength.ToString(CultureInfo.InvariantCulture));
                    }
                    catch (Exception ex) when (ex is ImapProtocolException or FormatException or IOException or InvalidOperationException)
                    {
                        Check(
                            "imap.fetch.uid-flags-size",
                            false,
                            "Fetch(UID FLAGS RFC822.SIZE) failed: " + ex.GetType().Name + ": " + ex.Message);
                    }

                    await DisconnectImapAsync(metadataClient).ConfigureAwait(false);
                }

                using (ImapClient structureClient = await ConnectImapAuthedAsync().ConfigureAwait(false))
                {
                    try
                    {
                        IMailFolder structureInbox = await OpenInboxAsync(structureClient).ConfigureAwait(false);
                        IList<IMessageSummary> structured = await structureInbox
                            .FetchAsync([new UniqueId(uid)], MessageSummaryItems.BodyStructure, cancellationToken)
                            .ConfigureAwait(false);
                        IMessageSummary? structuredSummary = structured.FirstOrDefault();
                        Check(
                            "imap.fetch.bodystructure",
                            structured.Count == 1
                            && structuredSummary?.Body is not null,
                            structuredSummary is null
                                ? "summaries=" + structured.Count.ToString(CultureInfo.InvariantCulture)
                                : "bodyType=" + (structuredSummary.Body?.GetType().Name ?? "(null)")
                                    + " body=" + (structuredSummary.Body?.ToString() ?? "(null)"));
                    }
                    catch (Exception ex) when (ex is ImapProtocolException or FormatException or IOException or InvalidOperationException)
                    {
                        Check(
                            "imap.fetch.bodystructure",
                            false,
                            "Fetch(BODYSTRUCTURE) failed: " + ex.GetType().Name + ": " + ex.Message);
                    }

                    await DisconnectImapAsync(structureClient).ConfigureAwait(false);
                }
            }

            using ImapClient dataClient = await ConnectImapAuthedAsync().ConfigureAwait(false);
            IMailFolder dataInbox = await OpenInboxAsync(dataClient).ConfigureAwait(false);
            Check(
                "imap.select.inbox.reconnect",
                dataInbox.IsOpen && dataInbox.Count == 1,
                "isOpen=" + dataInbox.IsOpen.ToString(CultureInfo.InvariantCulture)
                    + " count=" + dataInbox.Count.ToString(CultureInfo.InvariantCulture));

            IList<UniqueId> unseen = await dataInbox.SearchAsync(SearchQuery.NotSeen, cancellationToken).ConfigureAwait(false);
            IList<UniqueId> all = await dataInbox.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false);
            Check(
                "imap.search",
                unseen.Count == 1
                && unseen[0].Id == uid
                && all.Count == 1
                && all[0].Id == uid,
                "UNSEEN=[" + string.Join(",", unseen.Select(static id => id.Id.ToString(CultureInfo.InvariantCulture))) + "]"
                    + " ALL=[" + string.Join(",", all.Select(static id => id.Id.ToString(CultureInfo.InvariantCulture))) + "]");

            byte[] fetchedMime = [];
            string uidStreamFailure = string.Empty;
            try
            {
                await using Stream stream = await dataInbox.GetStreamAsync(new UniqueId(uid), cancellationToken).ConfigureAwait(false);
                using MemoryStream buffer = new();
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                fetchedMime = buffer.ToArray();
            }
            catch (Exception ex) when (ex is ImapProtocolException or IOException or MessageNotFoundException or InvalidOperationException)
            {
                uidStreamFailure = ex.GetType().Name + ": " + ex.Message;
            }

            Check(
                "imap.fetch.raw-bytes.uid",
                fetchedMime.Length > 0 && fetchedMime.AsSpan().SequenceEqual(mime),
                uidStreamFailure.Length > 0
                    ? "GetStreamAsync(uid) failed: " + uidStreamFailure
                        + " (server UID FETCH response omitted the implicit UID item)"
                    : "fetchedBytes=" + fetchedMime.Length.ToString(CultureInfo.InvariantCulture)
                        + " storedBytes=" + mime.Length.ToString(CultureInfo.InvariantCulture)
                        + " byteIdentical=" + fetchedMime.AsSpan().SequenceEqual(mime).ToString(CultureInfo.InvariantCulture));

            byte[] sequenceMime;
            await using (Stream stream = await dataInbox.GetStreamAsync(0, cancellationToken).ConfigureAwait(false))
            {
                using MemoryStream buffer = new();
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                sequenceMime = buffer.ToArray();
            }

            Check(
                "imap.fetch.raw-bytes",
                sequenceMime.AsSpan().SequenceEqual(mime),
                "fetchedBytes=" + sequenceMime.Length.ToString(CultureInfo.InvariantCulture)
                    + " storedBytes=" + mime.Length.ToString(CultureInfo.InvariantCulture)
                    + " byteIdentical=" + sequenceMime.AsSpan().SequenceEqual(mime).ToString(CultureInfo.InvariantCulture)
                    + " fetchedSha256=" + Convert.ToHexStringLower(SHA256.HashData(sequenceMime))
                    + " storedSha256=" + contentHash);

            byte[] textPartBytes = [];
            string textPartFailure = string.Empty;
            try
            {
                await using Stream stream = await dataInbox
                    .GetStreamAsync(0, "1", cancellationToken)
                    .ConfigureAwait(false);
                using MemoryStream buffer = new();
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                textPartBytes = buffer.ToArray();
            }
            catch (Exception ex) when (ex is ImapProtocolException or IOException or MessageNotFoundException or InvalidOperationException)
            {
                textPartFailure = ex.GetType().Name + ": " + ex.Message;
            }

            string textPart = Encoding.UTF8.GetString(textPartBytes);
            Check(
                "imap.fetch.text-part",
                textPartFailure.Length == 0
                && textPartBytes.Length > 0
                && textPart.Contains("Hello from the MailBridge end to end test.", StringComparison.Ordinal),
                textPartFailure.Length > 0
                    ? "GetStream(sequence, \"1\") failed: " + textPartFailure
                    : "part=1 bytes=" + textPartBytes.Length.ToString(CultureInfo.InvariantCulture)
                        + " text=" + textPart.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal));

            await dataInbox.AddFlagsAsync(new UniqueId(uid), MessageFlags.Seen, silent: false, cancellationToken)
                .ConfigureAwait(false);
            Message? afterSeen = await store.FindMessageByUidAsync(storedFolder.Id, uid, cancellationToken).ConfigureAwait(false);
            Check(
                "imap.store.seen.persisted",
                afterSeen is not null
                && afterSeen.IsRead
                && afterSeen.PendingRead == true,
                afterSeen is null
                    ? "message row not found"
                    : "IsRead=" + afterSeen.IsRead.ToString(CultureInfo.InvariantCulture)
                        + " PendingRead=" + (afterSeen.PendingRead?.ToString(CultureInfo.InvariantCulture) ?? "(null)")
                        + " IsFlagged=" + afterSeen.IsFlagged.ToString(CultureInfo.InvariantCulture)
                        + " PendingFlagged=" + (afterSeen.PendingFlagged?.ToString(CultureInfo.InvariantCulture) ?? "(null)"));
            await dataInbox.CloseAsync(expunge: false, cancellationToken).ConfigureAwait(false);
            await DisconnectImapAsync(dataClient).ConfigureAwait(false);
            await DisconnectImapAsync(imapAuthed).ConfigureAwait(false);

            using SmtpClient wrongSmtp = new();
            wrongSmtp.ServerCertificateValidationCallback = AcceptSelfSigned;
            await wrongSmtp.ConnectAsync("127.0.0.1", smtpPort, SecureSocketOptions.StartTls, cancellationToken)
                .ConfigureAwait(false);
            bool smtpWrongRejected = false;
            string smtpWrongDetail = string.Empty;
            try
            {
                await wrongSmtp.AuthenticateAsync(AccountAddress, "definitely-the-wrong-password", cancellationToken)
                    .ConfigureAwait(false);
                smtpWrongDetail = "authentication unexpectedly succeeded";
            }
            catch (AuthenticationException ex)
            {
                smtpWrongRejected = true;
                smtpWrongDetail = "AuthenticationException: " + ex.Message;
            }
            catch (SmtpCommandException ex)
            {
                smtpWrongRejected = true;
                smtpWrongDetail = "SmtpCommandException: status=" + ex.StatusCode
                    + " message=" + ex.Message;
            }

            Check(
                "smtp.starttls.connect",
                wrongSmtp.IsConnected && wrongSmtp.IsSecure,
                "connected=" + wrongSmtp.IsConnected.ToString(CultureInfo.InvariantCulture)
                    + " secure=" + wrongSmtp.IsSecure.ToString(CultureInfo.InvariantCulture));
            Check("smtp.auth.wrong-password", smtpWrongRejected, smtpWrongDetail);
            await wrongSmtp.DisconnectAsync(quit: true, cancellationToken).ConfigureAwait(false);

            using SmtpClient smtp = new();
            smtp.ServerCertificateValidationCallback = AcceptSelfSigned;
            await smtp.ConnectAsync("127.0.0.1", smtpPort, SecureSocketOptions.StartTls, cancellationToken)
                .ConfigureAwait(false);
            await smtp.AuthenticateAsync(AccountAddress, Password, cancellationToken).ConfigureAwait(false);
            Check(
                "smtp.auth.correct",
                smtp.IsAuthenticated && smtp.IsSecure,
                "authenticated=" + smtp.IsAuthenticated.ToString(CultureInfo.InvariantCulture)
                    + " secure=" + smtp.IsSecure.ToString(CultureInfo.InvariantCulture));

            const string otherSender = "mallory@example.test";
            MimeMessage refusedMessage = new();
            refusedMessage.From.Add(MailboxAddress.Parse(AccountAddress));
            refusedMessage.To.Add(MailboxAddress.Parse(PeerAddress));
            refusedMessage.Subject = "Refused sender";
            refusedMessage.Body = new TextPart("plain") { Text = "This message must not be queued." };
            bool otherSenderRefused = false;
            string otherSenderDetail = string.Empty;
            try
            {
                await smtp.SendAsync(
                    refusedMessage,
                    new MailboxAddress("Other", otherSender),
                    [new MailboxAddress("Peer", PeerAddress)],
                    cancellationToken).ConfigureAwait(false);
                otherSenderDetail = "SendAsync unexpectedly accepted envelope sender " + otherSender;
            }
            catch (SmtpCommandException ex)
            {
                otherSenderRefused = (int)ex.StatusCode is >= 500 and < 600;
                otherSenderDetail = "status=" + ex.StatusCode + " (" + ((int)ex.StatusCode).ToString(CultureInfo.InvariantCulture) + ")"
                    + " errorCode=" + ex.ErrorCode
                    + " errorType=" + ex.ErrorType
                    + " response=" + ex.ResponseText
                    + " message=" + ex.Message;
            }

            Check("smtp.sender.other-refused", otherSenderRefused, otherSenderDetail);

            IReadOnlyList<OutgoingMessage> queueAfterRefusal = await store
                .ListOutgoingAsync(null, 10, cancellationToken)
                .ConfigureAwait(false);
            Check(
                "smtp.sender.other-not-queued",
                queueAfterRefusal.Count == 0,
                "queued=" + queueAfterRefusal.Count.ToString(CultureInfo.InvariantCulture));

            MimeMessage outgoing = new();
            outgoing.From.Add(MailboxAddress.Parse(AccountAddress));
            outgoing.To.Add(MailboxAddress.Parse(PeerAddress));
            outgoing.Subject = "End to end SMTP hello";
            outgoing.Date = new DateTimeOffset(2024, 1, 2, 11, 0, 0, TimeSpan.Zero);
            outgoing.MessageId = "<e2e-smtp-hello@example.test>";
            outgoing.Body = new TextPart("plain") { Text = "Hello from the MailBridge end to end SMTP client." };
            using MemoryStream expectedBuffer = new();
            outgoing.WriteTo(expectedBuffer);
            byte[] expectedMime = expectedBuffer.ToArray();

            bool acceptedSend = false;
            string sendDetail = string.Empty;
            try
            {
                await smtp.SendAsync(
                    outgoing,
                    new MailboxAddress("E2E", AccountAddress),
                    [new MailboxAddress("Peer", PeerAddress)],
                    cancellationToken).ConfigureAwait(false);
                acceptedSend = true;
                sendDetail = "SendAsync completed";
            }
            catch (Exception ex) when (ex is SmtpCommandException or SmtpProtocolException or IOException)
            {
                sendDetail = ex.GetType().Name + ": " + ex.Message;
            }

            Check("smtp.send.accepted", acceptedSend, sendDetail);
            await smtp.DisconnectAsync(quit: true, cancellationToken).ConfigureAwait(false);

            IReadOnlyList<OutgoingMessage> queue = await store
                .ListOutgoingAsync(null, 10, cancellationToken)
                .ConfigureAwait(false);
            OutgoingMessage? queued = queue.FirstOrDefault();
            Check(
                "smtp.queue.row",
                queue.Count == 1
                && queued is not null
                && queued.State == OutgoingState.Pending
                && string.Equals(queued.From, AccountAddress, StringComparison.OrdinalIgnoreCase)
                && queued.To.Any(static address => string.Equals(address, PeerAddress, StringComparison.OrdinalIgnoreCase))
                && queued.Attempts == 0
                && !string.IsNullOrEmpty(queued.SubmissionId)
                && string.Equals(queued.Subject, "End to end SMTP hello", StringComparison.Ordinal),
                queued is null
                    ? "queued=0"
                    : "queued=" + queue.Count.ToString(CultureInfo.InvariantCulture)
                        + " state=" + queued.State
                        + " from=" + queued.From
                        + " to=[" + string.Join(",", queued.To) + "]"
                        + " subject=" + queued.Subject
                        + " attempts=" + queued.Attempts.ToString(CultureInfo.InvariantCulture)
                        + " submissionId=" + (string.IsNullOrEmpty(queued.SubmissionId) ? "(empty)" : "present"));

            if (queued is not null)
            {
                byte[] storedBytes;
                await using (Stream contentStream = await store.OpenOutgoingContentAsync(queued, cancellationToken).ConfigureAwait(false))
                {
                    using MemoryStream buffer = new();
                    await contentStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                    storedBytes = buffer.ToArray();
                }

                bool exactBytes = storedBytes.AsSpan().SequenceEqual(expectedMime);
                byte[] normalizedStored = NormalizeCrlf(storedBytes);
                byte[] normalizedExpected = NormalizeCrlf(expectedMime);
                bool equalAfterNormalization = normalizedStored.AsSpan().SequenceEqual(normalizedExpected);
                string storedHash = Convert.ToHexStringLower(SHA256.HashData(storedBytes));
                using MimeMessage parsedStored = MimeMessage.Load(new MemoryStream(storedBytes, writable: false));
                string bodyText = parsedStored.TextBody ?? string.Empty;
                Check(
                    "smtp.outgoing.content",
                    queued.ContentHash == storedHash
                    && parsedStored.Subject == "End to end SMTP hello"
                    && parsedStored.From.Mailboxes.Any(static mailbox => mailbox.Address == AccountAddress)
                    && parsedStored.To.Mailboxes.Any(static mailbox => mailbox.Address == PeerAddress)
                    && bodyText.Contains("Hello from the MailBridge end to end SMTP client.", StringComparison.Ordinal)
                    && equalAfterNormalization,
                    "storedBytes=" + storedBytes.Length.ToString(CultureInfo.InvariantCulture)
                        + " expectedBytes=" + expectedMime.Length.ToString(CultureInfo.InvariantCulture)
                        + " exactByteEqual=" + exactBytes.ToString(CultureInfo.InvariantCulture)
                        + " equalAfterCrlfNormalization=" + equalAfterNormalization.ToString(CultureInfo.InvariantCulture)
                        + " storedHashMatchesRow=" + (queued.ContentHash == storedHash).ToString(CultureInfo.InvariantCulture)
                        + " storedSha256=" + storedHash
                        + " parsedSubject=" + parsedStored.Subject
                        + " parsedBody=" + bodyText.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal));

                if (!equalAfterNormalization)
                {
                    Console.Out.WriteLine(
                        "[INFO] smtp.outgoing.content.stored="
                        + Encoding.UTF8.GetString(storedBytes).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal));
                    Console.Out.WriteLine(
                        "[INFO] smtp.outgoing.content.expected="
                        + Encoding.UTF8.GetString(expectedMime).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal));
                    Console.Out.Flush();
                }
            }

            await imapServer.StopAsync(cancellationToken).ConfigureAwait(false);
            await smtpServer.StopAsync(cancellationToken).ConfigureAwait(false);
            Check(
                "listener.imap.stopped",
                !imapServer.IsRunning,
                "isRunning=" + imapServer.IsRunning.ToString(CultureInfo.InvariantCulture));
            Check(
                "listener.smtp.stopped",
                !smtpServer.IsRunning,
                "isRunning=" + smtpServer.IsRunning.ToString(CultureInfo.InvariantCulture));

            RepeatedFailureReporter failures = new(TimeSpan.FromMinutes(15));
            DateTimeOffset failureStart = DateTimeOffset.UtcNow;
            FailureReportKind firstFailure = failures.Report(account.Id, "the folder list could not be read", failureStart);
            FailureReportKind sameFailure = failures.Report(account.Id, "the folder list could not be read", failureStart.AddMinutes(1));
            FailureReportKind laterFailure = failures.Report(account.Id, "the folder list could not be read", failureStart.AddMinutes(16));
            FailureReportKind changedFailure = failures.Report(account.Id, "a different failure", failureStart.AddMinutes(17));
            bool recovered = failures.Clear(account.Id);
            bool emptyAfterRecovery = failures.TrackedCount == 0;
            Check(
                "application.failure.repeat-quiet",
                firstFailure == FailureReportKind.First
                && sameFailure == FailureReportKind.Silent
                && laterFailure == FailureReportKind.Repeat
                && changedFailure == FailureReportKind.First
                && recovered
                && emptyAfterRecovery,
                "first=" + firstFailure.ToString()
                    + " same=" + sameFailure.ToString()
                    + " later=" + laterFailure.ToString()
                    + " changed=" + changedFailure.ToString()
                    + " recovered=" + recovered.ToString(CultureInfo.InvariantCulture)
                    + " tracked=" + failures.TrackedCount.ToString(CultureInfo.InvariantCulture));

            // The stop reason names the step that failed and changes between passes, so the engine
            // reports a stable key for the cause and the worker can keep the repeat quiet.
            SyncEngine engine = new(store, blobs, new NeedsOperatorTransport(failFolders: true));
            SyncScope scope = new(Since: null, MaxMessagesPerFolder: 10, FetchBodies: true, FetchAttachments: true);
            SyncResult folderFailure = await engine.RunAsync(account.Id, scope, cancellationToken).ConfigureAwait(false);
            SyncEngine folderEngine = new(store, blobs, new NeedsOperatorTransport(failFolders: false));
            SyncResult messageFailure = await folderEngine.RunAsync(account.Id, scope, cancellationToken).ConfigureAwait(false);
            SyncEngine bodyEngine = new(store, blobs, new NeedsOperatorTransport(failFolders: false, failBody: true));
            SyncResult bodyFailure = await bodyEngine.RunAsync(account.Id, scope, cancellationToken).ConfigureAwait(false);
            bool sameKey = string.Equals(folderFailure.FailureKey, messageFailure.FailureKey, StringComparison.Ordinal);
            bool keyIsOperator = string.Equals(folderFailure.FailureKey, SyncFailureKeys.NeedsOperator, StringComparison.Ordinal);
            bool reasonsDiffer = !string.Equals(folderFailure.StopReason, messageFailure.StopReason, StringComparison.Ordinal);
            IReadOnlyList<string> pending = messageFailure.PendingFolders ?? [];
            bool pendingNamesFolder = pending.Contains("INBOX", StringComparer.Ordinal);
            bool bodyKeyIsOperator = string.Equals(bodyFailure.FailureKey, SyncFailureKeys.NeedsOperator, StringComparison.Ordinal);
            bool bodyReasonNamesBody = bodyFailure.StopReason is not null
                && bodyFailure.StopReason.Contains("the body of message", StringComparison.Ordinal);
            RepeatedFailureReporter keyed = new(TimeSpan.FromMinutes(15));
            FailureReportKind keyedFirst = keyed.Report(account.Id, folderFailure.FailureKey ?? string.Empty, DateTimeOffset.UtcNow);
            FailureReportKind keyedSecond = keyed.Report(account.Id, messageFailure.FailureKey ?? string.Empty, DateTimeOffset.UtcNow);
            FailureReportKind keyedThird = keyed.Report(account.Id, bodyFailure.FailureKey ?? string.Empty, DateTimeOffset.UtcNow);
            Check(
                "application.failure.stable-key",
                !folderFailure.Completed
                && !messageFailure.Completed
                && !bodyFailure.Completed
                && keyIsOperator
                && sameKey
                && reasonsDiffer
                && pendingNamesFolder
                && bodyKeyIsOperator
                && bodyReasonNamesBody
                && keyedFirst == FailureReportKind.First
                && keyedSecond == FailureReportKind.Silent
                && keyedThird == FailureReportKind.Silent,
                "folderKey=" + (folderFailure.FailureKey ?? "none")
                    + " messageKey=" + (messageFailure.FailureKey ?? "none")
                    + " bodyKey=" + (bodyFailure.FailureKey ?? "none")
                    + " reasonsDiffer=" + reasonsDiffer.ToString(CultureInfo.InvariantCulture)
                    + " pending=" + string.Join(",", pending)
                    + " first=" + keyedFirst.ToString()
                    + " second=" + keyedSecond.ToString()
                    + " third=" + keyedThird.ToString());

            List<string?> currentFolderChanges = [];
            SyncResult trackedFailure = await folderEngine
                .RunAsync(account.Id, scope, cancellationToken, currentFolderChanges.Add)
                .ConfigureAwait(false);
            AccountStateTracker folderState = new();
            bool currentStartsCleared = folderState.CurrentSyncFolderOf(account.Id) is null;
            folderState.SetPendingFolders(account.Id, ["Archive"]);
            folderState.SetCurrentSyncFolder(account.Id, "INBOX");
            string? currentFolder = folderState.CurrentSyncFolderOf(account.Id);
            folderState.SetCurrentSyncFolder(account.Id, null);
            bool currentCleared = folderState.CurrentSyncFolderOf(account.Id) is null;
            bool pendingKept = folderState.PendingFoldersOf(account.Id).Contains("Archive", StringComparer.Ordinal);
            bool callbackTracksFolder = currentFolderChanges.Count == 2
                && string.Equals(currentFolderChanges[0], "INBOX", StringComparison.Ordinal)
                && currentFolderChanges[1] is null
                && !trackedFailure.Completed;
            Check(
                "application.state.current-folder",
                currentStartsCleared
                && string.Equals(currentFolder, "INBOX", StringComparison.Ordinal)
                && currentCleared
                && pendingKept
                && callbackTracksFolder,
                "startsCleared=" + currentStartsCleared.ToString(CultureInfo.InvariantCulture)
                    + " current=" + (currentFolder ?? "none")
                    + " cleared=" + currentCleared.ToString(CultureInfo.InvariantCulture)
                    + " pending=" + string.Join(",", folderState.PendingFoldersOf(account.Id))
                    + " callback=" + string.Join(",", currentFolderChanges.Select(static folder => folder ?? "none"))
                    + " completed=" + trackedFailure.Completed.ToString(CultureInfo.InvariantCulture));

            // Existing messages in the middle of a folder must be revisited on later passes so
            // provider-side read and flag changes arrive even when they are not on the newest pages
            // or the backfill boundary.
            Account refreshAccount = await store.AddAccountAsync(
                new Account(
                    Guid.NewGuid(),
                    "Refresh Test",
                    "refresh@example.test",
                    "mailcom",
                    true,
                    false,
                    DateTimeOffset.UtcNow,
                    null,
                    null,
                    null,
                    0),
                cancellationToken).ConfigureAwait(false);
            RefreshStateTransport refreshTransport = new();
            SyncEngine refreshEngine = new(store, blobs, refreshTransport);
            SyncScope refreshScope = new(
                Since: null,
                MaxMessagesPerFolder: 500,
                FetchBodies: false,
                FetchAttachments: false,
                RefreshExisting: true);
            SyncResult refreshInitial = await refreshEngine
                .RunAsync(refreshAccount.Id, refreshScope, cancellationToken)
                .ConfigureAwait(false);
            refreshTransport.MarkChanged(60);
            SyncResult refreshSecond = await new SyncEngine(store, blobs, refreshTransport)
                .RunAsync(refreshAccount.Id, refreshScope, cancellationToken)
                .ConfigureAwait(false);
            Message? refreshedMessage = await store
                .FindMessageAsync(
                    (await store.FindFolderByProviderIdAsync(refreshAccount.Id, RefreshStateTransport.ProviderFolderId, cancellationToken).ConfigureAwait(false))!.Id,
                    "refresh-message-060",
                    cancellationToken)
                .ConfigureAwait(false);
            SyncResult refreshThird = await new SyncEngine(store, blobs, refreshTransport)
                .RunAsync(refreshAccount.Id, refreshScope, cancellationToken)
                .ConfigureAwait(false);

            // Moving the ingestion window forward must not prevent an already stored old message from
            // reconciling its read and flag state, while a new message outside the window stays unstored.
            refreshTransport.MarkState(60, false, false);
            refreshTransport.AddOldNewMessage();
            SyncResult refreshWindowed = await new SyncEngine(store, blobs, refreshTransport)
                .RunAsync(
                    refreshAccount.Id,
                    refreshScope with { Since = DateTimeOffset.UtcNow.AddMinutes(-30) },
                    cancellationToken)
                .ConfigureAwait(false);
            Guid refreshFolderId = (await store
                .FindFolderByProviderIdAsync(
                    refreshAccount.Id,
                    RefreshStateTransport.ProviderFolderId,
                    cancellationToken)
                .ConfigureAwait(false))!.Id;
            Message? oldExistingMessage = await store
                .FindMessageAsync(refreshFolderId, "refresh-message-060", cancellationToken)
                .ConfigureAwait(false);
            Message? oldNewMessage = await store
                .FindMessageAsync(refreshFolderId, "refresh-message-old-new", cancellationToken)
                .ConfigureAwait(false);
            Check(
                "sync.existing.middle-page-state-refresh",
                refreshInitial.Completed
                && refreshInitial.MessagesStored == RefreshStateTransport.MessageCount
                && refreshSecond.Completed
                && refreshSecond.MessagesStored == 0
                && refreshSecond.MessagesUpdated == 1
                && refreshedMessage is { IsRead: true, IsFlagged: true, PendingRead: null, PendingFlagged: null }
                && refreshThird.Completed
                && refreshThird.MessagesStored == 0
                && refreshThird.MessagesUpdated == 0,
                "initialStored=" + refreshInitial.MessagesStored.ToString(CultureInfo.InvariantCulture)
                    + " secondStored=" + refreshSecond.MessagesStored.ToString(CultureInfo.InvariantCulture)
                    + " secondUpdated=" + refreshSecond.MessagesUpdated.ToString(CultureInfo.InvariantCulture)
                    + " state=" + (refreshedMessage is null
                        ? "missing"
                        : "read=" + refreshedMessage.IsRead.ToString(CultureInfo.InvariantCulture)
                            + " flagged=" + refreshedMessage.IsFlagged.ToString(CultureInfo.InvariantCulture)
                            + " pendingRead=" + (refreshedMessage.PendingRead?.ToString(CultureInfo.InvariantCulture) ?? "null")
                            + " pendingFlagged=" + (refreshedMessage.PendingFlagged?.ToString(CultureInfo.InvariantCulture) ?? "null"))
                    + " thirdUpdated=" + refreshThird.MessagesUpdated.ToString(CultureInfo.InvariantCulture));
            Check(
                "sync.existing.old-message-reconciles-outside-window",
                refreshWindowed.Completed
                && refreshWindowed.MessagesStored == 0
                && refreshWindowed.MessagesUpdated == 1
                && oldExistingMessage is { IsRead: false, IsFlagged: false, PendingRead: null, PendingFlagged: null }
                && oldNewMessage is null,
                "windowedStored=" + refreshWindowed.MessagesStored.ToString(CultureInfo.InvariantCulture)
                    + " windowedUpdated=" + refreshWindowed.MessagesUpdated.ToString(CultureInfo.InvariantCulture)
                    + " oldExisting=" + (oldExistingMessage is null
                        ? "missing"
                        : "read=" + oldExistingMessage.IsRead.ToString(CultureInfo.InvariantCulture)
                            + " flagged=" + oldExistingMessage.IsFlagged.ToString(CultureInfo.InvariantCulture))
                    + " oldNew=" + (oldNewMessage is null ? "skipped" : "stored"));

            // A quick poll must run while the initial full pass is still blocked in the provider, because
            // the two loops and the per-account gates are independent.
            BlockingSyncTransport blockingTransport = new();
            Account syncAccount = await store.AddAccountAsync(
                new Account(
                    Guid.NewGuid(),
                    "Sync Worker Test",
                    "syncworker@example.test",
                    "sync-concurrency",
                    true,
                    false,
                    DateTimeOffset.UtcNow,
                    null,
                    null,
                    null,
                    0),
                cancellationToken).ConfigureAwait(false);
            await store.UpsertFolderAsync(
                new Folder(
                    Guid.NewGuid(),
                    syncAccount.Id,
                    "INBOX",
                    "INBOX",
                    "INBOX",
                    "INBOX",
                    [],
                    true,
                    true,
                    false,
                    null,
                    1,
                    1),
                cancellationToken).ConfigureAwait(false);

            RuntimeState syncRuntime = new(store, blobs, DateTimeOffset.UtcNow);
            syncRuntime.RegisterFactory("sync-concurrency", _ => blockingTransport);
            SynchronizationOptions syncOptions = new()
            {
                IntervalSeconds = 60,
                QuickPollSeconds = 1,
            };
            SyncWorker syncWorker = new(
                syncRuntime,
                new AccountStateTracker(),
                syncOptions,
                new SyncWindows());
            bool fullPassStarted = false;
            bool quickPollRanDuringFullPass = false;
            bool quickPollStoppedPromptly = false;
            int folderListCalls = 0;
            string syncHarnessDetail = string.Empty;
            try
            {
                await syncWorker.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await blockingTransport.FullPassStarted
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                    .ConfigureAwait(false);
                fullPassStarted = true;
                await blockingTransport.QuickPollDuringFullPass
                    .WaitAsync(TimeSpan.FromSeconds(15), cancellationToken)
                    .ConfigureAwait(false);
                quickPollRanDuringFullPass = true;
                folderListCalls = blockingTransport.FolderListCalls;
                blockingTransport.ReleaseFullPass();
                await syncWorker.StopAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                    .ConfigureAwait(false);
                quickPollStoppedPromptly = true;
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                syncHarnessDetail = " scheduling check failed: " + ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                blockingTransport.ReleaseFullPass();
                if (!quickPollStoppedPromptly)
                {
                    try
                    {
                        await syncWorker.StopAsync(CancellationToken.None)
                            .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                    {
                    }
                }

                syncWorker.Dispose();
                await syncRuntime.DisposeAsync().ConfigureAwait(false);
            }

            Check(
                "syncworker.quick-poll.concurrent-with-full-pass",
                fullPassStarted
                && quickPollRanDuringFullPass
                && quickPollStoppedPromptly
                && folderListCalls == 2,
                "fullPassStarted=" + fullPassStarted.ToString(CultureInfo.InvariantCulture)
                    + " quickPollDuringFullPass=" + quickPollRanDuringFullPass.ToString(CultureInfo.InvariantCulture)
                    + " stopped=" + quickPollStoppedPromptly.ToString(CultureInfo.InvariantCulture)
                    + " folderListCalls=" + folderListCalls.ToString(CultureInfo.InvariantCulture)
                    + syncHarnessDetail);

            bool imapRefused = false;
            string imapRefusedDetail = string.Empty;
            ImapClient probe = new();
            probe.ServerCertificateValidationCallback = AcceptSelfSigned;
            try
            {
                await probe.ConnectAsync("127.0.0.1", imapPort, SecureSocketOptions.SslOnConnect, cancellationToken)
                    .ConfigureAwait(false);
                imapRefusedDetail = "connected unexpectedly";
            }
            catch (Exception ex) when (ex is SocketException or IOException or ImapProtocolException or AggregateException)
            {
                imapRefused = true;
                imapRefusedDetail = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                probe.Dispose();
            }

            Check("listener.imap.stopped.refuses-connect", imapRefused, imapRefusedDetail);
        }
#pragma warning disable CA1031 // An integration run turns any unexpected failure into a failed assertion.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Check("e2e.completed", false, "Unexpected failure: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (imapServer is not null)
            {
                try
                {
                    await imapServer.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    Check("listener.imap.cleanup", false, "StopAsync failed: " + ex.GetType().Name + ": " + ex.Message);
                }

                imapServer.Dispose();
            }

            if (smtpServer is not null)
            {
                try
                {
                    await smtpServer.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    Check("listener.smtp.cleanup", false, "StopAsync failed: " + ex.GetType().Name + ": " + ex.Message);
                }

                smtpServer.Dispose();
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
            Check(
                "cleanup.temp-directory",
                !Directory.Exists(tempRoot),
                "removed=" + (!Directory.Exists(tempRoot)).ToString(CultureInfo.InvariantCulture)
                    + " pathWasUnderTemp=" + tempRoot.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase).ToString(CultureInfo.InvariantCulture));
        }

        Console.Out.WriteLine();
        Console.Out.WriteLine(
            "E2E RESULT: " + (failed == 0 ? "PASS" : "FAIL")
            + " (" + passed.ToString(CultureInfo.InvariantCulture) + " passed, "
            + failed.ToString(CultureInfo.InvariantCulture) + " failed)");
        Console.Out.Flush();
        return failed == 0 ? 0 : 1;
    }

    private static bool AcceptSelfSigned(
        object sender,
        System.Security.Cryptography.X509Certificates.X509Certificate? certificate,
        System.Security.Cryptography.X509Certificates.X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        _ = sender;
        _ = certificate;
        _ = chain;
        _ = sslPolicyErrors;
        return true;
    }

    private static int ParsePort(string endpoint)
    {
        int separator = endpoint.LastIndexOf(':');
        return separator >= 0
            && int.TryParse(endpoint[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            ? port
            : 0;
    }

    private static byte[] NormalizeCrlf(byte[] data)
    {
        using MemoryStream output = new();
        for (int index = 0; index < data.Length; index++)
        {
            byte value = data[index];
            if (value == (byte)'\r')
            {
                if (index + 1 < data.Length && data[index + 1] == (byte)'\n')
                {
                    index++;
                }

                output.WriteByte((byte)'\r');
                output.WriteByte((byte)'\n');
            }
            else if (value == (byte)'\n')
            {
                output.WriteByte((byte)'\r');
                output.WriteByte((byte)'\n');
            }
            else
            {
                output.WriteByte(value);
            }
        }

        return output.ToArray();
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!path.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)
            || !path.Contains(Path.Combine("mailbridge-e2e"), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// A deterministic transport with enough messages to span several provider pages, so a change on a
    /// middle page is not covered by the newest or oldest boundary pages alone.
    /// </summary>
    private sealed class RefreshStateTransport : IProviderTransport
    {
        internal const int MessageCount = 230;
        internal const string ProviderFolderId = "folder-refresh";
        private readonly List<ProviderMessage> _messages = [];

        internal RefreshStateTransport()
        {
            DateTimeOffset newest = DateTimeOffset.UtcNow.AddMinutes(-1);
            for (int index = 0; index < MessageCount; index++)
            {
                _messages.Add(CreateMessage(
                    "refresh-message-" + index.ToString("000", CultureInfo.InvariantCulture),
                    "Refresh subject " + index.ToString(CultureInfo.InvariantCulture),
                    newest.AddMinutes(-index),
                    "sender" + index.ToString(CultureInfo.InvariantCulture) + "@example.test",
                    false,
                    false));
            }
        }

        /// <inheritdoc />
        public string TransportId => "e2e-refresh-state";

        internal void MarkChanged(int index)
        {
            MarkState(index, true, true);
        }

        internal void MarkState(int index, bool isRead, bool isFlagged)
        {
            _messages[index] = _messages[index] with { IsRead = isRead, IsFlagged = isFlagged };
        }

        internal void AddOldNewMessage()
        {
            _messages.Add(CreateMessage(
                "refresh-message-old-new",
                "Old message outside the ingestion window",
                DateTimeOffset.UtcNow.AddDays(-10),
                "old@example.test",
                false,
                false));
        }

        private static ProviderMessage CreateMessage(
            string providerMessageId,
            string subject,
            DateTimeOffset dateUtc,
            string from,
            bool isRead,
            bool isFlagged)
        {
            return new ProviderMessage(
                providerMessageId,
                ProviderFolderId,
                subject,
                from,
                ["refresh@example.test"],
                [],
                [],
                "reply@example.test",
                "<" + providerMessageId + "@example.test>",
                dateUtc,
                dateUtc,
                128,
                isRead,
                isFlagged,
                true,
                false,
                false,
                false,
                false,
                true,
                true,
                true,
                []);
        }

        /// <inheritdoc />
        public Task<bool> IsAvailableAsync(Guid accountId, CancellationToken cancellationToken)
            => Task.FromResult(true);

        /// <inheritdoc />
        public Task<IReadOnlyList<ProviderFolder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken)
        {
            IReadOnlyList<ProviderFolder> folders =
            [
                new ProviderFolder(
                    ProviderFolderId,
                    "INBOX",
                    "INBOX",
                    "INBOX",
                    [],
                    true,
                    false,
                    false,
                    null,
                    MessageCount,
                    0),
            ];
            return Task.FromResult(folders);
        }

        /// <inheritdoc />
        public Task<ProviderMessagePage> ListMessagesAsync(
            Guid accountId,
            string providerFolderId,
            string? continuationToken,
            int limit,
            CancellationToken cancellationToken)
        {
            int page = 0;
            if (!string.IsNullOrEmpty(continuationToken)
                && !int.TryParse(continuationToken, NumberStyles.None, CultureInfo.InvariantCulture, out page))
            {
                throw new InvalidOperationException("Unexpected continuation token " + continuationToken + ".");
            }

            int pageSize = Math.Clamp(limit, 1, 50);
            int start = page * pageSize;
            if (start >= _messages.Count)
            {
                return Task.FromResult(new ProviderMessagePage([], null, _messages.Count, 0));
            }

            int count = Math.Min(pageSize, _messages.Count - start);
            ProviderMessage[] messages = _messages.GetRange(start, count).ToArray();
            string? next = start + count < _messages.Count
                ? (page + 1).ToString(CultureInfo.InvariantCulture)
                : null;
            return Task.FromResult(new ProviderMessagePage(messages, next, _messages.Count, 0));
        }

        /// <inheritdoc />
        public Task<ProviderMessage?> GetMessageAsync(Guid accountId, string providerFolderId, string providerMessageId, CancellationToken cancellationToken)
            => Task.FromResult<ProviderMessage?>(null);

        /// <inheritdoc />
        public Task<ProviderBody?> GetBodyAsync(Guid accountId, string providerMessageId, CancellationToken cancellationToken)
            => Task.FromResult<ProviderBody?>(new ProviderBody("<p>Refresh body.</p>", null));

        /// <inheritdoc />
        public Task<ProviderAttachmentData?> GetAttachmentAsync(Guid accountId, string providerMessageId, string providerAttachmentId, CancellationToken cancellationToken)
            => Task.FromResult<ProviderAttachmentData?>(null);

        /// <inheritdoc />
        public Task SetReadStateAsync(Guid accountId, string providerMessageId, bool isRead, CancellationToken cancellationToken)
        {
            int index = _messages.FindIndex(message => message.ProviderMessageId == providerMessageId);
            if (index >= 0)
            {
                _messages[index] = _messages[index] with { IsRead = isRead };
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task SetFlaggedStateAsync(Guid accountId, string providerMessageId, bool isFlagged, CancellationToken cancellationToken)
        {
            int index = _messages.FindIndex(message => message.ProviderMessageId == providerMessageId);
            if (index >= 0)
            {
                _messages[index] = _messages[index] with { IsFlagged = isFlagged };
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task<ProviderSubmissionResult> SubmitAsync(Guid accountId, ProviderOutgoingMessage message, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// A transport whose first folder listing blocks like a long initial sweep. A quick poll that runs
    /// while the full pass is blocked has to issue its own folder listing and message listing.
    /// </summary>
    private sealed class BlockingSyncTransport : IProviderTransport
    {
        private readonly TaskCompletionSource<bool> _fullPassStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _quickPollDuringFullPass = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseFullPass = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _folderListCalls;

        internal Task FullPassStarted => _fullPassStarted.Task;

        internal Task QuickPollDuringFullPass => _quickPollDuringFullPass.Task;

        internal int FolderListCalls => Volatile.Read(ref _folderListCalls);

        internal void ReleaseFullPass()
        {
            _releaseFullPass.TrySetResult(true);
        }

        /// <inheritdoc />
        public string TransportId => "e2e-blocking-sync";

        /// <inheritdoc />
        public Task<bool> IsAvailableAsync(Guid accountId, CancellationToken cancellationToken)
            => Task.FromResult(true);

        /// <inheritdoc />
        public async Task<IReadOnlyList<ProviderFolder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref _folderListCalls);
            if (call == 1)
            {
                _fullPassStarted.TrySetResult(true);
                await _releaseFullPass.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            IReadOnlyList<ProviderFolder> folders =
            [
                new ProviderFolder(
                    "INBOX",
                    "INBOX",
                    "INBOX",
                    "INBOX",
                    [],
                    true,
                    false,
                    false,
                    null,
                    0,
                    0),
            ];
            return folders;
        }

        /// <inheritdoc />
        public Task<ProviderMessagePage> ListMessagesAsync(
            Guid accountId,
            string providerFolderId,
            string? continuationToken,
            int limit,
            CancellationToken cancellationToken)
        {
            if (_fullPassStarted.Task.IsCompleted && !_releaseFullPass.Task.IsCompleted)
            {
                _quickPollDuringFullPass.TrySetResult(true);
            }

            return Task.FromResult(new ProviderMessagePage([], null, 0, 0));
        }

        /// <inheritdoc />
        public Task<ProviderMessage?> GetMessageAsync(Guid accountId, string providerFolderId, string providerMessageId, CancellationToken cancellationToken)
            => Task.FromResult<ProviderMessage?>(null);

        /// <inheritdoc />
        public Task<ProviderBody?> GetBodyAsync(Guid accountId, string providerMessageId, CancellationToken cancellationToken)
            => Task.FromResult<ProviderBody?>(null);

        /// <inheritdoc />
        public Task<ProviderAttachmentData?> GetAttachmentAsync(Guid accountId, string providerMessageId, string providerAttachmentId, CancellationToken cancellationToken)
            => Task.FromResult<ProviderAttachmentData?>(null);

        /// <inheritdoc />
        public Task SetReadStateAsync(Guid accountId, string providerMessageId, bool isRead, CancellationToken cancellationToken)
            => Task.CompletedTask;

        /// <inheritdoc />
        public Task SetFlaggedStateAsync(Guid accountId, string providerMessageId, bool isFlagged, CancellationToken cancellationToken)
            => Task.CompletedTask;

        /// <inheritdoc />
        public Task<ProviderSubmissionResult> SubmitAsync(Guid accountId, ProviderOutgoingMessage message, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// A transport that always says the account needs a person. It fails either while the folders are
    /// listed or while the messages of the folder are listed, so the two passes stop with a different
    /// reason but for the same cause.
    /// </summary>
    private sealed class NeedsOperatorTransport : IProviderTransport
    {
        private readonly bool _failFolders;
        private readonly bool _failBody;

        /// <summary>Creates the transport.</summary>
        /// <param name="failFolders">Whether the folder list fails instead of the message list.</param>
        /// <param name="failBody">Whether the body of the listed message fails instead of the message list.</param>
        internal NeedsOperatorTransport(bool failFolders, bool failBody = false)
        {
            _failFolders = failFolders;
            _failBody = failBody;
        }

        /// <inheritdoc />
        public string TransportId => "e2e-needs-operator";

        /// <inheritdoc />
        public Task<bool> IsAvailableAsync(Guid accountId, CancellationToken cancellationToken)
            => Task.FromResult(true);

        /// <inheritdoc />
        public Task<IReadOnlyList<ProviderFolder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken)
        {
            if (_failFolders)
            {
                throw new ProviderAuthenticationRequiredException("The session for the account ended.");
            }

            IReadOnlyList<ProviderFolder> folders =
            [
                new ProviderFolder(
                    "folder-inbox",
                    "INBOX",
                    "INBOX",
                    "INBOX",
                    [],
                    true,
                    false,
                    false,
                    null,
                    10,
                    null),
            ];
            return Task.FromResult(folders);
        }

        /// <inheritdoc />
        public Task<ProviderMessagePage> ListMessagesAsync(Guid accountId, string providerFolderId, string? continuationToken, int limit, CancellationToken cancellationToken)
        {
            if (_failBody)
            {
                ProviderMessage message = new(
                    "message-1",
                    providerFolderId,
                    "Subject",
                    "sender@example.test",
                    [],
                    [],
                    [],
                    "reply@example.test",
                    "<message-1@example.test>",
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    128,
                    false,
                    false,
                    true,
                    false,
                    false,
                    false,
                    false,
                    true,
                    true,
                    true,
                    []);
                return Task.FromResult(new ProviderMessagePage([message], null, 1, 0));
            }

            throw new ProviderAuthenticationRequiredException("The session for the account ended.");
        }

        /// <inheritdoc />
        public Task<ProviderMessage?> GetMessageAsync(Guid accountId, string providerFolderId, string providerMessageId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        /// <inheritdoc />
        public Task<ProviderBody?> GetBodyAsync(Guid accountId, string providerMessageId, CancellationToken cancellationToken)
            => throw new ProviderAuthenticationRequiredException("The session for the account ended.");

        /// <inheritdoc />
        public Task<ProviderAttachmentData?> GetAttachmentAsync(Guid accountId, string providerMessageId, string providerAttachmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        /// <inheritdoc />
        public Task SetReadStateAsync(Guid accountId, string providerMessageId, bool isRead, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        /// <inheritdoc />
        public Task SetFlaggedStateAsync(Guid accountId, string providerMessageId, bool isFlagged, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        /// <inheritdoc />
        public Task<ProviderSubmissionResult> SubmitAsync(Guid accountId, ProviderOutgoingMessage message, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
