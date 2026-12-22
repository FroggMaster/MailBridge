using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;
using MailBridge.Core.Security;
using MailBridge.Protocols.Server;

namespace MailBridge.Protocols;

/// <summary>
/// The embedded self check for the IMAP and SMTP protocol servers. It starts both listeners on ephemeral loopback
/// ports with a generated self signed certificate, connects with a real TLS client, and exercises the command set
/// against an in-memory fake store. Run it with the <c>selftest</c> argument.
/// </summary>
public static class SelfCheck
{
    private const string TestAddress = "ada@example.test";
    private const string TestPassword = "local-secret";
    private const int TestPasswordIterations = 10_000;
    private const string ExpectedCapabilities =
        "IMAP4rev1 ID UIDPLUS LITERAL+ IDLE NAMESPACE SPECIAL-USE SASL-IR MOVE UNSELECT AUTH=PLAIN AUTH=LOGIN";

    /// <summary>Runs the self check when the command line contains the <c>selftest</c> switch.</summary>
    /// <param name="args">The command line arguments.</param>
    /// <param name="cancellationToken">Cancels the self check.</param>
    /// <returns>Zero when every assertion passed, one when an assertion failed, and two for bad usage.</returns>
    public static Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args is null || !args.Any(static argument => string.Equals(argument, "selftest", StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("Usage: MailBridge.Protocols selftest");
            return Task.FromResult(2);
        }

        return RunAsync(cancellationToken);
    }

    /// <summary>Runs all IMAP and SMTP self check assertions.</summary>
    /// <param name="cancellationToken">Cancels the self check.</param>
    /// <returns>Zero when every assertion passed, otherwise one.</returns>
    public static async Task<int> RunAsync(CancellationToken cancellationToken = default)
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

