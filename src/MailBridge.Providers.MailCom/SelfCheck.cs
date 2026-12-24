using System.Globalization;
using System.Text;
using System.Text.Json;
using MailBridge.Browser;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Domain;

namespace MailBridge.Providers.MailCom;

/// <summary>
/// The in-project self check for the mail.com models, the request budget and the message list request body.
/// It runs without a browser, without a network and without credentials, and prints one line per assertion.
/// </summary>
public static class SelfCheck
{
    private const string RecordedFolderListJson = """
        {
          "folders": [
            {
              "folderIdentifier": "folder-inbox-1",
              "quota": {},
              "attribute": {
                "folderName": "INBOX",
                "folderFullname": "INBOX",
                "folderType": "INBOX",
                "flags": ["FIXED"],
                "systemFolder": true,
                "pop3Include": true,
                "virtual": false,
                "allowSubfolders": false
              },
              "folders": [
                {
                  "folderIdentifier": "folder-child-1",
                  "quota": {},
                  "attribute": {
                    "folderName": "Contracts",
                    "folderFullname": "INBOX/Contracts",
                    "folderType": "USER_DEFINED",
                    "flags": ["STERILE"],
                    "systemFolder": false,
                    "pop3Include": false,
                    "virtual": false,
                    "allowSubfolders": true
                  },
                  "folders": [],
                  "_links": {}
                }
              ],
              "_links": {}
            },
            {
              "folderIdentifier": "folder-sent-1",
              "quota": {},
              "attribute": {
                "folderName": "Sent",
                "folderFullname": "Sent",
                "folderType": "SENT",
                "flags": [],
                "systemFolder": true,
                "pop3Include": true,
                "virtual": false,
                "allowSubfolders": false
              },
              "folders": [],
              "_links": {}
            },
            {
              "virtualFolderIdentifier": "v-unread",
              "quota": { "usedBytes": 12, "unreadMessages": 1, "totalMessages": 2 },
              "attribute": {
                "folderName": "unread",
                "folderFullname": "unread",
                "folderType": "unread",
                "flags": [],
                "systemFolder": true,
                "pop3Include": false,
                "virtual": true,
                "allowSubfolders": false
              },
              "folders": [],
              "_links": {}
            }
          ],
          "_links": {}
        }
        """;

    private const string RecordedMailListJson = """
        {
          "mailListElements": [
            {
              "type": "mail",
              "rawData": {
                "attachments": {
                  "attachmentsURI": "https://webmail-cats-live.mail.com/mailbox/primary/mail/1797696969282336291/attachments",
                  "attachment": [
                    {
                      "identifier": "att-1",
                      "fileName": "report.txt",
                      "contentType": "text/plain",
                      "size": 1234,
                      "contentId": "<att-1@example.test>",
                      "inline": false
                    }
                  ]
                },
                "attribute": {
                  "delivered": true,
                  "flagged": true,
                  "folderIdentifier": "folder-inbox-1",
                  "folderType": "INBOX",
                  "folderURI": "/Folder/folder-inbox-1",
                  "forwarded": false,
                  "fullFolderName": "INBOX",
                  "hasCalendarRelatedPart": false,
                  "hasDisplayParts": true,
                  "hasDownloadableAttachments": true,
                  "hasHtmlDisplayPart": true,
                  "hasPgpPubkeyPart": false,
                  "internalDate": 1766200000000,
                  "mailIdentifier": "1797696969282336291",
                  "malwareState": "CLEAN",
                  "new": true,
                  "newsletter": false,
                  "oneClickNewsletterUnsubscription": false,
                  "properties": {},
                  "rawImapTags": []
                },
                "mailBodyURI": "https://mailcom.mailbody-ui.de/Mail/1797696969282336291/Body/html",
                "mailHeader": {
                  "bcc": [],
                  "cc": ["copy@example.test"],
                  "date": 1766200000123,
                  "dispositionNotificationTo": [],
                  "from": "Ada Lovelace <ada@example.test>",
                  "messageId": "<fixture-1797696969282336291@example.test>",
                  "messageType": "mail",
                  "priority": "3",
                  "replyTo": "ada@example.test",
                  "sensitivity": "normal",
                  "subject": "Synthetic fixture subject",
                  "to": ["grace@example.test", "linus@example.test"]
                },
                "mailURI": "https://webmail-cats-live.mail.com/mailbox/primary/mail/1797696969282336291",
                "removalUri": "https://webmail-cats-live.mail.com/mailbox/primary/mail/1797696969282336291",
                "security": {
                  "brandLogo": false,
                  "contentTrusted": true,
                  "isBlueTick": false,
                  "senderAuthenticated": true,
                  "senderTrusted": true,
                  "trustLabels": []
                }
              }
            }
          ],
          "mailsURI": "https://maillist.mail.com/Mailbox/Mail",
          "totalCount": 8091,
          "unreadCount": 1543
        }
        """;

