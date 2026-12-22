using System.Globalization;
using System.Runtime.CompilerServices;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Domain;
using MailBridge.Core.Logging;
using MailBridge.Core.Mime;

namespace MailBridge.Sync;

/// <summary>What a synchronisation pass covers.</summary>
/// <param name="Since">The oldest message to consider. Null means everything.</param>
/// <param name="IncludeAllFolders">Whether every folder is covered, or only the ones the caller names.</param>
/// <param name="FolderProviderIds">The folders to cover when <paramref name="IncludeAllFolders"/> is false.</param>
/// <param name="MaxMessagesPerFolder">How many new messages one pass stores per folder before it pauses.</param>
/// <param name="FetchBodies">Whether the body is fetched and stored.</param>
/// <param name="FetchAttachments">Whether the attachments are fetched and stored.</param>
/// <param name="Quiet">
/// Whether the routine pass summary is left out of the log unless the pass stored something, failed or
/// paused. Short polls run between full passes and would otherwise log every few seconds.
/// </param>
/// <param name="RefreshExisting">
/// Whether stored messages are revisited in a rotating sweep so provider-side read and flag changes
/// are observed. Short polls leave this off and only look at the newest pages.
/// </param>
public sealed record SyncScope(
    DateTimeOffset? Since = null,
    bool IncludeAllFolders = true,
    IReadOnlyList<string>? FolderProviderIds = null,
    int MaxMessagesPerFolder = 500,
    bool FetchBodies = true,
    bool FetchAttachments = true,
    bool Quiet = false,
    bool RefreshExisting = true);

/// <summary>What a synchronisation pass achieved.</summary>
/// <param name="FoldersSeen">The folders the provider reported.</param>
/// <param name="MessagesStored">The messages that were stored for the first time.</param>
/// <param name="MessagesUpdated">The messages whose state changed.</param>
/// <param name="AttachmentsStored">The attachments that were stored.</param>
/// <param name="Completed">Whether the pass finished without being cut short by a failure.</param>
/// <param name="StopReason">Why the pass stopped, when it did not complete.</param>
/// <param name="Paused">Whether the pass stopped because it reached its message allowance and will continue next time.</param>
/// <param name="RetryAfter">How long until the request budget is expected to allow the next pass, when known.</param>
/// <param name="FailureKey">
/// A stable name for the kind of failure, when the caller needs to recognise that the same failure
/// repeats. The stop reason names the step that failed and can change between passes, so the key
/// names the cause instead.
/// </param>
/// <param name="PendingFolders">
/// The folders the pass did not finish, so the caller can say which mail is still being fetched. The
/// provider's own folder counters are not used for this, because they do not always match the number
/// of messages a folder holds.
/// </param>
public sealed record SyncResult(
    int FoldersSeen,
    int MessagesStored,
    int MessagesUpdated,
    int AttachmentsStored,
    bool Completed,
    string? StopReason,
    bool Paused = false,
    TimeSpan? RetryAfter = null,
    string? FailureKey = null,
    IReadOnlyList<string>? PendingFolders = null);

/// <summary>
/// Pulls the mailbox from the provider and writes it into the local archive.
/// </summary>
/// <remarks>
/// The provider serves a body as HTML and the headers as structured data, so a stored message is always
/// reconstructed. The reconstruction is built by <see cref="MimeBuilder"/> and the IMAP envelope and body
/// structure are computed once, when the message is stored, and kept on the message row.
/// <para>
/// Reading a body through the provider's body endpoint does not mark the message read, because the read
/// state is a separate call that the provider's own application makes when a person opens a message. The
/// engine therefore never triggers that call, and a backfill leaves the mailbox's read state alone.
/// </para>
/// <para>
/// A message is stored only after its headers, body and attachments were all fetched. When a fetch fails
/// (the request budget refused it, the provider was briefly unavailable, the session ended) the pass stops
/// with a reason instead of storing a partial message, so the next pass retries the same message and no
/// empty or incomplete message is ever left behind as complete.
/// </para>
/// </remarks>
public sealed class SyncEngine
{
    private const int PageSize = 50;
    private const int RecentPages = 4;
    private const int MaximumPagesPerFolder = 60;