        string dataDirectory = Path.Combine(
            Path.GetTempPath(),
            "mailbridge-protocols-selftest-" + Guid.NewGuid().ToString("N"));
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));

        try
        {
            await RunImapChecksAsync(dataDirectory, Check, timeout.Token).ConfigureAwait(false);
            await RunSmtpChecksAsync(dataDirectory, Check, timeout.Token).ConfigureAwait(false);
            await RunPlaintextSmtpStartTlsCheckAsync(dataDirectory, Check, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Check("selftest.completed", false, "The self check was canceled or timed out.");
        }
#pragma warning disable CA1031 // A self check turns any unexpected failure into a failed assertion.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Check("selftest.completed", false, "Unexpected failure: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            TryDeleteDirectory(dataDirectory);
        }

        Console.Out.WriteLine();
        Console.Out.WriteLine(
            "SELFTEST RESULT: " + (failed == 0 ? "PASS" : "FAIL")
            + " (" + passed.ToString(CultureInfo.InvariantCulture) + " passed, "
            + failed.ToString(CultureInfo.InvariantCulture) + " failed)");
        Console.Out.Flush();
        return failed == 0 ? 0 : 1;
    }

    private static async Task RunImapChecksAsync(
        string dataDirectory,
        Action<string, bool, string> check,
        CancellationToken cancellationToken)
    {
        FakeMailStore store = new();
        Account account = CreateAccount();
        Folder inbox = CreateInbox(account);
        byte[] firstContent = BuildMessage(
            "Bob <bob@example.test>",
            "ada@example.test",
            "First message",
            "Mon, 01 Jan 2024 12:00:00 +0000",
            "<first@example.test>",
            "Hello from the first message.");
        byte[] secondContent = BuildMessage(
            "Carol <carol@example.test>",
            "ada@example.test",
            "Second message",
            "Mon, 01 Jan 2024 13:00:00 +0000",
            "<second@example.test>",
            "Hello from the second message.");
        store.SeedAccount(account);
        store.SeedFolder(inbox);
        store.SeedMessage(
            CreateMessage(account, inbox, 1, "First message", "Bob <bob@example.test>", firstContent, 1),
            firstContent);
        store.SeedMessage(
            CreateMessage(account, inbox, 2, "Second message", "Carol <carol@example.test>", secondContent, 2),
            secondContent);

        ImapOptions options = new()
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            Enabled = true,
            MaxConnections = 4,
            IdleTimeoutSeconds = 30,
            ServerName = "MailBridge",
        };
        ImapServer server = new(
            store,
            store,
            options,
            AuthenticateLocal,
            new SecurityOptions { GenerateSelfSignedCertificate = true },
            dataDirectory,
            implicitTls: true,
            allowStartTls: false);
        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            int imapPort = EndpointPort(server.Endpoint);
            check(
                "imap.listener",
                server.IsRunning
                && imapPort > 0
                && string.Equals(server.Protocol, "IMAP", StringComparison.Ordinal)
                && server.Endpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal),
                "IMAP listener bound " + server.Endpoint + ".");

            await using TestClient client = await TestClient.ConnectTlsAsync(imapPort, cancellationToken).ConfigureAwait(false);
            string imapCertificatePath = Path.Combine(dataDirectory, "certs", "mailbridge-self-signed.pem");
            check(
                "imap.explicit-security-options",
                File.Exists(imapCertificatePath),
                "Explicit SecurityOptions and data directory were accepted; certificate cached at " + imapCertificatePath + ".");
            ProtocolConnection connection = client.Connection;

            string greeting = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("The IMAP greeting was not received.");
            bool capabilityLine = greeting.StartsWith("* OK [CAPABILITY ", StringComparison.Ordinal);
            int capabilityEnd = greeting.IndexOf(']', StringComparison.Ordinal);
            string advertised = capabilityLine && capabilityEnd > 0
                ? greeting[("* OK [CAPABILITY ".Length)..capabilityEnd]
                : string.Empty;
            bool exactCapabilities = advertised == ExpectedCapabilities;
            check(
                "imap.greeting.capabilities",
                capabilityLine
                && exactCapabilities
                && greeting.EndsWith("] MailBridge ready", StringComparison.Ordinal)
                && !greeting.Contains("STARTTLS", StringComparison.Ordinal)
                && !greeting.Contains("ENABLE", StringComparison.Ordinal)
                && !greeting.Contains("UTF8=ACCEPT", StringComparison.Ordinal)
                && !greeting.Contains("SORT", StringComparison.Ordinal)
                && !greeting.Contains("THREAD", StringComparison.Ordinal)
                && !greeting.Contains("CONDSTORE", StringComparison.Ordinal)
                && !greeting.Contains("QRESYNC", StringComparison.Ordinal)
                && !greeting.Contains("QUOTA", StringComparison.Ordinal)
                && !greeting.Contains("ACL", StringComparison.Ordinal),
                greeting);

            await connection.WriteLineAsync("c1 CAPABILITY", cancellationToken).ConfigureAwait(false);
            List<string> capabilityResponses = await ReadImapUntilTagAsync(connection, "c1", cancellationToken).ConfigureAwait(false);
            check(
                "imap.capability.list",
                capabilityResponses.Any(line => line == "* CAPABILITY " + ExpectedCapabilities)
                && capabilityResponses.Any(line => line == "c1 OK CAPABILITY completed"),
                "The CAPABILITY response advertises exactly the implemented capability set.");

            await connection.WriteLineAsync("c2 LISTEN", cancellationToken).ConfigureAwait(false);
            List<string> listenResponses = await ReadImapUntilTagAsync(connection, "c2", cancellationToken).ConfigureAwait(false);
            check(
                "imap.unknown-command.bad",
                listenResponses.Any(line => line == "c2 BAD Unknown command"),
                "LISTEN is rejected with BAD.");

            await connection.WriteLineAsync("c3 LOGIN ada@example.test " + TestPassword, cancellationToken).ConfigureAwait(false);
            List<string> loginResponses = await ReadImapUntilTagAsync(connection, "c3", cancellationToken).ConfigureAwait(false);
            check(
                "imap.login",
                loginResponses.Any(line => line.StartsWith("c3 OK ", StringComparison.Ordinal)),
                "LOGIN succeeded with the local protocol password.");

            await connection.WriteLineAsync("c4 SELECT INBOX", cancellationToken).ConfigureAwait(false);
            List<string> selectResponses = await ReadImapUntilTagAsync(connection, "c4", cancellationToken).ConfigureAwait(false);
            check(
                "imap.select.metadata",
                selectResponses.Any(line => line == "* 2 EXISTS")
                && selectResponses.Any(line => line == "* 0 RECENT")
                && selectResponses.Any(line => line.StartsWith("* FLAGS (", StringComparison.Ordinal)
                    && line.Contains("\\Seen", StringComparison.Ordinal))
                && selectResponses.Any(line => line.StartsWith("* OK [PERMANENTFLAGS (", StringComparison.Ordinal))
                && selectResponses.Any(line => line == "* OK [UIDVALIDITY 7] UIDs valid")
                && selectResponses.Any(line => line == "* OK [UIDNEXT 3] Predicted next UID")
                && selectResponses.Any(line => line.StartsWith("* LIST (", StringComparison.Ordinal)
                    && line.Contains("\"INBOX\"", StringComparison.Ordinal))
                && selectResponses.Any(line => line == "c4 OK [READ-WRITE] SELECT completed"),
                "SELECT reported EXISTS, RECENT, FLAGS, PERMANENTFLAGS, UIDVALIDITY, UIDNEXT, LIST and READ-WRITE.");

            await connection.WriteLineAsync("c5 FETCH 1 (UID FLAGS RFC822.SIZE ENVELOPE BODYSTRUCTURE)", cancellationToken).ConfigureAwait(false);
            List<string> fetchResponses = await ReadImapUntilTagAsync(connection, "c5", cancellationToken).ConfigureAwait(false);
            string fetchLine = fetchResponses.FirstOrDefault(static line => line.StartsWith("* 1 FETCH (", StringComparison.Ordinal)) ?? string.Empty;
            check(
                "imap.fetch.metadata",
                fetchLine.Contains("UID 1", StringComparison.Ordinal)
                && fetchLine.Contains("FLAGS ()", StringComparison.Ordinal)
                && fetchLine.Contains("RFC822.SIZE " + firstContent.Length.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                && fetchLine.Contains("ENVELOPE (\"Mon, 01 Jan 2024 12:00:00 +0000\" \"First message\"", StringComparison.Ordinal)
                && fetchLine.Contains("(\"Bob\" NIL \"bob\" \"example.test\")", StringComparison.Ordinal)
                && fetchLine.Contains("BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"utf-8\")", StringComparison.Ordinal)
                && fetchLine.Contains("\"7BIT\" " + firstContent.Length.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                && fetchResponses.Any(line => line == "c5 OK FETCH completed"),
                fetchLine);

            await connection.WriteLineAsync("c6 STORE 1 +FLAGS (\\Seen)", cancellationToken).ConfigureAwait(false);
            List<string> storeResponses = await ReadImapUntilTagAsync(connection, "c6", cancellationToken).ConfigureAwait(false);
            Message storedMessage = store.GetMessage(1);
            check(
                "imap.store.seen",
                storeResponses.Any(line => line == "* 1 FETCH (FLAGS (\\Seen))")
                && storeResponses.Any(line => line == "c6 OK STORE completed")
                && storedMessage.IsRead
                && storedMessage.PendingRead == true,
                "STORE +FLAGS (\\Seen) reported the new flags and persisted the read state.");

            await connection.WriteLineAsync("c7 SEARCH UNSEEN", cancellationToken).ConfigureAwait(false);
            List<string> searchResponses = await ReadImapUntilTagAsync(connection, "c7", cancellationToken).ConfigureAwait(false);
            check(
                "imap.search.unseen",
                searchResponses.Any(line => line == "* SEARCH 2")
                && searchResponses.Any(line => line == "c7 OK SEARCH completed"),
                "SEARCH UNSEEN returned only the unread second message.");

            byte[] appendedContent = BuildMessage(
                "Ada <ada@example.test>",
                "bob@example.test",
                "Appended message",
                "Tue, 02 Jan 2024 09:00:00 +0000",
                "<appended@example.test>",
                "Appended body.");
            await connection.WriteLineAsync(
                "c8 APPEND INBOX (\\Seen) \"02-Jan-2024 09:00:00 +0000\" {"
                + appendedContent.Length.ToString(CultureInfo.InvariantCulture) + "}",
                cancellationToken).ConfigureAwait(false);
            string appendContinuation = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("The APPEND continuation was not received.");
            using (IDisposable lease = await connection.LockWritesAsync(cancellationToken).ConfigureAwait(false))
            {
                await connection.WriteRawAsync(appendedContent, cancellationToken).ConfigureAwait(false);
                await connection.WriteRawAsync("\r\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                await connection.FlushRawAsync(cancellationToken).ConfigureAwait(false);
            }

            List<string> appendResponses = await ReadImapUntilTagAsync(connection, "c8", cancellationToken).ConfigureAwait(false);
            IReadOnlyList<Message> afterAppend = store.MessagesInFolder(inbox.Id);
            Message appended = afterAppend.FirstOrDefault(static message => message.Subject == "Appended message") ?? storedMessage;
            check(
                "imap.append",
                appendContinuation == "+ Ready for literal data"
                && appendResponses.Any(line => line == "c8 OK [APPENDUID 7 3] APPEND completed")
                && appendResponses.Any(line => line == "* 3 EXISTS")
                && afterAppend.Count == 3
                && appended.Subject == "Appended message"
                && appended.IsRead
                && appended.PendingRead == true
                && store.ContentExists(account.Id, appended.ContentHash),
                "APPEND stored the literal through the content writer, allocated UID 3 and returned APPENDUID.");

            // A client that saves its own copy of a message it just sent appends it to Sent; the provider
            // keeps its own copy that the synchronisation brings in, so the append is accepted without
            // storing a second copy.
            Folder sent = CreateSent(account);
            store.SeedFolder(sent);
            byte[] recentSentContent = BuildMessage(
                "ada@example.test",
                "bob@example.test",
                "Recently sent",
                "Tue, 02 Jan 2024 10:00:00 +0000",
                "<recent-sent@example.test>",
                "Sent body.");
            string recentSentHash = await store.WriteAsync(account.Id, recentSentContent, cancellationToken).ConfigureAwait(false);
            OutgoingMessage pendingSent = new(
                Guid.NewGuid(),
                account.Id,
                "ada@example.test",
                ["bob@example.test"],
                [],
                [],
                "Recently sent",
                recentSentHash,
                recentSentContent.LongLength,
                OutgoingState.Submitted,
                1,
                null,
                DateTimeOffset.UtcNow,
                null,
                "submission-1");
            await store.EnqueueOutgoingAsync(pendingSent, cancellationToken).ConfigureAwait(false);
            byte[] duplicateContent = BuildMessage(
                "ada@example.test",
                "bob@example.test",
                "Recently sent",
                "Tue, 02 Jan 2024 10:00:01 +0000",
                "<recent-sent@example.test>",
                "Sent body.");
            await connection.WriteLineAsync(
                "c10 APPEND Sent (\\Seen) \"02-Jan-2024 10:00:01 +0000\" {"
                + duplicateContent.Length.ToString(CultureInfo.InvariantCulture) + "}",
                cancellationToken).ConfigureAwait(false);
            await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            using (IDisposable lease = await connection.LockWritesAsync(cancellationToken).ConfigureAwait(false))
            {
                await connection.WriteRawAsync(duplicateContent, cancellationToken).ConfigureAwait(false);
                await connection.WriteRawAsync("\r\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                await connection.FlushRawAsync(cancellationToken).ConfigureAwait(false);
            }

            List<string> duplicateResponses = await ReadImapUntilTagAsync(connection, "c10", cancellationToken).ConfigureAwait(false);
            check(
                "imap.append.sent-copy-not-duplicated",
                duplicateResponses.Any(line => line == "c10 OK APPEND completed")
                && duplicateResponses.All(line => !line.Contains("APPENDUID", StringComparison.Ordinal))
                && store.MessagesInFolder(sent.Id).Count == 0,
                "APPEND of a copy of a recently sent message was accepted without storing a second copy.");

            // While the submission is still in flight the copy is stored at once so the client sees the
            // message immediately; the queue takes over the provider's identifier when it is accepted.
            byte[] inFlightContent = BuildMessage(
                "ada@example.test",
                "bob@example.test",
                "Still sending",
                "Tue, 02 Jan 2024 10:05:00 +0000",
                "<still-sending@example.test>",
                "Sending body.");
            string inFlightHash = await store.WriteAsync(account.Id, inFlightContent, cancellationToken).ConfigureAwait(false);
            OutgoingMessage inFlight = new(
                Guid.NewGuid(),
                account.Id,
                "ada@example.test",
                ["bob@example.test"],
                [],
                [],
                "Still sending",
                inFlightHash,
                inFlightContent.LongLength,
                OutgoingState.Processing,
                1,
                null,
                DateTimeOffset.UtcNow,
                null,
                "submission-2");
            await store.EnqueueOutgoingAsync(inFlight, cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync(
                "c11 APPEND Sent (\\Seen) \"02-Jan-2024 10:05:01 +0000\" {"
                + inFlightContent.Length.ToString(CultureInfo.InvariantCulture) + "}",
                cancellationToken).ConfigureAwait(false);
            await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            using (IDisposable lease = await connection.LockWritesAsync(cancellationToken).ConfigureAwait(false))
            {
                await connection.WriteRawAsync(inFlightContent, cancellationToken).ConfigureAwait(false);
                await connection.WriteRawAsync("\r\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                await connection.FlushRawAsync(cancellationToken).ConfigureAwait(false);
            }

            List<string> inFlightResponses = await ReadImapUntilTagAsync(connection, "c11", cancellationToken).ConfigureAwait(false);
            IReadOnlyList<Message> sentCopy = store.MessagesInFolder(sent.Id);
            check(
                "imap.append.sent-copy-while-sending",
                inFlightResponses.Any(line => line.Contains("OK [APPENDUID", StringComparison.Ordinal))
                && sentCopy.Count == 1
                && sentCopy[0].MessageIdHeader == "still-sending@example.test"
                && sentCopy[0].ProviderMessageId.StartsWith("append.", StringComparison.Ordinal),
                "APPEND of a message still being sent was stored at once for the client.");

            await connection.WriteLineAsync("c9 STATUS INBOX (MESSAGES UIDNEXT UIDVALIDITY UNSEEN)", cancellationToken).ConfigureAwait(false);
            List<string> statusResponses = await ReadImapUntilTagAsync(connection, "c9", cancellationToken).ConfigureAwait(false);
            check(
                "imap.status",
                statusResponses.Any(line => line == "* STATUS \"INBOX\" (MESSAGES 3 UIDNEXT 4 UIDVALIDITY 7 UNSEEN 1)")
                && statusResponses.Any(line => line == "c9 OK STATUS completed"),
                statusResponses.FirstOrDefault(static line => line.StartsWith("* STATUS ", StringComparison.Ordinal)) ?? string.Empty);

            await connection.WriteLineAsync("c10 FETCH 2 (BODY.PEEK[HEADER.FIELDS (From Subject)])", cancellationToken).ConfigureAwait(false);
            List<string> headerFetchResponses = await ReadImapUntilTagAsync(connection, "c10", cancellationToken).ConfigureAwait(false);
            string headerFetch = headerFetchResponses.FirstOrDefault(static line => line.StartsWith("* 2 FETCH ", StringComparison.Ordinal)) ?? string.Empty;
            bool headerFieldsOk = headerFetch.Contains("BODY[HEADER.FIELDS (FROM SUBJECT)] ", StringComparison.Ordinal)
                && headerFetch.Contains("From: Carol <carol@example.test>", StringComparison.Ordinal)
                && headerFetch.Contains("Subject: Second message", StringComparison.Ordinal)
                && !headerFetch.Contains("To: ada@example.test", StringComparison.Ordinal)
                && !headerFetchResponses.Any(line => line.StartsWith("* 2 FETCH ", StringComparison.Ordinal)
                    && line.Contains("FLAGS", StringComparison.Ordinal));
            check(
                "imap.fetch.header-fields-peek",
                headerFieldsOk && !store.GetMessage(2).IsRead,
                headerFetch);

            await connection.WriteLineAsync("c11 FETCH 2 (BODY.PEEK[TEXT]<0.5>)", cancellationToken).ConfigureAwait(false);
            List<string> textFetchResponses = await ReadImapUntilTagAsync(connection, "c11", cancellationToken).ConfigureAwait(false);
            string textFetch = textFetchResponses.FirstOrDefault(static line => line.StartsWith("* 2 FETCH ", StringComparison.Ordinal)) ?? string.Empty;
            check(
                "imap.fetch.text-partial",
                textFetch.Contains("BODY[TEXT]<0> {5}", StringComparison.Ordinal)
                && textFetch.Contains("Hello)", StringComparison.Ordinal)
                && !store.GetMessage(2).IsRead,
                textFetch);

            await connection.WriteLineAsync("c12 STORE 2 +FLAGS.SILENT (\\Flagged)", cancellationToken).ConfigureAwait(false);
            List<string> silentStoreResponses = await ReadImapUntilTagAsync(connection, "c12", cancellationToken).ConfigureAwait(false);
            Message messageTwo = store.GetMessage(2);
            check(
                "imap.store.silent",
                !silentStoreResponses.Any(line => line.StartsWith("* ", StringComparison.Ordinal))
                && silentStoreResponses.Any(line => line == "c12 OK STORE completed")
                && messageTwo.IsFlagged
                && messageTwo.PendingRead is null
                && messageTwo.PendingFlagged == true,
                "STORE +FLAGS.SILENT changed \\Flagged without an untagged FETCH response.");

            await connection.WriteLineAsync("c13 SEARCH FLAGGED", cancellationToken).ConfigureAwait(false);
            List<string> flaggedResponses = await ReadImapUntilTagAsync(connection, "c13", cancellationToken).ConfigureAwait(false);
            check(
                "imap.search.flagged",
                flaggedResponses.Any(line => line == "* SEARCH 2")
                && flaggedResponses.Any(line => line == "c13 OK SEARCH completed"),
                "SEARCH FLAGGED matched the flagged second message.");

            await connection.WriteLineAsync("c14 CREATE Archive", cancellationToken).ConfigureAwait(false);
            List<string> createResponses = await ReadImapUntilTagAsync(connection, "c14", cancellationToken).ConfigureAwait(false);
            Folder? archive = (await store.ListFoldersAsync(account.Id, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(static folder => folder.FullName == "Archive");
            check(
                "imap.create",
                createResponses.Any(line => line == "c14 OK CREATE completed") && archive is not null,
                "CREATE added the Archive mailbox.");

            await connection.WriteLineAsync("c15 COPY 2 Archive", cancellationToken).ConfigureAwait(false);
            List<string> copyResponses = await ReadImapUntilTagAsync(connection, "c15", cancellationToken).ConfigureAwait(false);
            IReadOnlyList<Message> archiveMessages = archive is null ? [] : store.MessagesInFolder(archive.Id);
            check(
                "imap.copy",
                copyResponses.Any(line => line == "c15 OK [COPYUID 1 2 1] COPY completed")
                && archiveMessages.Count == 1
                && archiveMessages[0].LocalUid == 1
                && archiveMessages[0].Subject == "Second message",
                "COPY created the destination membership and returned COPYUID.");

            await connection.WriteLineAsync("c16 MOVE 3 Archive", cancellationToken).ConfigureAwait(false);
            List<string> moveResponses = await ReadImapUntilTagAsync(connection, "c16", cancellationToken).ConfigureAwait(false);
            IReadOnlyList<Message> archiveAfterMove = archive is null ? [] : store.MessagesInFolder(archive.Id);
            check(
                "imap.move",
                moveResponses.Any(line => line == "* OK [COPYUID 1 3 2]")
                && moveResponses.Any(line => line == "* 3 EXPUNGE")
                && moveResponses.Any(line => line == "c16 OK MOVE completed")
                && archiveAfterMove.Count == 2
                && store.MessagesInFolder(inbox.Id).Count == 2,
                "MOVE returned COPYUID and the EXPUNGE sequence number of the removed message.");

            await connection.WriteLineAsync("c17 STORE 2 +FLAGS (\\Deleted)", cancellationToken).ConfigureAwait(false);
            _ = await ReadImapUntilTagAsync(connection, "c17", cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("c18 EXPUNGE", cancellationToken).ConfigureAwait(false);
            List<string> expungeResponses = await ReadImapUntilTagAsync(connection, "c18", cancellationToken).ConfigureAwait(false);
            check(
                "imap.expunge",
                expungeResponses.Any(line => line == "* 2 EXPUNGE")
                && expungeResponses.Any(line => line == "c18 OK EXPUNGE completed")
                && store.MessagesInFolder(inbox.Id).Count == 1,
                "EXPUNGE removed the message flagged \\Deleted and emitted the untagged EXPUNGE.");

            await connection.WriteLineAsync("c19 EXAMINE INBOX", cancellationToken).ConfigureAwait(false);
            List<string> examineResponses = await ReadImapUntilTagAsync(connection, "c19", cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("c20 STORE 1 +FLAGS (\\Flagged)", cancellationToken).ConfigureAwait(false);
            List<string> readOnlyResponses = await ReadImapUntilTagAsync(connection, "c20", cancellationToken).ConfigureAwait(false);
            check(
                "imap.examine.read-only",
                examineResponses.Any(line => line == "c19 OK [READ-ONLY] EXAMINE completed")
                && readOnlyResponses.Any(line => line == "c20 NO [READ-ONLY] Mailbox is read-only"),
                "EXAMINE reported READ-ONLY and rejected STORE.");

            await connection.WriteLineAsync("c21 SELECT INBOX", cancellationToken).ConfigureAwait(false);
            _ = await ReadImapUntilTagAsync(connection, "c21", cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("c22 IDLE", cancellationToken).ConfigureAwait(false);
            string idleLine = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("The IDLE continuation was not received.");
            await connection.WriteLineAsync("DONE", cancellationToken).ConfigureAwait(false);
            List<string> idleResponses = await ReadImapUntilTagAsync(connection, "c22", cancellationToken).ConfigureAwait(false);
            check(
                "imap.idle",
                idleLine == "+ idling" && idleResponses.Any(line => line == "c22 OK IDLE completed"),
                "IDLE answered with + idling and completed cleanly after DONE.");

            // Synchronisation changes the read state of a message that the session already holds. Clearing
            // the pending local marker without changing the effective flags must not produce a notification.
            Message firstMessage = store.GetMessage(1);
            bool pendingCleared = await store
                .ReconcileProviderMessageStateAsync(firstMessage.Id, true, false, cancellationToken)
                .ConfigureAwait(false);
            await connection.WriteLineAsync("c23 NOOP", cancellationToken).ConfigureAwait(false);
            List<string> pendingClearResponses = await ReadImapUntilTagAsync(connection, "c23", cancellationToken).ConfigureAwait(false);
            check(
                "imap.noop.no-duplicate",
                pendingCleared
                && pendingClearResponses.Any(line => line == "c23 OK NOOP completed")
                && !pendingClearResponses.Any(line => line.StartsWith("* ", StringComparison.Ordinal)),
                "Clearing the pending read marker without changing the effective flags produced no untagged response.");

            int noopCountBefore = store.MessagesInFolder(inbox.Id).Count;
            bool markedUnread = await store
                .ReconcileProviderMessageStateAsync(firstMessage.Id, false, false, cancellationToken)
                .ConfigureAwait(false);
            await connection.WriteLineAsync("c24 NOOP", cancellationToken).ConfigureAwait(false);
            List<string> noopFlagResponses = await ReadImapUntilTagAsync(connection, "c24", cancellationToken).ConfigureAwait(false);
            int noopCountAfter = store.MessagesInFolder(inbox.Id).Count;
            List<string> noopUntagged = noopFlagResponses
                .Where(line => line.StartsWith("* ", StringComparison.Ordinal))
                .ToList();
            check(
                "imap.noop.flags-update",
                markedUnread
                && noopCountBefore == noopCountAfter
                && noopUntagged.Count == 1
                && noopUntagged[0] == "* 1 FETCH (FLAGS ())"
                && noopFlagResponses.Any(line => line == "c24 OK NOOP completed"),
                "NOOP reported a read state change with unchanged message count using only one untagged FLAGS FETCH.");

            await connection.WriteLineAsync("c25 NOOP", cancellationToken).ConfigureAwait(false);
            List<string> noopRepeatResponses = await ReadImapUntilTagAsync(connection, "c25", cancellationToken).ConfigureAwait(false);
            check(
                "imap.noop.flags-no-duplicate",
                noopRepeatResponses.Any(line => line == "c25 OK NOOP completed")
                && !noopRepeatResponses.Any(line => line.StartsWith("* ", StringComparison.Ordinal)),
                "A second NOOP did not repeat the already announced FLAGS update.");

            bool markedSeen = await store
                .ReconcileProviderMessageStateAsync(firstMessage.Id, true, false, cancellationToken)
                .ConfigureAwait(false);
            await connection.WriteLineAsync("c26 CHECK", cancellationToken).ConfigureAwait(false);
            List<string> checkFlagResponses = await ReadImapUntilTagAsync(connection, "c26", cancellationToken).ConfigureAwait(false);
            check(
                "imap.check.flags-update",
                markedSeen
                && checkFlagResponses.Any(line => line == "* 1 FETCH (FLAGS (\\Seen))")
                && checkFlagResponses.Any(line => line == "c26 OK CHECK completed"),
                "CHECK reported the synchronised read state change with an untagged FLAGS FETCH.");

            await connection.WriteLineAsync("c27 CHECK", cancellationToken).ConfigureAwait(false);
            List<string> checkRepeatResponses = await ReadImapUntilTagAsync(connection, "c27", cancellationToken).ConfigureAwait(false);
            check(
                "imap.check.flags-no-duplicate",
                checkRepeatResponses.Any(line => line == "c27 OK CHECK completed")
                && !checkRepeatResponses.Any(line => line.StartsWith("* ", StringComparison.Ordinal)),
                "A second CHECK did not repeat the already announced FLAGS update.");

            // A refreshed mailbox keeps existing sequence numbers and UIDs, appends the newly synchronised
            // message and reports the flag change in the same pass.
            byte[] fourthContent = BuildMessage(
                "Dave <dave@example.test>",
                "ada@example.test",
                "Synced message",
                "Wed, 03 Jan 2024 09:00:00 +0000",
                "<synced@example.test>",
                "Body of the synced message.");
            Message fourth = CreateMessage(account, inbox, 4, "Synced message", "Dave <dave@example.test>", fourthContent, 4);
            store.SeedMessage(fourth, fourthContent);
            bool markedUnreadAgain = await store
                .ReconcileProviderMessageStateAsync(firstMessage.Id, false, false, cancellationToken)
                .ConfigureAwait(false);
            await connection.WriteLineAsync("c28 NOOP", cancellationToken).ConfigureAwait(false);
            List<string> refreshResponses = await ReadImapUntilTagAsync(connection, "c28", cancellationToken).ConfigureAwait(false);
            check(
                "imap.refresh.exists-and-flags",
                markedUnreadAgain
                && refreshResponses.Any(line => line == "* 1 FETCH (FLAGS ())")
                && refreshResponses.Any(line => line == "* 2 EXISTS")
                && refreshResponses.Any(line => line == "c28 OK NOOP completed"),
                "Refresh announced the flag change and the newly synchronised message.");

            await connection.WriteLineAsync("c29 UID FETCH 1:* (UID FLAGS)", cancellationToken).ConfigureAwait(false);
            List<string> sequenceResponses = await ReadImapUntilTagAsync(connection, "c29", cancellationToken).ConfigureAwait(false);
            check(
                "imap.refresh.sequence-uid",
                sequenceResponses.Any(line => line == "* 1 FETCH (UID 1 FLAGS ())")
                && sequenceResponses.Any(line => line == "* 2 FETCH (UID 4 FLAGS ())")
                && sequenceResponses.Any(line => line == "c29 OK UID FETCH completed"),
                string.Join(" | ", sequenceResponses));

            await store.UpdateMessageAsync(fourth with { IsLocallyDeleted = true }, cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("c30 NOOP", cancellationToken).ConfigureAwait(false);
            List<string> removalResponses = await ReadImapUntilTagAsync(connection, "c30", cancellationToken).ConfigureAwait(false);
            check(
                "imap.refresh.expunge",
                removalResponses.Any(line => line == "* 2 EXPUNGE")
                && removalResponses.Any(line => line == "c30 OK NOOP completed"),
                "Refresh announced a message removed by synchronisation with its EXPUNGE sequence number.");

            // IDLE reports the same read state change while the client is idling, with the message count
            // and sequence/UID mapping unchanged.
            int idleCountBefore = store.MessagesInFolder(inbox.Id).Count;
            await connection.WriteLineAsync("c31 IDLE", cancellationToken).ConfigureAwait(false);
            string idleSyncLine = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("The IDLE continuation was not received.");
            bool markedSeenWhileIdle = await store
                .ReconcileProviderMessageStateAsync(firstMessage.Id, true, false, cancellationToken)
                .ConfigureAwait(false);
            string idleFlagLine = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("The untagged IDLE FLAGS update was not received.");
            int idleCountAfter = store.MessagesInFolder(inbox.Id).Count;
            await connection.WriteLineAsync("DONE", cancellationToken).ConfigureAwait(false);
            List<string> idleSyncResponses = await ReadImapUntilTagAsync(connection, "c31", cancellationToken).ConfigureAwait(false);
            check(
                "imap.idle.flags-update",
                idleSyncLine == "+ idling"
                && markedSeenWhileIdle
                && idleCountBefore == idleCountAfter
                && idleFlagLine == "* 1 FETCH (FLAGS (\\Seen))"
                && !idleSyncResponses.Any(line => line.StartsWith("* ", StringComparison.Ordinal))
                && idleSyncResponses.Any(line => line == "c31 OK IDLE completed"),
                "IDLE reported a read state change with unchanged message count using only one untagged FLAGS FETCH.");

            await connection.WriteLineAsync("c32 NOOP", cancellationToken).ConfigureAwait(false);
            List<string> postIdleResponses = await ReadImapUntilTagAsync(connection, "c32", cancellationToken).ConfigureAwait(false);
            check(
                "imap.idle.flags-no-duplicate",
                postIdleResponses.Any(line => line == "c32 OK NOOP completed")
                && !postIdleResponses.Any(line => line.StartsWith("* ", StringComparison.Ordinal)),
                "The FLAGS update announced during IDLE was not repeated afterwards.");

            await connection.WriteLineAsync("c33 LOGOUT", cancellationToken).ConfigureAwait(false);
            List<string> logoutResponses = await ReadImapUntilTagAsync(connection, "c33", cancellationToken).ConfigureAwait(false);
            check(
                "imap.logout",
                logoutResponses.Any(line => line.StartsWith("* BYE ", StringComparison.Ordinal))
                && logoutResponses.Any(line => line == "c33 OK LOGOUT completed"),
                "LOGOUT sent the BYE greeting and the tagged completion.");
        }
        finally
        {
            await server.StopAsync(CancellationToken.None).ConfigureAwait(false);
            server.Dispose();
        }
    }

    private static async Task RunSmtpChecksAsync(
        string dataDirectory,
        Action<string, bool, string> check,
        CancellationToken cancellationToken)
    {
        FakeMailStore store = new();
        Account account = CreateAccount();
        store.SeedAccount(account);
        string smtpDataDirectory = Path.Combine(dataDirectory, "smtp-explicit");
        SmtpOptions options = new()
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            Enabled = true,
            MaxConnections = 4,
            IdleTimeoutSeconds = 30,
            MaxMessageSizeBytes = 1024,
        };
        SmtpServer server = new(
            store,
            store,
            options,
            AuthenticateLocal,
            SenderAllowed,
            new SecurityOptions { GenerateSelfSignedCertificate = true },
            smtpDataDirectory,
            implicitTls: true,
            allowStartTls: false);
        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            int smtpPort = EndpointPort(server.Endpoint);
            check(
                "smtp.listener",
                server.IsRunning
                && smtpPort > 0
                && string.Equals(server.Protocol, "SMTP", StringComparison.Ordinal)
                && server.Endpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal),
                "SMTP listener bound " + server.Endpoint + ".");
            await using TestClient client = await TestClient.ConnectTlsAsync(smtpPort, cancellationToken).ConfigureAwait(false);
            string smtpCertificatePath = Path.Combine(smtpDataDirectory, "certs", "mailbridge-self-signed.pem");
            check(
                "smtp.explicit-security-options",
                File.Exists(smtpCertificatePath),
                "Explicit SecurityOptions and data directory were accepted; certificate cached at " + smtpCertificatePath + ".");
            ProtocolConnection connection = client.Connection;

            string greeting = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.greeting",
                greeting.StartsWith("220 ", StringComparison.Ordinal)
                && greeting.EndsWith(" MailBridge ESMTP ready", StringComparison.Ordinal),
                greeting);

            await connection.WriteLineAsync("EHLO selftest", cancellationToken).ConfigureAwait(false);
            List<string> ehloLines = await ReadSmtpResponseAsync(connection, cancellationToken).ConfigureAwait(false);
            string ehloText = string.Join("\n", ehloLines);
            check(
                "smtp.ehlo.capabilities",
                ehloText.Contains("SIZE 1024", StringComparison.Ordinal)
                && ehloText.Contains("8BITMIME", StringComparison.Ordinal)
                && ehloText.Contains("SMTPUTF8", StringComparison.Ordinal)
                && ehloText.Contains("AUTH PLAIN LOGIN", StringComparison.Ordinal)
                && !ehloText.Contains("STARTTLS", StringComparison.Ordinal),
                "EHLO advertised SIZE, 8BITMIME, SMTPUTF8 and AUTH PLAIN LOGIN, and no STARTTLS on an implicit TLS listener.");

            string authPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0" + TestAddress + "\0" + TestPassword));
            await connection.WriteLineAsync("AUTH PLAIN " + authPayload, cancellationToken).ConfigureAwait(false);
            string authResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.auth.plain",
                authResponse.StartsWith("235 ", StringComparison.Ordinal),
                authResponse);

            await connection.WriteLineAsync("MAIL FROM:<" + TestAddress + "> BODY=8BITMIME SMTPUTF8", cancellationToken).ConfigureAwait(false);
            string mailResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            await connection.WriteLineAsync("RCPT TO:<bob@example.test> NOTIFY=NEVER", cancellationToken).ConfigureAwait(false);
            string rcptResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            await connection.WriteLineAsync("DATA", cancellationToken).ConfigureAwait(false);
            string dataResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;

            byte[] message = BuildMessage(
                "Ada <ada@example.test>",
                "Bob <bob@example.test>",
                "SMTP self test",
                "Tue, 02 Jan 2024 10:00:00 +0000",
                "<smtp-selftest@example.test>",
                "Hello via SMTP.\r\n.dot stuffed line");
            string messageText = Encoding.UTF8.GetString(message);
            string stuffedText = messageText.Replace("\r\n.", "\r\n..", StringComparison.Ordinal);
            byte[] dataBlock = [.. Encoding.UTF8.GetBytes(stuffedText), .. ".\r\n"u8.ToArray()];
            using (IDisposable lease = await connection.LockWritesAsync(cancellationToken).ConfigureAwait(false))
            {
                await connection.WriteRawAsync(dataBlock, cancellationToken).ConfigureAwait(false);
                await connection.FlushRawAsync(cancellationToken).ConfigureAwait(false);
            }

            string queuedResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            IReadOnlyList<OutgoingMessage> outgoing = store.OutgoingMessages;
            bool queuedOk = queuedResponse == "250 2.0.0 Ok: queued"
                && mailResponse.StartsWith("250 ", StringComparison.Ordinal)
                && rcptResponse.StartsWith("250 ", StringComparison.Ordinal)
                && dataResponse.StartsWith("354 ", StringComparison.Ordinal)
                && outgoing.Count == 1
                && outgoing[0].From == TestAddress
                && outgoing[0].To.Contains("bob@example.test", StringComparer.OrdinalIgnoreCase)
                && outgoing[0].Subject == "SMTP self test"
                && !string.IsNullOrEmpty(outgoing[0].SubmissionId)
                && outgoing[0].State == OutgoingState.Pending
                && store.ContentExists(account.Id, outgoing[0].ContentHash);
            check(
                "smtp.data.queued",
                queuedOk,
                "DATA was durably queued after 354 and answered 250 2.0.0 Ok: queued; the queue entry has the envelope, subject and submission identifier.");

            byte[]? queuedBytes = outgoing.Count == 1
                ? store.ContentFor(account.Id, outgoing[0].ContentHash)
                : null;
            string queuedText = queuedBytes is null ? string.Empty : Encoding.UTF8.GetString(queuedBytes);
            check(
                "smtp.data.content-and-unstuffing",
                queuedText.Contains("Hello via SMTP.", StringComparison.Ordinal)
                && queuedText.Contains(".dot stuffed line", StringComparison.Ordinal)
                && !queuedText.Contains("..dot stuffed line", StringComparison.Ordinal),
                "The stored bytes contain the message body and the dot stuffed line was unstuffed.");

            await connection.WriteLineAsync("NOOP", cancellationToken).ConfigureAwait(false);
            string noopResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.connection.reusable",
                noopResponse.StartsWith("250 ", StringComparison.Ordinal),
                "The connection stayed open for further messages after DATA.");

            await connection.WriteLineAsync("MAIL FROM:<mallory@example.test>", cancellationToken).ConfigureAwait(false);
            string rejectedResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.sender.rejected",
                rejectedResponse == "550 5.7.1 Sender address not allowed for this account",
                rejectedResponse);

            await connection.WriteLineAsync("MAIL FROM:<" + TestAddress + ">", cancellationToken).ConfigureAwait(false);
            _ = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("RCPT TO:<bob@example.test>", cancellationToken).ConfigureAwait(false);
            _ = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("DATA", cancellationToken).ConfigureAwait(false);
            _ = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            byte[] oversized = [.. Encoding.UTF8.GetBytes("Subject: Oversized\r\n\r\n"), .. Encoding.UTF8.GetBytes(new string('x', 1500)), .. "\r\n.\r\n"u8.ToArray()];
            using (IDisposable lease = await connection.LockWritesAsync(cancellationToken).ConfigureAwait(false))
            {
                await connection.WriteRawAsync(oversized, cancellationToken).ConfigureAwait(false);
                await connection.FlushRawAsync(cancellationToken).ConfigureAwait(false);
            }

            string oversizedResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.size.rejected",
                oversizedResponse == "552 5.3.4 Message size exceeds fixed maximum message size"
                && store.OutgoingMessages.Count == 1,
                oversizedResponse);

            store.FailNextEnqueue = true;
            await connection.WriteLineAsync("MAIL FROM:<" + TestAddress + ">", cancellationToken).ConfigureAwait(false);
            _ = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("RCPT TO:<bob@example.test>", cancellationToken).ConfigureAwait(false);
            _ = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("DATA", cancellationToken).ConfigureAwait(false);
            _ = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            byte[] small = [.. Encoding.UTF8.GetBytes("Subject: Failure test\r\n\r\nBody.\r\n"), .. ".\r\n"u8.ToArray()];
            using (IDisposable lease = await connection.LockWritesAsync(cancellationToken).ConfigureAwait(false))
            {
                await connection.WriteRawAsync(small, cancellationToken).ConfigureAwait(false);
                await connection.FlushRawAsync(cancellationToken).ConfigureAwait(false);
            }

            string failureResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.queue.failure",
                failureResponse == "451 4.3.0 Temporary local problem"
                && store.OutgoingMessages.Count == 1,
                failureResponse);

            await connection.WriteLineAsync("QUIT", cancellationToken).ConfigureAwait(false);
            string quitResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.quit",
                quitResponse.StartsWith("221 ", StringComparison.Ordinal),
                quitResponse);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None).ConfigureAwait(false);
            server.Dispose();
        }
    }

    private static async Task RunPlaintextSmtpStartTlsCheckAsync(
        string dataDirectory,
        Action<string, bool, string> check,
        CancellationToken cancellationToken)
    {
        FakeMailStore store = new();
        store.SeedAccount(CreateAccount());
        string plaintextDataDirectory = Path.Combine(dataDirectory, "smtp-plaintext");
        SmtpOptions options = new()
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            Enabled = true,
            MaxConnections = 4,
            IdleTimeoutSeconds = 30,
            MaxMessageSizeBytes = 1024,
        };
        SmtpServer server = new(
            store,
            store,
            options,
            AuthenticateLocal,
            SenderAllowed,
            new SecurityOptions { GenerateSelfSignedCertificate = true },
            plaintextDataDirectory,
            implicitTls: false,
            allowStartTls: true);
        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            using TcpClient tcp = new();
            await tcp.ConnectAsync(IPAddress.Loopback, EndpointPort(server.Endpoint), cancellationToken).ConfigureAwait(false);
            await using ProtocolConnection connection = new(
                tcp.GetStream(),
                TimeSpan.FromSeconds(30),
                tcp.Client.RemoteEndPoint,
                isEncrypted: false);
            _ = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            await connection.WriteLineAsync("EHLO selftest", cancellationToken).ConfigureAwait(false);
            List<string> ehloLines = await ReadSmtpResponseAsync(connection, cancellationToken).ConfigureAwait(false);
            string ehloText = string.Join("\n", ehloLines);
            check(
                "smtp.plaintext.starttls-advertised",
                ehloText.Contains("250-STARTTLS", StringComparison.Ordinal),
                "A plaintext SMTP listener advertises STARTTLS.");

            await connection.WriteLineAsync("STARTTLS", cancellationToken).ConfigureAwait(false);
            string startTlsResponse = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            check(
                "smtp.plaintext.starttls-response",
                startTlsResponse == "220 2.0.0 Ready to start TLS",
                startTlsResponse);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None).ConfigureAwait(false);
            server.Dispose();
        }
    }

    private static bool AuthenticateLocal(string username, string password)
    {
        return string.Equals(username, TestAddress, StringComparison.OrdinalIgnoreCase)
            && string.Equals(password, TestPassword, StringComparison.Ordinal);
    }

    private static bool SenderAllowed(string authenticatedAddress, string sender)
    {
        return string.Equals(authenticatedAddress, sender, StringComparison.OrdinalIgnoreCase);
    }

    private static int EndpointPort(string endpoint)
    {
        int separator = endpoint.LastIndexOf(':');
        return separator >= 0
            && int.TryParse(endpoint[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            ? port
            : 0;
    }

    private static Account CreateAccount()
    {
        (string hash, string salt, int iterations) = PasswordHasher.Hash(TestPassword, TestPasswordIterations);
        return new Account(
            Guid.NewGuid(),
            "Ada",
            TestAddress,
            "mailcom",
            true,
            false,
            DateTimeOffset.UtcNow,
            null,
            hash,
            salt,
            iterations);
    }

    private static Folder CreateInbox(Account account)
    {
        return new Folder(
            Guid.NewGuid(),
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
            7,
            3);
    }

    private static Folder CreateSent(Account account)
    {
        return new Folder(
            Guid.NewGuid(),
            account.Id,
            "SENT",
            "Sent",
            "Sent",
            "SENT",
            [],
            true,
            false,
            false,
            null,
            9,
            1);
    }

    private static Message CreateMessage(
        Account account,
        Folder folder,
        uint localUid,
        string subject,
        string from,
        byte[] content,
        int sequence)
    {
        string contentHash = Convert.ToHexStringLower(SHA256.HashData(content));
        string date = "Mon, 01 Jan 2024 " + (11 + sequence).ToString("00", CultureInfo.InvariantCulture) + ":00:00 +0000";
        string envelope = "{\"date\":\"" + date + "\",\"subject\":\"" + subject
            + "\",\"from\":[\"" + from + "\"],\"sender\":[\"" + from + "\"],\"replyTo\":[\"" + from
            + "\"],\"to\":[\"ada@example.test\"],\"cc\":[],\"bcc\":[],\"inReplyTo\":null,\"messageId\":\"<message"
            + sequence.ToString(CultureInfo.InvariantCulture) + "@example.test>\"}";
        string bodyStructure = "{\"type\":\"TEXT\",\"subtype\":\"PLAIN\",\"params\":{\"charset\":\"utf-8\"}"
            + ",\"id\":null,\"description\":null,\"encoding\":\"7BIT\",\"size\":"
            + content.Length.ToString(CultureInfo.InvariantCulture)
            + ",\"lines\":2,\"md5\":null,\"disposition\":null,\"language\":null,\"location\":null}";
        return new Message(
            Guid.NewGuid(),
            account.Id,
            folder.Id,
            "provider-" + sequence.ToString(CultureInfo.InvariantCulture),
            localUid,
            subject,
            from,
            ["ada@example.test"],
            [],
            [],
            string.Empty,
            "<message" + sequence.ToString(CultureInfo.InvariantCulture) + "@example.test>",
            DateTimeOffset.Parse(date, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(date, CultureInfo.InvariantCulture),
            content.Length,
            false,
            false,
            null,
            null,
            IngestState.Complete,
            MessageFidelity.OriginalMime,
            contentHash,
            envelope,
            bodyStructure,
            false,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
    }

    private static byte[] BuildMessage(
        string from,
        string to,
        string subject,
        string date,
        string messageId,
        string body)
    {
        string text = "From: " + from + "\r\n"
            + "To: " + to + "\r\n"
            + "Subject: " + subject + "\r\n"
            + "Date: " + date + "\r\n"
            + "Message-ID: " + messageId + "\r\n"
            + "MIME-Version: 1.0\r\n"
            + "Content-Type: text/plain; charset=utf-8\r\n"
            + "\r\n"
            + body + "\r\n";
        return Encoding.UTF8.GetBytes(text);
    }

    private static async Task<List<string>> ReadImapUntilTagAsync(
        ProtocolConnection connection,
        string tag,
        CancellationToken cancellationToken)
    {
        List<string> lines = [];
        while (true)
        {
            string? line = await connection.ReadLineAsync(2_000_000, cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw new EndOfStreamException("The connection closed before the tagged response.");
            }

            StringBuilder combined = new(line);
            while (TryGetTrailingLiteralLength(combined.ToString(), out int literalLength))
            {
                byte[] literal = await connection.ReadExactlyAsync(literalLength, cancellationToken).ConfigureAwait(false);
                string? rest = await connection.ReadLineAsync(2_000_000, cancellationToken).ConfigureAwait(false);
                combined.Clear();
                combined.Append(line).Append(Encoding.UTF8.GetString(literal)).Append(rest ?? string.Empty);
                line = combined.ToString();
            }

            string result = combined.ToString();
            lines.Add(result);
            if (result == tag + " " || result.StartsWith(tag + " ", StringComparison.Ordinal))
            {
                return lines;
            }
        }
    }

    private static bool TryGetTrailingLiteralLength(string line, out int length)
    {
        length = 0;
        if (line.Length == 0 || line[^1] != '}' || line.Length < 3)
        {
            return false;
        }

        int open = line.LastIndexOf('{');
        if (open < 0 || open >= line.Length - 2)
        {
            return false;
        }

        string digits = line[(open + 1)..^1];
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out length) && length >= 0;
    }

    private static async Task<List<string>> ReadSmtpResponseAsync(
        ProtocolConnection connection,
        CancellationToken cancellationToken)
    {
        List<string> lines = [];
        while (true)
        {
            string? line = await connection.ReadLineAsync(1_000_000, cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw new EndOfStreamException("The connection closed before the SMTP response completed.");
            }

            lines.Add(line);
            if (line.Length < 4 || line[3] != '-')
            {
                return lines;
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class TestClient : IAsyncDisposable
    {
        private readonly TcpClient _client;

        private TestClient(TcpClient client, ProtocolConnection connection)
        {
            _client = client;
            Connection = connection;
        }

        public ProtocolConnection Connection { get; }

        public static async Task<TestClient> ConnectTlsAsync(int port, CancellationToken cancellationToken)
        {
            TcpClient client = new();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
                SslStream ssl = new(client.GetStream(), leaveInnerStreamOpen: false);
                SslClientAuthenticationOptions options = new()
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                };
                await ssl.AuthenticateAsClientAsync(options, cancellationToken).ConfigureAwait(false);
                ProtocolConnection connection = new(
                    ssl,
                    TimeSpan.FromSeconds(30),
                    client.Client.RemoteEndPoint,
                    isEncrypted: true);
                return new TestClient(client, connection);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
            _client.Dispose();
        }
    }

    /// <summary>An in-memory <see cref="IMailStore"/> and payload writer used only by the self check.</summary>
    private sealed class FakeMailStore : IMailStore, IBlobStore
    {
        private readonly object _gate = new();
        private readonly List<Account> _accounts = [];
        private readonly List<Folder> _folders = [];
        private readonly List<Message> _messages = [];
        private readonly List<OutgoingMessage> _outgoing = [];
        private readonly Dictionary<(Guid AccountId, string Hash), byte[]> _blobs = [];
        private readonly List<Guid> _messageSeedOrder = [];

        public bool FailNextEnqueue { get; set; }

        public IReadOnlyList<OutgoingMessage> OutgoingMessages
        {
            get
            {
                lock (_gate)
                {
                    return [.. _outgoing];
                }
            }
        }

        public void SeedAccount(Account account)
        {
            lock (_gate)
            {
                _accounts.Add(account);
            }
        }

        public void SeedFolder(Folder folder)
        {
            lock (_gate)
            {
                _folders.Add(folder);
            }
        }

        public void SeedMessage(Message message, byte[] content)
        {
            lock (_gate)
            {
                _messages.Add(message);
                _messageSeedOrder.Add(message.Id);
                _blobs[(message.AccountId, message.ContentHash)] = content;
            }
        }

        public Message GetMessage(uint localUid)
        {
            lock (_gate)
            {
                return _messages.First(message => message.LocalUid == localUid);
            }
        }

        public IReadOnlyList<Message> MessagesInFolder(Guid folderId)
        {
            lock (_gate)
            {
                return [.. _messages
                    .Where(message => message.FolderId == folderId && !message.IsLocallyDeleted)
                    .OrderBy(static message => message.LocalUid)];
            }
        }

        public bool ContentExists(Guid accountId, string contentHash)
        {
            lock (_gate)
            {
                return _blobs.ContainsKey((accountId, contentHash));
            }
        }

        public byte[]? ContentFor(Guid accountId, string contentHash)
        {
            lock (_gate)
            {
                return _blobs.TryGetValue((accountId, contentHash), out byte[]? content) ? content : null;
            }
        }

        public Task<string> WriteAsync(Guid accountId, byte[] content, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] copy = [.. content];
            string hash = Convert.ToHexStringLower(SHA256.HashData(copy));
            lock (_gate)
            {
                _blobs[(accountId, hash)] = copy;
            }

            return Task.FromResult(hash);
        }

        public Task<Stream> OpenReadAsync(Guid accountId, string contentHash, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[]? content = ContentFor(accountId, contentHash);
            if (content is null)
            {
                throw new InvalidOperationException(
                    "The fake blob store has no payload for hash '"
                    + contentHash
                    + "' in account '"
                    + accountId.ToString("D", CultureInfo.InvariantCulture)
                    + "'.");
            }

            return Task.FromResult<Stream>(new MemoryStream(content, writable: false));
        }

        public Task<bool> ExistsAsync(Guid accountId, string contentHash, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ContentExists(accountId, contentHash));
        }

        public Task DeleteAsync(Guid accountId, string contentHash, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _blobs.Remove((accountId, contentHash));
            }

            return Task.CompletedTask;
        }

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Account>> ListAccountsAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<Account>>([.. _accounts]);
            }
        }

        public Task<Account?> FindAccountByAddressAsync(string address, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_accounts.FirstOrDefault(
                    account => string.Equals(account.Address, address, StringComparison.OrdinalIgnoreCase)));
            }
        }

        public Task<Account?> GetAccountAsync(Guid accountId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_accounts.FirstOrDefault(account => account.Id == accountId));
            }
        }

        public Task<Account> AddAccountAsync(Account account, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _accounts.Add(account);
                return Task.FromResult(account);
            }
        }

        public Task UpdateAccountAsync(Account account, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                int index = _accounts.FindIndex(existing => existing.Id == account.Id);
                if (index >= 0)
                {
                    _accounts[index] = account;
                }
            }

            return Task.CompletedTask;
        }

        public Task RemoveAccountAsync(Guid accountId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _accounts.RemoveAll(account => account.Id == accountId);
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Folder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<Folder>>([.. _folders
                    .Where(folder => folder.AccountId == accountId)
                    .OrderBy(static folder => folder.FullName, StringComparer.Ordinal)]);
            }
        }

        public Task<Folder?> FindFolderByProviderIdAsync(
            Guid accountId,
            string providerFolderId,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_folders.FirstOrDefault(folder =>
                    folder.AccountId == accountId && folder.ProviderFolderId == providerFolderId));
            }
        }

        public Task<Folder> UpsertFolderAsync(Folder folder, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                int index = _folders.FindIndex(existing => existing.Id == folder.Id);
                if (index >= 0)
                {
                    _folders[index] = folder;
                }
                else
                {
                    _folders.Add(folder);
                }

                return Task.FromResult(folder);
            }
        }

        public Task<IReadOnlyList<Message>> ListMessagesAsync(Guid folderId, CancellationToken cancellationToken)
        {
            return ListMessagesAsync(folderId, int.MaxValue, cancellationToken);
        }

        public Task<IReadOnlyList<Message>> ListMessagesAsync(Guid folderId, int limit, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<Message>>([.. _messages
                    .Where(message => message.FolderId == folderId && !message.IsLocallyDeleted)
                    .OrderBy(static message => message.LocalUid)
                    .Take(limit)]);
            }
        }

        public Task<int> CountMessagesAsync(Guid folderId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_messages.Count(message => message.FolderId == folderId && !message.IsLocallyDeleted));
            }
        }

        public Task<int> CountUnreadMessagesAsync(Guid folderId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_messages.Count(message =>
                    message.FolderId == folderId
                    && !message.IsLocallyDeleted
                    && !(message.PendingRead ?? message.IsRead)));
            }
        }

        public Task<IReadOnlyList<Message>> ListPendingMessageStatesAsync(
            Guid accountId,
            int limit,
            CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(limit);
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<Message>>([.. _messages
                    .Where(message => message.AccountId == accountId
                        && !message.IsLocallyDeleted
                        && (message.PendingRead is not null || message.PendingFlagged is not null)
                        && _folders.Any(folder => folder.Id == message.FolderId && folder.AccountId == accountId))
                    .OrderBy(static message => message.FirstSeenUtc.ToUniversalTime())
                    .ThenBy(static message => message.Id.ToString("D", CultureInfo.InvariantCulture), StringComparer.Ordinal)
                    .Take(limit)]);
            }
        }

        public Task<Message?> FindMessageAsync(Guid folderId, string providerMessageId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_messages.FirstOrDefault(message =>
                    message.FolderId == folderId && message.ProviderMessageId == providerMessageId));
            }
        }

        public Task<Message?> FindMessageByUidAsync(Guid folderId, uint localUid, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_messages.FirstOrDefault(message =>
                    message.FolderId == folderId && message.LocalUid == localUid));
            }
        }

        public Task<Message> UpsertMessageAsync(Message message, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Message stored = message;
                if (stored.LocalUid == 0)
                {
                    stored = stored with { LocalUid = AllocateUidLocked(stored.FolderId) };
                }

                int index = _messages.FindIndex(existing => existing.Id == stored.Id);
                if (index >= 0)
                {
                    _messages[index] = stored;
                }
                else
                {
                    _messages.Add(stored);
                }

                return Task.FromResult(stored);
            }
        }

        public Task UpdateMessageAsync(Message message, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                int index = _messages.FindIndex(existing => existing.Id == message.Id);
                if (index >= 0)
                {
                    _messages[index] = message;
                }
            }

            return Task.CompletedTask;
        }

        public Task<bool> ReconcileProviderMessageStateAsync(
            Guid messageId,
            bool providerRead,
            bool providerFlagged,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                int index = _messages.FindIndex(existing => existing.Id == messageId);
                if (index < 0)
                {
                    return Task.FromResult(false);
                }

                Message current = _messages[index];
                bool changed = false;
                if (current.PendingRead is null || current.PendingRead == providerRead)
                {
                    changed |= current.IsRead != providerRead || current.PendingRead is not null;
                    current = current with { IsRead = providerRead, PendingRead = null };
                }

                if (current.PendingFlagged is null || current.PendingFlagged == providerFlagged)
                {
                    changed |= current.IsFlagged != providerFlagged || current.PendingFlagged is not null;
                    current = current with { IsFlagged = providerFlagged, PendingFlagged = null };
                }

                if (changed)
                {
                    _messages[index] = current with { LastSeenUtc = DateTimeOffset.UtcNow };
                }

                return Task.FromResult(changed);
            }
        }

        public Task<IReadOnlyList<Attachment>> ListAttachmentsAsync(Guid messageId, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<Attachment>>([]);
        }

        public Task<Attachment> UpsertAttachmentAsync(Attachment attachment, CancellationToken cancellationToken)
        {
            return Task.FromResult(attachment);
        }

        public Task<uint> AllocateUidAsync(Guid folderId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(AllocateUidLocked(folderId));
            }
        }

        public Task<Stream> OpenMessageContentAsync(Message message, CancellationToken cancellationToken)
        {
            byte[]? content = ContentFor(message.AccountId, message.ContentHash);
            if (content is null)
            {
                throw new InvalidOperationException("The fake store has no payload for message '" + message.Id.ToString("D", CultureInfo.InvariantCulture) + "'.");
            }

            return Task.FromResult<Stream>(new MemoryStream(content, writable: false));
        }

        public Task<OutgoingMessage> EnqueueOutgoingAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            if (FailNextEnqueue)
            {
                FailNextEnqueue = false;
                throw new InvalidOperationException("The fake queue write was set to fail.");
            }

            lock (_gate)
            {
                _outgoing.Add(message);
                return Task.FromResult(message);
            }
        }

        public Task<IReadOnlyList<OutgoingMessage>> ListOutgoingAsync(
            OutgoingState? state,
            int limit,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                IEnumerable<OutgoingMessage> items = _outgoing
                    .Where(message => state is null || message.State == state)
                    .OrderBy(static message => message.CreatedUtc)
                    .Take(limit);
                return Task.FromResult<IReadOnlyList<OutgoingMessage>>([.. items]);
            }
        }

        public Task<int> CountOutgoingAsync(IReadOnlyCollection<OutgoingState> states, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_outgoing.Count(message => states.Contains(message.State)));
            }
        }

        public Task UpdateOutgoingAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                int index = _outgoing.FindIndex(existing => existing.Id == message.Id);
                if (index >= 0)
                {
                    _outgoing[index] = message;
                }
            }

            return Task.CompletedTask;
        }

        public Task<Stream> OpenOutgoingContentAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            byte[]? content = ContentFor(message.AccountId, message.ContentHash);
            if (content is null)
            {
                throw new InvalidOperationException("The fake store has no payload for outgoing message '" + message.Id.ToString("D", CultureInfo.InvariantCulture) + "'.");
            }

            return Task.FromResult<Stream>(new MemoryStream(content, writable: false));
        }

        public Task RecordForwardDeliveryAsync(
            Guid messageId,
            Guid ruleId,
            Guid destinationId,
            string state,
            CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ForwardingRule>> ListForwardingRulesAsync(
            Guid accountId,
            CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ForwardingRule>>([]);
        }

        public Task<ForwardingRule> UpsertForwardingRuleAsync(ForwardingRule rule, CancellationToken cancellationToken)
        {
            return Task.FromResult(rule);
        }

        public Task<IReadOnlyList<AccountEnvironmentEntry>> ListAccountEnvironmentAsync(Guid accountId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<AccountEnvironmentEntry>>([]);
            }
        }

        public Task SetAccountEnvironmentAsync(Guid accountId, string name, string value, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAccountEnvironmentAsync(Guid accountId, string name, CancellationToken cancellationToken)
        {
            return Task.FromResult(false);
        }

        public Task<string?> GetAccountEnvironmentValueAsync(Guid accountId, string name, CancellationToken cancellationToken)
        {
            return Task.FromResult<string?>(null);
        }

        private uint AllocateUidLocked(Guid folderId)
        {
            int folderIndex = _folders.FindIndex(folder => folder.Id == folderId);
            uint maxUid = 0;
            foreach (Message message in _messages)
            {
                if (message.FolderId == folderId && message.LocalUid > maxUid)
                {
                    maxUid = message.LocalUid;
                }
            }

            uint next = 1;
            if (folderIndex >= 0)
            {
                Folder folder = _folders[folderIndex];
                next = folder.UidNext > maxUid ? folder.UidNext : maxUid + 1;
                if (next == 0)
                {
                    next = 1;
                }

                _folders[folderIndex] = folder with { UidNext = next + 1 };
            }
            else if (maxUid > 0)
            {
                next = maxUid + 1;
            }

            return next;
        }
    }
}