    private const string RecordedMessageJson = """
        {
          "mailURI": "https://webmail-cats-live.mail.com/mailbox/primary/mail/1797696969282336292",
          "removalUri": "https://webmail-cats-live.mail.com/mailbox/primary/mail/1797696969282336292",
          "attribute": {
            "mailIdentifier": "1797696969282336292",
            "size": 4321,
            "hasDisplayParts": true,
            "hasHtmlDisplayPart": true,
            "hasDownloadableAttachments": true,
            "hasCalendarRelatedPart": false,
            "hasPgpPubkeyPart": false,
            "resent": false,
            "folderURI": "/Folder/folder-inbox-1",
            "folderIdentifier": "folder-inbox-1",
            "fullFolderName": "INBOX",
            "folderType": "INBOX",
            "rootFolderType": "INBOX",
            "internalDate": 1766300000000,
            "malwareState": "CLEAN",
            "reported": false,
            "flagged": true,
            "new": false
          },
          "mailHeader": {
            "messageType": "mail",
            "from": "Grace Hopper <grace@example.test>",
            "replyTo": "grace@example.test",
            "messageId": "<fixture-1797696969282336292@example.test>",
            "cc": ["cc1@example.test", "cc2@example.test"],
            "bcc": ["bcc1@example.test"],
            "to": ["ada@example.test"],
            "subject": "Synthetic single message fixture",
            "date": 1766300000456,
            "priority": "3",
            "sensitivity": "normal",
            "dispositionNotificationTo": ["disposition@example.test"]
          },
          "mailClientMeta": {},
          "mailBodyURI": "https://mailcom.mailbody-ui.de/Mail/1797696969282336292/Body/html",
          "attachments": {
            "attachmentsURI": "https://webmail-cats-live.mail.com/mailbox/primary/mail/1797696969282336292/attachments",
            "attachment": []
          },
          "security": {
            "trustLabels": ["authenticated"],
            "isBlueTick": false,
            "senderAuthenticated": true,
            "senderTrusted": true,
            "contentTrusted": true,
            "brandLogo": false
          }
        }
        """;

    /// <summary>Runs every self check assertion and prints one line per assertion.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>Zero when every assertion passed, one otherwise.</returns>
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

        try
        {
            RunFolderModelChecks(Check);
            RunMailListModelChecks(Check);
            RunMessageModelChecks(Check);
            RunHeaderConverterCheck(Check);
            RunRequestShapeChecks(Check);
            RunListUrlChecks(Check);
            RunLoginStateChecks(Check);
            await RunRequestBudgetChecksAsync(Check, cancellationToken).ConfigureAwait(false);
            await RunTransportFactoryCheckAsync(Check).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The self check must turn an unexpected failure into a failed assertion rather than crashing without a report.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Check("selftest.completed", false, "Unexpected failure: " + ex.GetType().Name + ": " + ex.Message);
        }