    private static readonly ConditionalWeakTable<IMailStore, SyncFolderCursors> _sharedCursors = new();

    private readonly IMailStore _store;
    private readonly IBlobStore _blobs;
    private readonly IProviderTransport _transport;
    private readonly SyncFolderCursors _cursors;

    /// <summary>Creates the engine.</summary>
    public SyncEngine(IMailStore store, IBlobStore blobs, IProviderTransport transport)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(transport);
        _store = store;
        _blobs = blobs;
        _transport = transport;
        // The sweep position belongs to the store, not to one engine instance, because the worker
        // builds a fresh engine for every pass. Weak keys keep test stores isolated and collectable.
        _cursors = _sharedCursors.GetValue(store, static _ => new SyncFolderCursors());
    }

    /// <summary>Runs one synchronisation pass for an account.</summary>
    /// <param name="accountId">The account to synchronise.</param>
    /// <param name="scope">What the pass covers.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="onFolderChanged">
    /// Called with the full name of the folder the pass starts processing, and with null when it stops
    /// processing that folder.
    /// </param>
    /// <returns>What the pass achieved.</returns>
    public async Task<SyncResult> RunAsync(
        Guid accountId,
        SyncScope scope,
        CancellationToken cancellationToken,
        Action<string?>? onFolderChanged = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<ProviderFolder> providerFolders;
        try
        {
            providerFolders = await _transport.ListFoldersAsync(accountId, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderThrottledException ex)
        {
            MailBridgeLog.Info("Sync", "The folder list is deferred by the request budget: " + ex.Message);
            return new SyncResult(0, 0, 0, 0, true, null, Paused: true, RetryAfter: ex.RetryAfter);
        }
        catch (ProviderAuthenticationRequiredException ex)
        {
            // The account needs a person, so the caller reports it once and keeps it quiet until the
            // operator signs in again.
            return new SyncResult(
                0,
                0,
                0,
                0,
                false,
                "the folder list could not be read: " + ex.Message,
                FailureKey: SyncFailureKeys.NeedsOperator);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The caller logs the failure and keeps it quiet while it repeats, so the engine
            // only reports it through the result.
            return new SyncResult(0, 0, 0, 0, false, "the folder list could not be read: " + ex.Message);
        }

        List<Folder> folders = [];
        foreach (ProviderFolder providerFolder in providerFolders)
        {
            Folder? existing = await _store.FindFolderByProviderIdAsync(accountId, providerFolder.ProviderFolderId, cancellationToken).ConfigureAwait(false);
            Folder folder = existing ?? new Folder(
                Guid.NewGuid(),
                accountId,
                providerFolder.ProviderFolderId,
                providerFolder.Name,
                providerFolder.FullName,
                providerFolder.Type,
                providerFolder.Flags,
                providerFolder.SystemFolder,
                providerFolder.Pop3Include,
                providerFolder.Virtual,
                null,
                1,
                1);
            folder = folder with
            {
                Name = providerFolder.Name,
                FullName = providerFolder.FullName,
                Type = providerFolder.Type,
                Flags = providerFolder.Flags,
                SystemFolder = providerFolder.SystemFolder,
                Pop3Include = providerFolder.Pop3Include,
                Virtual = providerFolder.Virtual,
                TotalMessages = providerFolder.TotalMessages ?? folder.TotalMessages,
                UnreadMessages = providerFolder.UnreadMessages ?? folder.UnreadMessages,
            };
            folders.Add(await _store.UpsertFolderAsync(folder, cancellationToken).ConfigureAwait(false));
        }

        int stored = 0;
        int updated = 0;
        int attachmentsStored = 0;
        string? stopReason = null;
        string? failureKey = null;
        bool completed = true;
        bool paused = false;
        TimeSpan? retryAfter = null;
        List<string> pendingFolders = [];

        foreach (Folder folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!scope.IncludeAllFolders && scope.FolderProviderIds is { Count: > 0 } wanted
                && !wanted.Contains(folder.ProviderFolderId, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (folder.Virtual)
            {
                continue;
            }

            FolderOutcome outcome;
            onFolderChanged?.Invoke(folder.FullName);
            try
            {
                outcome = await SyncFolderAsync(accountId, folder, scope, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                onFolderChanged?.Invoke(null);
            }

            stored += outcome.Stored;
            updated += outcome.Updated;
            attachmentsStored += outcome.Attachments;

            if (!outcome.Completed)
            {
                completed = false;
                stopReason = outcome.StopReason;
                failureKey = outcome.FailureKey;
                pendingFolders.Add(folder.FullName);
                CollectPendingFolders(folders, folder, pendingFolders);
                break;
            }

            if (outcome.Paused)
            {
                paused = true;
                retryAfter = outcome.RetryAfter;
                pendingFolders.Add(folder.FullName);
                CollectPendingFolders(folders, folder, pendingFolders);
                break;
            }
        }

        if (!scope.Quiet || stored > 0 || updated > 0 || !completed || paused)
        {
            MailBridgeLog.Info(
                "Sync",
                "Synchronisation pass finished for account " + accountId.ToString("N") + ": " + stored.ToString(CultureInfo.InvariantCulture)
                + " stored, " + updated.ToString(CultureInfo.InvariantCulture) + " updated, "
                + attachmentsStored.ToString(CultureInfo.InvariantCulture) + " attachments, "
                + (!completed ? "stopped: " + stopReason : paused ? "paused at its message allowance." : "completed."),
                new Dictionary<string, object?> { ["accountId"] = accountId.ToString("N") });
        }

        return new SyncResult(folders.Count, stored, updated, attachmentsStored, completed, stopReason, paused, retryAfter, failureKey, pendingFolders);
    }

    /// <summary>Names the folders that the pass did not reach, so the caller can say what is still missing.</summary>
    /// <param name="folders">The folders of the account in the order they were visited.</param>
    /// <param name="current">The folder the pass stopped at.</param>
    /// <param name="pending">The list to add the remaining folders to.</param>
    private static void CollectPendingFolders(IReadOnlyList<Folder> folders, Folder current, List<string> pending)
    {
        bool reachedCurrent = false;
        foreach (Folder folder in folders)
        {
            if (!reachedCurrent)
            {
                if (ReferenceEquals(folder, current))
                {
                    reachedCurrent = true;
                }

                continue;
            }

            if (!folder.Virtual)
            {
                pending.Add(folder.FullName);
            }
        }
    }

    private async Task<FolderOutcome> SyncFolderAsync(
        Guid accountId,
        Folder folder,
        SyncScope scope,
        CancellationToken cancellationToken)
    {
        FolderScan scan = new();
        int cursor = _cursors.NextPage(accountId, folder.Id);

        // The newest pages are always checked first so new mail and recent state changes are picked
        // up quickly without waiting for the rotating sweep to reach the top of the folder.
        await ScanPagesAsync(
            accountId,
            folder,
            scope,
            startPage: 0,
            maxPages: RecentPages,
            stopWhenPageHasNoNew: true,
            scan,
            cancellationToken).ConfigureAwait(false);

        if (scope.RefreshExisting
            && scan.Completed
            && scan.LastCompletedPage >= 0
            && cursor <= scan.LastCompletedPage)
        {
            // The sweep can start after the pages the recent scan just covered.
            cursor = scan.LastCompletedPage + 1;
            _cursors.SetNextPage(accountId, folder.Id, cursor);
        }

        if (!scan.Completed || scan.Paused)
        {
            return scan.ToOutcome();
        }

        if (!scope.RefreshExisting)
        {
            return scan.ToOutcome();
        }

        if (scan.ReachedEnd)
        {
            // The recent pages covered the whole folder; the next sweep starts from the top again.
            _cursors.SetNextPage(accountId, folder.Id, 1);
            return scan.ToOutcome();
        }

        int sweepStart = cursor;
        int completedBefore = scan.CompletedPages;
        int storedBefore = scan.Stored;
        scan.ReachedEnd = false;
        scan.HitPageLimit = false;

        // The sweep continues the initial backfill while it has not reached the end of the folder,
        // then keeps rotating through the stored pages on later passes. Each page is visited once
        // per sweep and only the list endpoint is used for stored messages, so revisiting existing
        // messages costs one request per page rather than a body fetch per message.
        await ScanPagesAsync(
            accountId,
            folder,
            scope,
            startPage: sweepStart,
            maxPages: MaximumPagesPerFolder,
            stopWhenPageHasNoNew: false,
            scan,
            cancellationToken).ConfigureAwait(false);

        int completedSweep = scan.CompletedPages - completedBefore;
        if (scan.HitPageLimit && scan.Completed && !scan.Paused)
        {
            if (scan.Stored > storedBefore)
            {
                // More messages were being added when the page allowance was reached, so keep the
                // pass pending instead of advancing the window past the unfetched mail.
                MailBridgeLog.Info(
                    "Sync",
                    "The pass scanned " + MaximumPagesPerFolder.ToString(CultureInfo.InvariantCulture)
                    + " pages of " + folder.FullName + " and paused before the end of the folder.");
                scan.Paused = true;
            }
            else
            {
                MailBridgeLog.Debug(
                    "Sync",
                    "The pass revisited " + completedSweep.ToString(CultureInfo.InvariantCulture)
                    + " pages of " + folder.FullName + " and will continue on the next pass.");
            }
        }

        int nextCursor;
        if (scan.ReachedEnd)
        {
            nextCursor = 1;
        }
        else if (completedSweep > 0)
        {
            nextCursor = sweepStart + completedSweep;
        }
        else
        {
            nextCursor = sweepStart;
        }

        _cursors.SetNextPage(accountId, folder.Id, nextCursor);
        return scan.ToOutcome();
    }

    private async Task<bool> ReconcileExistingStateAsync(
        Message existingMessage,
        ProviderMessage providerMessage,
        CancellationToken cancellationToken)
    {
        // A pending local value is passed to the store's reconciliation even when it differs
        // from the provider listing: only the store knows whether that pending value was
        // already accepted, in which case the differing listing is newer provider state.
        bool stateMayChange =
            existingMessage.PendingRead is not null
            || existingMessage.PendingFlagged is not null
            || existingMessage.IsRead != providerMessage.IsRead
            || existingMessage.IsFlagged != providerMessage.IsFlagged;
        return stateMayChange
            && await _store.ReconcileProviderMessageStateAsync(
                existingMessage.Id,
                providerMessage.IsRead,
                providerMessage.IsFlagged,
                cancellationToken).ConfigureAwait(false);
    }

    private async Task ScanPagesAsync(
        Guid accountId,
        Folder folder,
        SyncScope scope,
        int startPage,
        int maxPages,
        bool stopWhenPageHasNoNew,
        FolderScan scan,
        CancellationToken cancellationToken)
    {
        string? continuation = startPage > 0 ? startPage.ToString(CultureInfo.InvariantCulture) : null;
        int pages = 0;
        int currentPage = startPage;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ProviderMessagePage page;
            try
            {
                page = await _transport.ListMessagesAsync(accountId, folder.ProviderFolderId, continuation, PageSize, cancellationToken).ConfigureAwait(false);
            }
            catch (ProviderThrottledException ex)
            {
                MailBridgeLog.Info("Sync", "The message list of folder " + folder.FullName + " is deferred by the request budget: " + ex.Message);
                scan.Paused = true;
                scan.RetryAfter = ex.RetryAfter;
                return;
            }
            catch (ProviderAuthenticationRequiredException ex)
            {
                // The account needs a person, so the caller reports it once and keeps it quiet until
                // the operator signs in again.
                scan.Completed = false;
                scan.StopReason = "the message list of " + folder.FullName + " could not be read: " + ex.Message;
                scan.FailureKey = SyncFailureKeys.NeedsOperator;
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The caller logs the failure and keeps it quiet while it repeats, so the engine
                // only reports it through the result.
                scan.Completed = false;
                scan.StopReason = "the message list of " + folder.FullName + " could not be read: " + ex.Message;
                return;
            }

            if (page.Messages.Count == 0)
            {
                scan.ReachedEnd = true;
                return;
            }

            bool newInPage = false;

            foreach (ProviderMessage providerMessage in page.Messages)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Message? existingMessage = await _store.FindMessageAsync(folder.Id, providerMessage.ProviderMessageId, cancellationToken).ConfigureAwait(false);
                bool outsideIngestWindow = scope.Since is { } since && providerMessage.InternalDateUtc < since;

                if (outsideIngestWindow)
                {
                    // New-message ingestion stays window-limited, but a message that is already stored
                    // still has its provider read and flag state reconciled even when it is older than
                    // the ingestion window.
                    if (existingMessage is not null
                        && await ReconcileExistingStateAsync(existingMessage, providerMessage, cancellationToken).ConfigureAwait(false))
                    {
                        scan.Updated++;
                    }

                    continue;
                }

                if (existingMessage is null || existingMessage.Ingest is not (IngestState.Complete or IngestState.Failed))
                {
                    StoreOutcome storedOutcome = await StoreMessageAsync(accountId, folder, providerMessage, scope, cancellationToken).ConfigureAwait(false);
                    if (storedOutcome.Throttled)
                    {
                        // The budget ran out before this message could be fetched; it stays unstored and
                        // the next pass picks it up again from the same place.
                        scan.Paused = true;
                        scan.RetryAfter = storedOutcome.RetryAfter;
                        return;
                    }

                    if (storedOutcome.Failure is not null)
                    {
                        scan.Completed = false;
                        scan.StopReason = storedOutcome.Failure;
                        scan.FailureKey = storedOutcome.FailureKey;
                        return;
                    }

                    scan.Stored++;
                    newInPage = true;
                    scan.Attachments += storedOutcome.Attachments;
                    if (scan.Stored >= Math.Max(1, scope.MaxMessagesPerFolder))
                    {
                        // A paced pause: the next pass picks up from the stored messages and continues.
                        MailBridgeLog.Info("Sync", "The pass stored its allowance of " + scan.Stored.ToString(CultureInfo.InvariantCulture) + " messages in " + folder.FullName + " and paused.");
                        scan.Paused = true;
                        return;
                    }

                    continue;
                }

                if (await ReconcileExistingStateAsync(existingMessage, providerMessage, cancellationToken).ConfigureAwait(false))
                {
                    scan.Updated++;
                }
            }

            pages++;
            scan.CompletedPages++;
            scan.LastCompletedPage = currentPage;
            if (string.IsNullOrEmpty(page.ContinuationToken))
            {
                scan.ReachedEnd = true;
                return;
            }

            if (stopWhenPageHasNoNew && !newInPage)
            {
                return;
            }

            if (pages >= Math.Max(1, maxPages))
            {
                scan.HitPageLimit = true;
                return;
            }

            continuation = page.ContinuationToken;
            currentPage++;
        }
    }

    private async Task<StoreOutcome> StoreMessageAsync(
        Guid accountId,
        Folder folder,
        ProviderMessage providerMessage,
        SyncScope scope,
        CancellationToken cancellationToken)
    {
        // The message list entry normally carries the headers, the dates, the flags and the attachment
        // metadata, so the separate header fetch is skipped to halve the requests per message. It is only
        // made when the list entry came without headers at all.
        ProviderMessage detail = providerMessage;
        if (scope.FetchBodies && string.IsNullOrWhiteSpace(detail.MessageIdHeader) && string.IsNullOrWhiteSpace(detail.From))
        {
            try
            {
                detail = await _transport.GetMessageAsync(accountId, folder.ProviderFolderId, providerMessage.ProviderMessageId, cancellationToken).ConfigureAwait(false)
                    ?? providerMessage;
            }
            catch (ProviderThrottledException ex)
            {
                MailBridgeLog.Info("Sync", "The headers of message " + providerMessage.ProviderMessageId + " are deferred by the request budget: " + ex.Message);
                return new StoreOutcome(0, null, true, ex.RetryAfter);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MailBridgeLog.Warn("Sync", "The headers of message " + providerMessage.ProviderMessageId + " could not be read: " + ex.Message);
                return new StoreOutcome(
                    0,
                    "the headers of message " + providerMessage.ProviderMessageId + " could not be read: " + ex.Message,
                    FailureKey: FailureKeyOf(ex));
            }
        }

        byte[]? html = null;
        byte[]? plain = null;

        if (scope.FetchBodies)
        {
            ProviderBody? body;
            try
            {
                body = await _transport.GetBodyAsync(accountId, detail.ProviderMessageId, cancellationToken).ConfigureAwait(false);
            }
            catch (ProviderThrottledException ex)
            {
                MailBridgeLog.Info("Sync", "The body of message " + detail.ProviderMessageId + " is deferred by the request budget: " + ex.Message);
                return new StoreOutcome(0, null, true, ex.RetryAfter);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MailBridgeLog.Warn("Sync", "The body of message " + detail.ProviderMessageId + " could not be read: " + ex.Message);
                return new StoreOutcome(
                    0,
                    "the body of message " + detail.ProviderMessageId + " could not be read: " + ex.Message,
                    FailureKey: FailureKeyOf(ex));
            }

            if (body is null)
            {
                return new StoreOutcome(0, "the provider returned no body for message " + detail.ProviderMessageId);
            }

            html = System.Text.Encoding.UTF8.GetBytes(body.Html ?? string.Empty);
            plain = body.PlainText is null ? null : System.Text.Encoding.UTF8.GetBytes(body.PlainText);
        }

        List<MimeAttachment> mimeAttachments = [];
        List<string> providerAttachmentIds = [];

        if (scope.FetchAttachments)
        {
            foreach (ProviderAttachment attachment in detail.Attachments)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ProviderAttachmentData? data;
                try
                {
                    data = await _transport.GetAttachmentAsync(accountId, detail.ProviderMessageId, attachment.ProviderAttachmentId, cancellationToken).ConfigureAwait(false);
                }
                catch (ProviderThrottledException ex)
                {
                    MailBridgeLog.Info("Sync", "An attachment of message " + detail.ProviderMessageId + " is deferred by the request budget: " + ex.Message);
                    return new StoreOutcome(0, null, true, ex.RetryAfter);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    MailBridgeLog.Warn("Sync", "The attachment " + attachment.ProviderAttachmentId + " of message " + detail.ProviderMessageId + " could not be read: " + ex.Message);
                    return new StoreOutcome(
                        0,
                        "an attachment of message " + detail.ProviderMessageId + " could not be read: " + ex.Message,
                        FailureKey: FailureKeyOf(ex));
                }

                if (data is null)
                {
                    return new StoreOutcome(0, "the provider returned no data for an attachment of message " + detail.ProviderMessageId);
                }

                mimeAttachments.Add(new MimeAttachment(
                    data.FileName,
                    data.ContentType,
                    data.Content,
                    attachment.ContentId,
                    attachment.IsInline));
                providerAttachmentIds.Add(attachment.ProviderAttachmentId);
            }
        }

        byte[] mime = MimeBuilder.Build(new MimeBuilderInput(
            detail.MessageIdHeader,
            detail.From,
            detail.To,
            detail.Cc,
            detail.Bcc,
            detail.ReplyTo,
            detail.Subject,
            detail.DateUtc,
            html ?? System.Text.Encoding.UTF8.GetBytes(string.Empty),
            plain,
            mimeAttachments,
            "mailcom",
            detail.ProviderMessageId,
            DateTimeOffset.UtcNow));

        string hash = await _blobs.WriteAsync(accountId, mime, cancellationToken).ConfigureAwait(false);

        string envelope = ImapStructure.BuildEnvelope(
            detail.DateUtc.ToUniversalTime().ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture),
            detail.Subject,
            detail.From,
            detail.To,
            detail.Cc,
            detail.Bcc,
            detail.ReplyTo,
            detail.MessageIdHeader);
        string bodyStructure = ImapStructure.BuildBodyStructure(mime);

        Message message = new(
            Guid.NewGuid(),
            accountId,
            folder.Id,
            detail.ProviderMessageId,
            0,
            detail.Subject,
            detail.From,
            detail.To,
            detail.Cc,
            detail.Bcc,
            detail.ReplyTo,
            detail.MessageIdHeader,
            detail.DateUtc,
            detail.InternalDateUtc,
            mime.LongLength,
            detail.IsRead,
            detail.IsFlagged,
            null,
            null,
            mimeAttachments.Count > 0 ? IngestState.AttachmentsPending : IngestState.Complete,
            MessageFidelity.Reconstructed,
            hash,
            envelope,
            bodyStructure,
            false,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        // The message row is stored before its attachment rows because the attachment rows reference it.
        // While attachments are outstanding the row stays AttachmentsPending, so a crash or failure before
        // every attachment blob and metadata row is durable leaves it retryable instead of Complete with
        // missing attachments. The next pass stores the attachments again, and their upserts are idempotent.
        Message storedMessage = await _store.UpsertMessageAsync(message, cancellationToken).ConfigureAwait(false);
        if (mimeAttachments.Count == 0)
        {
            return new StoreOutcome(0, null);
        }

        string[] attachmentHashes = new string[mimeAttachments.Count];
        for (int index = 0; index < mimeAttachments.Count; index++)
        {
            attachmentHashes[index] = await _blobs.WriteAsync(accountId, mimeAttachments[index].Content, cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < mimeAttachments.Count; index++)
        {
            MimeAttachment attachment = mimeAttachments[index];
            await _store.UpsertAttachmentAsync(
                new Attachment(
                    Guid.NewGuid(),
                    storedMessage.Id,
                    providerAttachmentIds[index],
                    attachment.FileName,
                    attachment.ContentType,
                    attachment.Content.LongLength,
                    attachment.ContentId ?? string.Empty,
                    attachment.IsInline,
                    attachmentHashes[index]),
                cancellationToken).ConfigureAwait(false);
        }

        await _store.UpdateMessageAsync(
            storedMessage with { Ingest = IngestState.Complete, LastSeenUtc = DateTimeOffset.UtcNow },
            cancellationToken).ConfigureAwait(false);
        return new StoreOutcome(mimeAttachments.Count, null);
    }

    private sealed class FolderScan
    {
        internal int Stored { get; set; }

        internal int Updated { get; set; }

        internal int Attachments { get; set; }

        internal int CompletedPages { get; set; }

        internal int LastCompletedPage { get; set; } = -1;

        internal bool ReachedEnd { get; set; }

        internal bool HitPageLimit { get; set; }

        internal bool Paused { get; set; }

        internal bool Completed { get; set; } = true;

        internal TimeSpan? RetryAfter { get; set; }

        internal string? StopReason { get; set; }

        internal string? FailureKey { get; set; }

        internal FolderOutcome ToOutcome()
        {
            return new FolderOutcome(
                Stored,
                Updated,
                Attachments,
                Completed,
                StopReason,
                Paused,
                RetryAfter,
                FailureKey);
        }
    }

    private sealed class SyncFolderCursors
    {
        private readonly object _gate = new();
        private readonly Dictionary<(Guid AccountId, Guid FolderId), int> _nextPages = [];

        internal int NextPage(Guid accountId, Guid folderId)
        {
            lock (_gate)
            {
                return _nextPages.TryGetValue((accountId, folderId), out int page) && page > 0 ? page : 1;
            }
        }

        internal void SetNextPage(Guid accountId, Guid folderId, int page)
        {
            lock (_gate)
            {
                _nextPages[(accountId, folderId)] = page > 0 ? page : 1;
            }
        }
    }

    private readonly record struct FolderOutcome(int Stored, int Updated, int Attachments, bool Completed, string? StopReason, bool Paused = false, TimeSpan? RetryAfter = null, string? FailureKey = null);

    private readonly record struct StoreOutcome(int Attachments, string? Failure, bool Throttled = false, TimeSpan? RetryAfter = null, string? FailureKey = null);

    /// <summary>Names the cause of a failure so a repeat of the same cause stays quiet.</summary>
    /// <param name="exception">The failure.</param>
    /// <returns>The key of the cause, or null when the failure has no stable key.</returns>
    private static string? FailureKeyOf(Exception exception)
    {
        return exception is ProviderAuthenticationRequiredException ? SyncFailureKeys.NeedsOperator : null;
    }
}