        Console.Out.WriteLine();
        Console.Out.WriteLine(
            "SELF CHECK RESULT: " + (failed == 0 ? "PASS" : "FAIL") + " ("
            + passed.ToString(CultureInfo.InvariantCulture) + " passed, "
            + failed.ToString(CultureInfo.InvariantCulture) + " failed)");
        Console.Out.Flush();
        return failed == 0 ? 0 : 1;
    }

    private static void RunFolderModelChecks(Action<string, bool, string> check)
    {
        MailComFolderListResponse? response = MailComJson.Deserialize<MailComFolderListResponse>(RecordedFolderListJson);
        bool bound = response is not null
            && response.Folders is not null
            && response.Folders.Count == 3
            && response.Folders[0].FolderIdentifier == "folder-inbox-1"
            && response.Folders[0].Quota is not null
            && response.Folders[0].Attribute is not null
            && response.Folders[0].Attribute!.FolderName == "INBOX"
            && response.Folders[0].Attribute!.FolderType == "INBOX"
            && response.Folders[0].Attribute!.SystemFolder
            && response.Folders[0].Attribute!.Pop3Include
            && !response.Folders[0].Attribute!.Virtual
            && response.Folders[0].Attribute!.Flags is ["FIXED"]
            && response.Folders[0].Folders is not null
            && response.Folders[0].Folders!.Count == 1
            && response.Folders[0].Folders![0].Attribute is not null
            && response.Folders[0].Folders![0].Attribute!.FolderFullname == "INBOX/Contracts"
            && response.Folders[0].Folders![0].Attribute!.Flags is ["STERILE"]
            && response.Folders[1].Attribute is not null
            && response.Folders[1].Attribute!.FolderType == "SENT"
            && response.Folders[2].FolderIdentifier is null
            && response.Folders[2].VirtualFolderIdentifier == "v-unread"
            && response.Folders[2].Attribute is not null
            && response.Folders[2].Attribute!.Virtual;
        check(
            "models.folder-list.binding",
            bound,
            bound
                ? "recorded folder list binds folderIdentifier, virtualFolderIdentifier, quota, attribute fields, flags and nested child folders"
                : "recorded folder list did not bind as expected");

        IReadOnlyList<ProviderFolder>? folders = response is null ? null : ProviderModelMapper.ToFolders(response);
        bool mapped = folders is not null
            && folders.Count == 4
            && folders[0].Name == "INBOX"
            && folders[0].Type == "INBOX"
            && folders[0].SystemFolder
            && folders[0].Pop3Include
            && folders[1].Name == "Contracts"
            && folders[1].FullName == "INBOX/Contracts"
            && folders[1].Type == "USER_DEFINED"
            && folders[1].Flags is ["STERILE"]
            && folders[2].Name == "Sent"
            && folders[2].Type == "SENT"
            && folders[3].ProviderFolderId == "v-unread"
            && folders[3].Virtual
            && folders[3].UnreadMessages == 1
            && folders[3].TotalMessages == 2;
        check(
            "models.folder-list.mapping",
            mapped,
            mapped
                ? "nested folders flatten to four ProviderFolder records in parent before child order, and a virtual folder maps by its virtualFolderIdentifier with its quota"
                : "folder list did not map to the expected ProviderFolder records");
    }

    private static void RunMailListModelChecks(Action<string, bool, string> check)
    {
        MailComMailListResponse? response = MailComJson.Deserialize<MailComMailListResponse>(RecordedMailListJson);
        MailComMailData? data = response?.MailListElements is { Count: 1 } ? response.MailListElements[0].RawData : null;
        bool listBound = response is not null
            && response.TotalCount == 8091
            && response.UnreadCount == 1543
            && response.MailListElements is not null
            && response.MailListElements.Count == 1
            && response.MailListElements[0].Type == "mail"
            && response.MailsUri == "https://maillist.mail.com/Mailbox/Mail";
        check(
            "models.mail-list.binding",
            listBound,
            listBound
                ? "recorded message list binds mailListElements, totalCount 8091 and unreadCount 1543"
                : "recorded message list did not bind as expected");

        bool headersBound = data is not null
            && data.Attribute is not null
            && data.Attribute.MailIdentifier == "1797696969282336291"
            && data.Attribute.InternalDate == 1766200000000
            && data.Attribute.New == true
            && data.Attribute.Flagged == true
            && data.Attribute.HasHtmlDisplayPart == true
            && data.Attribute.HasDownloadableAttachments == true
            && data.MailHeader is not null
            && data.MailHeader.Date == 1766200000123
            && data.MailHeader.From == "Ada Lovelace <ada@example.test>"
            && data.MailHeader.MessageId == "<fixture-1797696969282336291@example.test>"
            && data.MailHeader.Subject == "Synthetic fixture subject"
            && data.MailHeader.To is ["grace@example.test", "linus@example.test"]
            && data.MailHeader.Cc is ["copy@example.test"]
            && data.MailHeader.Bcc is not null
            && data.MailHeader.Bcc!.Count == 0
            && data.MailHeader.DispositionNotificationTo is not null
            && data.MailHeader.DispositionNotificationTo!.Count == 0
            && data.Security is not null
            && data.Security.SenderAuthenticated == true
            && data.Security.SenderTrusted == true
            && data.Security.ContentTrusted == true
            && data.Security.IsBlueTick == false;
        check(
            "models.mail-list.headers-and-dates",
            headersBound,
            headersBound
                ? "rawData binds array valued to, cc and bcc headers, epoch millisecond date and internalDate, and the security verdicts"
                : "rawData headers or dates did not bind as expected");

        ProviderMessage? message = data is null ? null : ProviderModelMapper.ToMessage(data, "folder-inbox-1");
        bool mapped = message is not null
            && message.ProviderMessageId == "1797696969282336291"
            && message.ProviderFolderId == "folder-inbox-1"
            && message.Subject == "Synthetic fixture subject"
            && message.From == "Ada Lovelace <ada@example.test>"
            && message.To is ["grace@example.test", "linus@example.test"]
            && message.Cc is ["copy@example.test"]
            && message.Bcc.Count == 0
            && message.MessageIdHeader == "<fixture-1797696969282336291@example.test>"
            && message.DateUtc == DateTimeOffset.FromUnixTimeMilliseconds(1766200000123)
            && message.InternalDateUtc == DateTimeOffset.FromUnixTimeMilliseconds(1766200000000)
            && !message.IsRead
            && message.IsFlagged
            && message.HasHtmlBody
            && message.HasAttachments
            && message.SenderAuthenticated
            && message.SenderTrusted
            && message.ContentTrusted
            && message.Attachments.Count == 1
            && message.Attachments[0].ProviderAttachmentId == "att-1"
            && message.Attachments[0].FileName == "report.txt"
            && message.Attachments[0].ContentType == "text/plain"
            && message.Attachments[0].SizeBytes == 1234
            && message.Attachments[0].ContentId == "<att-1@example.test>"
            && !message.Attachments[0].IsInline;
        check(
            "models.mail-list.mapping",
            mapped,
            mapped
                ? "message list element maps to ProviderMessage with epoch millisecond dates, unread state and attachment metadata"
                : "message list element did not map to the expected ProviderMessage");
    }

    private static void RunMessageModelChecks(Action<string, bool, string> check)
    {
        MailComMailData? data = MailComJson.Deserialize<MailComMailData>(RecordedMessageJson);
        bool headerBound = data is not null
            && data.Attribute is not null
            && data.Attribute.MailIdentifier == "1797696969282336292"
            && data.Attribute.Size == 4321
            && data.Attribute.InternalDate == 1766300000000
            && data.Attribute.FolderIdentifier == "folder-inbox-1"
            && data.Attribute.HasDisplayParts == true
            && data.Attribute.HasHtmlDisplayPart == true
            && data.Attribute.Resent == false
            && data.Attribute.Reported == false
            && data.MailHeader is not null
            && data.MailHeader.Date == 1766300000456
            && data.MailHeader.To is ["ada@example.test"]
            && data.MailHeader.Cc is ["cc1@example.test", "cc2@example.test"]
            && data.MailHeader.Bcc is ["bcc1@example.test"]
            && data.MailHeader.DispositionNotificationTo is ["disposition@example.test"]
            && data.MailHeader.ReplyTo == "grace@example.test"
            && data.MailBodyUri == "https://mailcom.mailbody-ui.de/Mail/1797696969282336292/Body/html"
            && data.Attachments is not null
            && data.Attachments.AttachmentsUri == "https://webmail-cats-live.mail.com/mailbox/primary/mail/1797696969282336292/attachments"
            && data.Security is not null
            && data.Security.TrustLabels is ["authenticated"];
        check(
            "models.message.binding",
            headerBound,
            headerBound
                ? "recorded mailheader response binds attribute, array valued to, cc, bcc and dispositionNotificationTo headers, and epoch millisecond date and internalDate"
                : "recorded mailheader response did not bind as expected");

        ProviderMessage? message = data is null ? null : ProviderModelMapper.ToMessage(data, "folder-inbox-1");
        bool mapped = message is not null
            && message.ProviderMessageId == "1797696969282336292"
            && message.SizeBytes == 4321
            && message.DateUtc == DateTimeOffset.FromUnixTimeMilliseconds(1766300000456)
            && message.InternalDateUtc == DateTimeOffset.FromUnixTimeMilliseconds(1766300000000)
            && message.To is ["ada@example.test"]
            && message.Cc is ["cc1@example.test", "cc2@example.test"]
            && message.Bcc is ["bcc1@example.test"]
            && message.ReplyTo == "grace@example.test"
            && message.IsRead
            && message.IsFlagged
            && message.HasHtmlBody
            && message.HasAttachments
            && message.SenderAuthenticated
            && message.SenderTrusted
            && message.ContentTrusted;
        check(
            "models.message.mapping",
            mapped,
            mapped
                ? "mailheader response maps to ProviderMessage with epoch millisecond dates, read state from new=false and the array valued headers"
                : "mailheader response did not map to the expected ProviderMessage");
    }

    private static void RunHeaderConverterCheck(Action<string, bool, string> check)
    {
        MailComMailHeader? header = MailComJson.Deserialize<MailComMailHeader>(
            "{\"to\":\"solo@example.test\",\"cc\":null,\"bcc\":\"\"}");
        bool ok = header is not null
            && header.To is ["solo@example.test"]
            && header.Cc is not null
            && header.Cc!.Count == 0
            && header.Bcc is not null
            && header.Bcc!.Count == 0;
        check(
            "models.headers.string-or-array",
            ok,
            ok
                ? "string, null and empty header values normalize to string lists"
                : "string or null header values did not normalize as expected");
    }

    private static void RunRequestShapeChecks(Action<string, bool, string> check)
    {
        MailComMailListRequest request = MailComMailListRequestBuilder.CreateSidebar(0, 0);
        string json = MailComJson.Serialize(request);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        List<string> topLevel = [];
        foreach (JsonProperty property in root.EnumerateObject())
        {
            topLevel.Add(property.Name);
        }

        topLevel.Sort(StringComparer.Ordinal);
        bool topLevelOk = topLevel.SequenceEqual(
            ["adBlocker", "aditionContext", "deviceContext", "mailboxContext", "userContext"]);
        check(
            "request.body.top-level-shape",
            topLevelOk,
            topLevelOk
                ? "message list request body has the five observed top-level properties: " + string.Join(", ", topLevel)
                : "unexpected top-level properties: " + string.Join(", ", topLevel));

        JsonElement adition = root.GetProperty("aditionContext");
        JsonElement device = root.GetProperty("deviceContext");
        JsonElement mailbox = root.GetProperty("mailboxContext");
        JsonElement user = root.GetProperty("userContext");
        bool valuesOk = adition.GetProperty("brand").GetString() == "mailcom"
            && adition.GetProperty("category").GetString() == "mail"
            && adition.GetProperty("section").GetString() == "3c/folder"
            && adition.GetProperty("tagid").GetString() == "inline"
            && adition.GetProperty("layoutclass").GetString() == "b"
            && device.GetProperty("app").GetProperty("name").GetString() == "browser"
            && device.GetProperty("deviceclass").GetString() == "desktop"
            && root.GetProperty("adBlocker").ValueKind == JsonValueKind.False
            && mailbox.GetProperty("currentPage").GetInt32() == 0
            && mailbox.GetProperty("visibleMessages").GetInt32() == 0
            && user.ValueKind == JsonValueKind.Object
            && !user.EnumerateObject().Any();
        check(
            "request.body.observed-values",
            valuesOk,
            valuesOk
                ? "aditionContext values, deviceContext.app.name, adBlocker, mailboxContext and userContext match the observed shape"
                : "message list request body values do not match the observed shape");

        MailComMailListRequest pageTwo = MailComMailListRequestBuilder.CreateSidebar(2, 10);
        using JsonDocument pageDocument = JsonDocument.Parse(MailComJson.Serialize(pageTwo));
        JsonElement pageMailbox = pageDocument.RootElement.GetProperty("mailboxContext");
        bool pageOk = pageMailbox.GetProperty("currentPage").GetInt32() == 2
            && pageMailbox.GetProperty("visibleMessages").GetInt32() == 10;
        check(
            "request.body.page-parameter",
            pageOk,
            pageOk
                ? "request builder sets mailboxContext.currentPage and visibleMessages"
                : "request builder did not set mailboxContext values");
    }

    private static async Task RunRequestBudgetChecksAsync(Action<string, bool, string> check, CancellationToken cancellationToken)
    {
        using (RequestBudget budget = new(new SynchronizationOptions
        {
            MaxRequestsPerMinute = 2,
            MinRequestDelayMilliseconds = 0,
            MaxRequestDelayMilliseconds = 0,
            MaxBackfillRequestsPerHour = 100,
            MaxConsecutiveFailures = 3,
        }))
        {
            RequestBudgetDecision first = await budget.TryAcquireAsync(RequestKind.SteadyState, cancellationToken).ConfigureAwait(false);
            RequestBudgetDecision second = await budget.TryAcquireAsync(RequestKind.SteadyState, cancellationToken).ConfigureAwait(false);
            RequestBudgetDecision third = await budget.TryAcquireAsync(RequestKind.SteadyState, cancellationToken).ConfigureAwait(false);
            bool ok = first.Allowed
                && second.Allowed
                && !third.Allowed
                && third.Reason is not null
                && third.Reason.Contains("per minute", StringComparison.Ordinal)
                && third.RetryAfter is not null;
            check(
                "budget.per-minute-allowance",
                ok,
                "first two requests allowed and the third refused with reason '" + (third.Reason ?? "(none)") + "'");
        }

        using (RequestBudget budget = new(new SynchronizationOptions
        {
            MaxRequestsPerMinute = 10,
            MinRequestDelayMilliseconds = 0,
            MaxRequestDelayMilliseconds = 0,
            MaxBackfillRequestsPerHour = 2,
            MaxConsecutiveFailures = 3,
        }))
        {
            RequestBudgetDecision backfillOne = await budget.TryAcquireAsync(RequestKind.Backfill, cancellationToken).ConfigureAwait(false);
            RequestBudgetDecision backfillTwo = await budget.TryAcquireAsync(RequestKind.Backfill, cancellationToken).ConfigureAwait(false);
            RequestBudgetDecision backfillThree = await budget.TryAcquireAsync(RequestKind.Backfill, cancellationToken).ConfigureAwait(false);
            RequestBudgetDecision steady = await budget.TryAcquireAsync(RequestKind.SteadyState, cancellationToken).ConfigureAwait(false);
            bool ok = backfillOne.Allowed
                && backfillTwo.Allowed
                && !backfillThree.Allowed
                && backfillThree.Reason is not null
                && backfillThree.Reason.Contains("backfill", StringComparison.OrdinalIgnoreCase)
                && backfillThree.Reason.Contains("hourly", StringComparison.OrdinalIgnoreCase)
                && steady.Allowed;
            check(
                "budget.backfill-hourly-allowance",
                ok,
                "third backfill request refused with reason '" + (backfillThree.Reason ?? "(none)") + "' while a steady state request remains allowed");
        }

        using (RequestBudget budget = new(new SynchronizationOptions
        {
            MaxRequestsPerMinute = 10,
            MinRequestDelayMilliseconds = 0,
            MaxRequestDelayMilliseconds = 0,
            MaxBackfillRequestsPerHour = 10,
            MaxConsecutiveFailures = 3,
        }))
        {
            budget.RecordFailure("HTTP 503 from list messages");
            budget.RecordFailure("HTTP 503 from list messages");
            bool stillRunning = !budget.IsStopped && budget.ConsecutiveFailures == 2;
            budget.RecordFailure("HTTP 503 from list messages");
            bool stopped = budget.IsStopped && budget.ConsecutiveFailures == 3;
            RequestBudgetDecision afterStop = await budget.TryAcquireAsync(RequestKind.SteadyState, cancellationToken).ConfigureAwait(false);
            bool refused = !afterStop.Allowed
                && afterStop.Reason is not null
                && afterStop.Reason.Contains("consecutive failures", StringComparison.Ordinal);
            check(
                "budget.consecutive-failures-stop",
                stillRunning && stopped && refused,
                "two failures leave the account running, the third stops it, and the next request is refused with reason '"
                + (afterStop.Reason ?? "(none)") + "'");

            budget.Reset("operator resumed after checking the provider");
            RequestBudgetDecision afterReset = await budget.TryAcquireAsync(RequestKind.SteadyState, cancellationToken).ConfigureAwait(false);
            bool resumed = !budget.IsStopped && budget.ConsecutiveFailures == 0 && afterReset.Allowed;
            check(
                "budget.reset-resumes",
                resumed,
                "operator reset clears the failure counter and the stop state without clearing the rolling request windows");
        }
    }

    private static async Task RunTransportFactoryCheckAsync(Action<string, bool, string> check)
    {
        Account account = new(
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            "Synthetic mail.com account",
            "synthetic@example.test",
            MailComProviderFactory.ProviderId,
            true,
            false,
            DateTimeOffset.UtcNow,
            null,
            null,
            null,
            0);

        MailComTransportFactory factory = new();
        IProviderTransport first = factory.Create(account);
        IProviderTransport second = factory.Create(account);
        bool ok = factory.ProviderId == "mailcom"
            && first.TransportId == "mailcom-web"
            && ReferenceEquals(first, second);
        await factory.DisposeAsync().ConfigureAwait(false);

        check(
            "factory.transport-creation",
            ok,
            ok
                ? "MailComTransportFactory has the mailcom provider id and returns the same mailcom-web transport for repeated Create calls for one account"
                : "MailComTransportFactory did not return the expected transport");
    }

    private static void RunListUrlChecks(Action<string, bool, string> check)
    {
        // A list request the application made while the Sent folder was open. The folder lives in the
        // path as a base64 condition.
        const string sentId = "1367497204113290862";
        const string draftsId = "1367497204127397708";
        const string userFolderId = "1400093318048751518";
        string sentCondition = Convert.ToBase64String(Encoding.UTF8.GetBytes("condition=mail.folder.id.in:" + sentId)).TrimEnd('=');
        string draftsCondition = Convert.ToBase64String(Encoding.UTF8.GetBytes("condition=mail.folder.id.in:" + draftsId)).TrimEnd('=');
        BrowserObservedRequest observed = new(
            0,
            "POST",
            "https://maillist.mail.com/Mailbox/Mails/" + sentCondition + "?offset=0&amount=50",
            [],
            "application/json",
            "{\"aditionContext\":{\"section\":\"3c/folder\",\"tagid\":\"inline\"}}",
            DateTimeOffset.UtcNow);
        MailComProviderTransport.ListRequestTemplate template = MailComProviderTransport.ListRequestTemplate
            .FromObserved(observed, draftsId, isFallback: false);

        string draftsUrl = template.BuildUrl(0, draftsId, conditionPath: true);
        bool conditionPathOk = draftsUrl.StartsWith(
                "https://maillist.mail.com/Mailbox/Mails/" + draftsCondition + "?",
                StringComparison.Ordinal)
            && !draftsUrl.Contains(sentCondition, StringComparison.Ordinal)
            && draftsUrl.Contains("folderTypeOrId=" + draftsId, StringComparison.Ordinal);
        check(
            "list.url.folder-condition-path",
            conditionPathOk,
            conditionPathOk
                ? "a request observed on Sent is rebuilt for Drafts with the Drafts condition in the path"
                : "the condition path still names the observed folder: " + draftsUrl);

        string userFolderUrl = template.BuildUrl(0, userFolderId, conditionPath: false);
        bool queryPathOk = userFolderUrl.StartsWith("https://maillist.mail.com/Mailbox/Mail?", StringComparison.Ordinal)
            && userFolderUrl.Contains("folderTypeOrId=" + userFolderId, StringComparison.Ordinal);
        check(
            "list.url.folder-query-path",
            queryPathOk,
            queryPathOk
                ? "a request observed on Sent is rebuilt for a user folder on the plain path with the folder in the query"
                : "the plain path or the folder key is wrong: " + userFolderUrl);

        string pageThree = template.BuildUrl(2, draftsId, conditionPath: true);
        bool pagingOk = pageThree.Contains("offset=100&", StringComparison.Ordinal)
            && draftsUrl.Contains("offset=0&", StringComparison.Ordinal);
        check(
            "list.url.page-offset",
            pagingOk,
            pagingOk
                ? "the offset follows the page number for a condition path request"
                : "the offset does not follow the page number: " + pageThree);
    }

    private static void RunLoginStateChecks(Action<string, bool, string> check)
    {
        LoginStateMachine machine = new();
        bool firstAttempt = machine.TryBeginAuthentication(operatorInitiated: false, "Automatic session establishment started.");
        machine.MarkAuthenticated("The mailbox session is established.");
        machine.MarkSessionExpired("The provider session ended.");
        string expiredReason = machine.Reason ?? string.Empty;

        // A provider-expired session allows one automatic re-authentication attempt.
        bool secondAttempt = machine.TryBeginAuthentication(operatorInitiated: false, "Automatic session establishment started.");

        check(
            "login.expiry-allows-recovery",
            firstAttempt && secondAttempt && machine.State == LoginState.Authenticating,
            machine.State == LoginState.Authenticating
                ? "the next scheduled pass may retry authentication after the provider session expired"
                : "the expired session did not allow an automatic recovery attempt");
        check(
            "login.recovery-failure-needs-operator",
            machine.MarkFailed("The automatic recovery login failed.")
                && machine.State == LoginState.NeedsOperator
                && expiredReason.Contains("provider session ended", StringComparison.OrdinalIgnoreCase),
            machine.State == LoginState.NeedsOperator
                ? "a failed recovery attempt requires the operator"
                : "a failed recovery attempt did not move to the operator-required state");
    }
}
