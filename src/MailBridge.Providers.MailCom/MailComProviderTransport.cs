using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MailBridge.Browser;
using MailBridge.Core.Abstractions;
using MailBridge.Core.Configuration;
using MailBridge.Core.Logging;
using MimeKit;

namespace MailBridge.Providers.MailCom;

/// <summary>
/// The mail.com web transport. It is an HTTP JSON client against the provider's own API with a bearer token
/// obtained by the application in a browser session, per ADR-0013. Folders, messages, bodies, attachments
/// and state changes are fetched over HTTP; the browser session is only consulted to observe the
/// application's own message list request for a folder and to drive the compose panel for submission.
/// <para>
/// Reading a body uses the body endpoint directly and never calls the collector trigger, so a backfill
/// does not mark messages read on the provider.
/// </para>
/// </summary>
public sealed class MailComProviderTransport : IProviderTransport, IDisposable
{
    /// <summary>The stable identifier of this transport.</summary>
    public const string TransportIdValue = "mailcom-web";

    private const string FoldersUrl = "https://webmail-cats-live.mail.com/mailbox/primary/folders";
    private const string MailListUrl = "https://maillist.mail.com/Mailbox/Mail";
    private const string MailHeaderBaseUrl = "https://webmail-cats-live.mail.com/mailbox/primary/mailheader/";
    private const string MailBodyBaseUrl = "https://mailcom.mailbody-ui.de/Mail/";
    private const string AttachmentDownloadBase = "https://attachment-download.mail.com";
    private const string MailBatchUpdateUrl = "https://webmail-cats-live.mail.com/mailbox/primary/MailBatchUpdate";
    private const string WebmailerOrigin = "https://webmailer.mail.com";
    private const string WebmailerReferer = "https://webmailer.mail.com/";
    private const string SidebarUiApp = "mailcom.webmailer.mail-sidebar/5.3.9";
    private const string MailListUiApp = "mailcom.webmailer.mail-list/8.10.3";
    private const string MailDetailUiApp = "mailcom.maildetail";
    private const string AttachmentUiApp = "mailcom.webmailer.mail-detail/8.15.2";
    private const string FoldersAccept = "application/vnd.ui.trinity.folders-v4+json; charset=utf-8";
    private const string MailListAccept = "application/vnd.1and1.mms.unified-maillist-v1+json; charset=utf-8";
    private const string MailListContentType = "application/vnd.1and1.mms.inboxadrequest-v1+json; charset=utf-8";
    private const string MessageAccept = "application/vnd.ui.trinity.message+json; charset=utf-8; client-meta=mail-drop;";
    private const string BodyAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
    private const string ScopeMailboxRead = "mail_mailbox_r";
    private const string ScopeAttachmentRead = "mail_attachment_r";
    private const string ScopeMailboxWrite = "mail_mailbox_w";
    private const int PageSize = 50;

    private static readonly TimeSpan _tokenWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _templateObservationTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan _sidebarObservationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _fallbackRetryInterval = TimeSpan.FromMinutes(10);

    private static readonly string[] _folderClickSelectors =
    [
        "button.nav-menu-item",
        "button.nav-main-item",
        "[role=\"treeitem\"]",
        "[role=\"menuitem\"]",
        "[role=\"button\"]",
        "button",
        "a[href]",
        "[class*=\"folder\" i]",
    ];

    private readonly BrowserSessionFactory _browserSessions;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly TimeProvider _timeProvider;
    private readonly RequestBudget _budget;
    private readonly ConcurrentDictionary<Guid, AccountState> _accounts = new();
    private readonly ConcurrentDictionary<Guid, string> _addresses = new();
    private readonly ConcurrentDictionary<string, string> _tokenScopes = new(StringComparer.Ordinal);
    private volatile string? _userAgent;
    private bool _disposed;

    /// <summary>Initializes a new mail.com web transport.</summary>
    /// <param name="options">The application options; the synchronisation section configures the request budget.</param>
    /// <param name="browserSessions">The browser session factory that owns the per-account sessions.</param>
    /// <param name="httpClient">An optional HTTP client. When omitted, the transport creates and owns one.</param>
    public MailComProviderTransport(MailBridgeOptions options, BrowserSessionFactory browserSessions, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(browserSessions);
        _browserSessions = browserSessions;
        _budget = new RequestBudget(options.Synchronization);
        _timeProvider = TimeProvider.System;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>Gets the request budget shared by every request the transport makes.</summary>
    public RequestBudget Budget => _budget;

    /// <inheritdoc />
    public string TransportId => TransportIdValue;

    /// <summary>Registers the mail.com address used to fill the login form for an account.</summary>
    /// <param name="accountId">The account identifier.</param>
    /// <param name="emailAddress">The account's mail.com address.</param>
    public void RegisterAccount(Guid accountId, string emailAddress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(emailAddress);
        _addresses[accountId] = emailAddress.Trim();
    }

    /// <inheritdoc />
    public Task<bool> IsAvailableAsync(Guid accountId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_browserSessions.IsEnabled);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProviderFolder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return await FetchFoldersAsync(accountId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ProviderMessagePage> ListMessagesAsync(
        Guid accountId,
        string providerFolderId,
        string? continuationToken,
        int limit,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerFolderId);
        int page = ParsePageToken(continuationToken);
        if (limit != PageSize)
        {
            MailBridgeLog.Debug(
                "MailCom",
                "The mail.com message list uses a fixed provider page size; returning the provider page.",
                new Dictionary<string, object?>
                {
                    ["requestedLimit"] = limit,
                    ["providerPageSize"] = PageSize,
                });
        }

        AccountState listState = GetAccountState(accountId);
        (string folderKey, bool conditionPath, bool virtualFolder) = ResolveFolderRequest(providerFolderId, listState);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ListRequestTemplate template = await ResolveListTemplateAsync(accountId, providerFolderId, cancellationToken).ConfigureAwait(false);
            string token = await GetTokenAsync(accountId, ScopeMailboxRead, cancellationToken).ConfigureAwait(false);
            string bodyText = template.BuildBody(page);
            string requestUrl = template.BuildUrl(page, folderKey, conditionPath);
            using HttpRequestMessage request = template.CreateRequest(token, bodyText, requestUrl);
            using HttpResponseMessage response = await SendWithBudgetAsync(
                accountId,
                request,
                RequestKind.SteadyState,
                "list messages",
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                ThrowForUnexpectedStatus(response, "list messages");
            }

            byte[] body = await ReadBodyBytesAsync(response, "list messages", cancellationToken).ConfigureAwait(false);
            ProviderMessagePage listed = ParseModel<MailComMailListResponse, ProviderMessagePage>(
                body,
                "list messages",
                model => BuildMessagePage(model, providerFolderId, page));

            // Every message the provider lists carries the folder it lives in. A page that names a
            // different folder must never be stored under this one, so the cached request shape is
            // dropped and the page is requested again once.
            string? foreignFolder = virtualFolder ? null : FirstForeignFolder(listed, providerFolderId);
            if (foreignFolder is null)
            {
                return listed;
            }

            listState.FolderTemplates.TryRemove(providerFolderId, out _);
            MailBridgeLog.Warn(
                "MailCom",
                "The provider listed folder " + foreignFolder + " when folder " + providerFolderId
                + " was requested; discarding the cached request shape and asking again.",
                new Dictionary<string, object?>
                {
                    ["folderId"] = providerFolderId,
                    ["listedFolderId"] = foreignFolder,
                });
        }

        throw new MailComTemporaryException(
            "The mail.com API listed messages of another folder for folder " + providerFolderId + ".");
    }

    /// <summary>Works out how the provider's message list request addresses a folder.</summary>
    /// <param name="providerFolderId">The folder to list.</param>
    /// <param name="state">The account state with the folder catalogue.</param>
    /// <returns>
    /// The folder key for the query, whether the system folder path condition is used, and whether the
    /// folder is a virtual view, whose messages carry the identifier of the folder they really live in.
    /// </returns>
    private static (string FolderKey, bool ConditionPath, bool VirtualFolder) ResolveFolderRequest(string providerFolderId, AccountState state)
    {
        string folderKey = providerFolderId;
        bool conditionPath = false;
        bool virtualFolder = false;
        if (state.FolderCatalog.TryGetValue(providerFolderId, out ProviderFolder? catalogFolder))
        {
            virtualFolder = catalogFolder.Virtual;
            if (string.Equals(catalogFolder.Type, "INBOX", StringComparison.OrdinalIgnoreCase))
            {
                folderKey = "INBOX";
            }
            else if (catalogFolder.Virtual && !string.IsNullOrWhiteSpace(catalogFolder.Type))
            {
                folderKey = catalogFolder.Type;
            }
            else if (!string.Equals(catalogFolder.Type, "USER_DEFINED", StringComparison.OrdinalIgnoreCase))
            {
                // The provider selects its other system folders, such as Sent and Drafts, with a
                // condition on the folder identifier in the request path rather than a query key.
                conditionPath = true;
            }
        }

        return (folderKey, conditionPath, virtualFolder);
    }

    /// <summary>Finds the first message that names a folder other than the requested one.</summary>
    /// <param name="page">The listed page.</param>
    /// <param name="providerFolderId">The folder that was requested.</param>
    /// <returns>The other folder identifier, or null when every message is from the requested folder.</returns>
    private static string? FirstForeignFolder(ProviderMessagePage page, string providerFolderId)
    {
        foreach (ProviderMessage message in page.Messages)
        {
            if (!string.IsNullOrEmpty(message.ProviderFolderId)
                && !string.Equals(message.ProviderFolderId, providerFolderId, StringComparison.Ordinal))
            {
                return message.ProviderFolderId;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<ProviderMessage?> GetMessageAsync(
        Guid accountId,
        string providerFolderId,
        string providerMessageId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerMessageId);
        string token = await GetTokenAsync(accountId, ScopeMailboxRead, cancellationToken).ConfigureAwait(false);
        string url = MailHeaderBaseUrl + Uri.EscapeDataString(providerMessageId) + "?absoluteURI=false&no_cache=" + NoCacheToken();
        using HttpRequestMessage request = CreateApiRequest(HttpMethod.Get, url, token, MessageAccept, MailDetailUiApp);
        using HttpResponseMessage response = await SendWithBudgetAsync(
            accountId,
            request,
            RequestKind.SteadyState,
            "get message",
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            ThrowForUnexpectedStatus(response, "get message");
        }

        byte[] body = await ReadBodyBytesAsync(response, "get message", cancellationToken).ConfigureAwait(false);
        MailComMailData data = ParseModel<MailComMailData, MailComMailData>(body, "get message", static model => model);
        if (data.Attachments is not null)
        {
            GetAccountState(accountId).AttachmentCatalog[providerMessageId] = new CachedAttachments(data.Attachments, _timeProvider.GetUtcNow());
        }

        return ProviderModelMapper.ToMessage(data, providerFolderId);
    }

    /// <inheritdoc />
    public async Task<ProviderBody?> GetBodyAsync(Guid accountId, string providerMessageId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerMessageId);
        string token = await GetTokenAsync(accountId, ScopeMailboxRead, cancellationToken).ConfigureAwait(false);
        string url = MailBodyBaseUrl + Uri.EscapeDataString(providerMessageId) + "/Body/html?target_origin="
            + Uri.EscapeDataString(WebmailerOrigin) + "&no_cache=" + NoCacheToken();
        using HttpRequestMessage request = new(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Accept", BodyAccept);
        request.Headers.TryAddWithoutValidation("Origin", WebmailerOrigin);
        request.Headers.TryAddWithoutValidation("Referer", WebmailerReferer);
        request.Headers.TryAddWithoutValidation("Cache-Control", "max-age=0");
        request.Headers.TryAddWithoutValidation("X-Request-Id", Guid.NewGuid().ToString());

        // The body request is a form post whose only field is access_token, passed in the body rather than
        // in an Authorization header, as observed.
        ByteArrayContent content = new(Encoding.UTF8.GetBytes("access_token=" + Uri.EscapeDataString(token)));
        content.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded");
        request.Content = content;

        using HttpResponseMessage response = await SendWithBudgetAsync(
            accountId,
            request,
            RequestKind.Backfill,
            "get message body",
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            ThrowForUnexpectedStatus(response, "get message body");
        }

        byte[] body = await ReadBodyBytesAsync(response, "get message body", cancellationToken).ConfigureAwait(false);

        // Reading the body through its own endpoint does not call the collector trigger, so the message's
        // read state on the provider is left alone. The collector trigger is only used by the explicit
        // state change methods.
        string html = Encoding.UTF8.GetString(body);
        return new ProviderBody(html, null);
    }

    /// <inheritdoc />
    public async Task<ProviderAttachmentData?> GetAttachmentAsync(
        Guid accountId,
        string providerMessageId,
        string providerAttachmentId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerAttachmentId);

        AccountState state = GetAccountState(accountId);
        MailComAttachments? attachments = null;
        if (state.AttachmentCatalog.TryGetValue(providerMessageId, out CachedAttachments? cachedAttachments)
            && _timeProvider.GetUtcNow() - cachedAttachments.ObservedAtUtc < TimeSpan.FromMinutes(15))
        {
            attachments = cachedAttachments.Attachments;
        }

        if (attachments is null)
        {
            string messageToken = await GetTokenAsync(accountId, ScopeMailboxRead, cancellationToken).ConfigureAwait(false);
            string headerUrl = MailHeaderBaseUrl + Uri.EscapeDataString(providerMessageId) + "?absoluteURI=false&no_cache=" + NoCacheToken();
            using HttpRequestMessage headerRequest = CreateApiRequest(HttpMethod.Get, headerUrl, messageToken, MessageAccept, MailDetailUiApp);
            using HttpResponseMessage headerResponse = await SendWithBudgetAsync(
                accountId,
                headerRequest,
                RequestKind.Backfill,
                "get message attachments",
                cancellationToken).ConfigureAwait(false);
            if (headerResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                return null;
            }

            if (!headerResponse.IsSuccessStatusCode)
            {
                ThrowForUnexpectedStatus(headerResponse, "get message attachments");
            }

            byte[] headerBody = await ReadBodyBytesAsync(headerResponse, "get message attachments", cancellationToken).ConfigureAwait(false);
            MailComMailData data = ParseModel<MailComMailData, MailComMailData>(headerBody, "get message attachments", static model => model);
            if (data.Attachments is null)
            {
                return null;
            }

            attachments = data.Attachments;
            state.AttachmentCatalog[providerMessageId] = new CachedAttachments(attachments, _timeProvider.GetUtcNow());
        }

        MailComAttachment? attachment = FindAttachment(attachments, providerAttachmentId);
        if (attachment is null)
        {
            MailBridgeLog.Warn(
                "MailCom",
                "The requested attachment was not present in the message header.",
                new Dictionary<string, object?> { ["messageId"] = providerMessageId, ["attachmentId"] = providerAttachmentId });
            return null;
        }

        string attachmentUri = attachment.AttachmentUri?.Trim() ?? string.Empty;
        if (attachmentUri.Length == 0)
        {
            MailBridgeLog.Warn(
                "MailCom",
                "The attachment carried no attachmentURI.",
                new Dictionary<string, object?> { ["messageId"] = providerMessageId, ["attachmentId"] = providerAttachmentId });
            return null;
        }

        string attachmentToken = await GetTokenAsync(accountId, ScopeAttachmentRead, cancellationToken).ConfigureAwait(false);
        byte[]? bytes = null;
        string? contentTypeFromResponse = null;
        string? fileNameFromResponse = null;

        if (Uri.TryCreate(attachmentUri, UriKind.Absolute, out Uri? absoluteAttachment))
        {
            (bytes, contentTypeFromResponse, fileNameFromResponse) = await TryDownloadAttachmentAsync(
                accountId, absoluteAttachment.AbsoluteUri, attachmentToken, AttachmentUiApp, "*/*", "get attachment", cancellationToken).ConfigureAwait(false);
        }

        if (bytes is null)
        {
            // The webmail authorises the download first (PUT .../Mail/{mailId}/Attachments), which answers
            // with the path under which the attachments are served, and then fetches the file from the
            // download host as {path}/{attachmentURI}. The path is reused for every attachment of the same
            // message while it is fresh.
            string? downloadPath = null;
            if (state.AuthorizationCatalog.TryGetValue(providerMessageId, out CachedAuthorization? cachedAuthorization)
                && _timeProvider.GetUtcNow() - cachedAuthorization.ObservedAtUtc < TimeSpan.FromMinutes(10))
            {
                downloadPath = cachedAuthorization.Path;
            }

            if (string.IsNullOrWhiteSpace(downloadPath))
            {
                downloadPath = await AuthorizeAttachmentDownloadAsync(accountId, providerMessageId, attachmentToken, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(downloadPath))
                {
                    state.AuthorizationCatalog[providerMessageId] = new CachedAuthorization(downloadPath, _timeProvider.GetUtcNow());
                }
            }

            if (!string.IsNullOrWhiteSpace(downloadPath))
            {
                string downloadUrl = AttachmentDownloadBase.TrimEnd('/') + "/" + downloadPath.Trim('/') + "/" + attachmentUri.Trim('/');
                (bytes, contentTypeFromResponse, fileNameFromResponse) = await TryDownloadAttachmentAsync(
                    accountId, downloadUrl, attachmentToken, AttachmentUiApp, "*/*", "get attachment", cancellationToken).ConfigureAwait(false);

                if (bytes is null)
                {
                    // The cached authorisation may have expired; authorise once more and retry the download.
                    downloadPath = await AuthorizeAttachmentDownloadAsync(accountId, providerMessageId, attachmentToken, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(downloadPath))
                    {
                        state.AuthorizationCatalog[providerMessageId] = new CachedAuthorization(downloadPath, _timeProvider.GetUtcNow());
                        string retryUrl = AttachmentDownloadBase.TrimEnd('/') + "/" + downloadPath.Trim('/') + "/" + attachmentUri.Trim('/');
                        (bytes, contentTypeFromResponse, fileNameFromResponse) = await TryDownloadAttachmentAsync(
                            accountId, retryUrl, attachmentToken, AttachmentUiApp, "*/*", "get attachment", cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        if (bytes is null)
        {
            // Direct attachment endpoints, keyed by the last segment of the attachment URI and then by the
            // whole URI. These are tried with the attachment token first; the mailbox token is only a
            // fallback because the endpoint answers insufficient_scope for it.
            string directBase = MailHeaderBaseUrl.Replace("mailheader/", "mailattachment/", StringComparison.Ordinal);
            string lastSegment = attachmentUri.TrimEnd('/');
            int slash = lastSegment.LastIndexOf('/');
            if (slash >= 0)
            {
                lastSegment = lastSegment[(slash + 1)..];
            }

            string[] candidates =
            [
                directBase + Uri.EscapeDataString(lastSegment) + "?absoluteURI=false&no_cache=" + NoCacheToken(),
                directBase + Uri.EscapeDataString(attachmentUri) + "?absoluteURI=false&no_cache=" + NoCacheToken(),
                directBase + attachmentUri.Trim('/') + "?absoluteURI=false&no_cache=" + NoCacheToken(),
            ];

            foreach (string candidate in candidates)
            {
                (bytes, contentTypeFromResponse, fileNameFromResponse) = await TryDownloadAttachmentAsync(
                    accountId, candidate, attachmentToken, AttachmentUiApp, "*/*", "get attachment", cancellationToken).ConfigureAwait(false);
                if (bytes is not null)
                {
                    break;
                }
            }
        }

        if (bytes is null)
        {
            MailBridgeLog.Warn(
                "MailCom",
                "The attachment could not be downloaded from any known endpoint.",
                new Dictionary<string, object?> { ["messageId"] = providerMessageId, ["attachmentUri"] = attachmentUri });
            return null;
        }

        string fileName = attachment.FileName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = fileNameFromResponse ?? string.Empty;
        }

        string contentType = !string.IsNullOrWhiteSpace(attachment.ContentType)
            ? attachment.ContentType!
            : (contentTypeFromResponse ?? "application/octet-stream");

        return new ProviderAttachmentData(fileName, contentType, bytes);
    }

    private async Task<string?> AuthorizeAttachmentDownloadAsync(
        Guid accountId,
        string providerMessageId,
        string attachmentToken,
        CancellationToken cancellationToken)
    {
        try
        {
            string authorizeUrl = AttachmentDownloadBase + "/mailbox/primary/Mail/" + Uri.EscapeDataString(providerMessageId) + "/Attachments?absoluteURI=false";
            using HttpRequestMessage authorize = new(HttpMethod.Put, authorizeUrl);

            // The webmail sends this endpoint the raw access token without the "Bearer " prefix, unlike
            // every other API call.
            authorize.Headers.TryAddWithoutValidation("Authorization", attachmentToken);
            authorize.Headers.TryAddWithoutValidation("Accept", "*/*");
            authorize.Headers.TryAddWithoutValidation("X-UI-App", AttachmentUiApp);
            authorize.Headers.TryAddWithoutValidation("Origin", WebmailerOrigin);
            authorize.Headers.TryAddWithoutValidation("Referer", WebmailerReferer);
            authorize.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            authorize.Headers.TryAddWithoutValidation("X-Request-Id", Guid.NewGuid().ToString());
            using HttpResponseMessage authorizeResponse = await SendWithBudgetAsync(
                accountId,
                authorize,
                RequestKind.Backfill,
                "authorize attachment download",
                cancellationToken).ConfigureAwait(false);
            if (!authorizeResponse.IsSuccessStatusCode)
            {
                return null;
            }

            byte[] authorizeBody = await ReadBodyBytesAsync(authorizeResponse, "authorize attachment download", cancellationToken).ConfigureAwait(false);
            return ReadDownloadPath(authorizeBody);
        }
        catch (MailComTemporaryException ex)
        {
            MailBridgeLog.Info("MailCom", "The attachment download authorisation was refused; trying the direct attachment endpoints.", new Dictionary<string, object?> { ["reason"] = ex.Message });
            return null;
        }
    }

    private async Task<(byte[]? Bytes, string? ContentType, string? FileName)> TryDownloadAttachmentAsync(
        Guid accountId,
        string url,
        string token,
        string uiApp,
        string accept,
        string operation,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage request = CreateApiRequest(HttpMethod.Get, url, token, accept, uiApp);
            using HttpResponseMessage response = await SendWithBudgetAsync(
                accountId,
                request,
                RequestKind.Backfill,
                operation,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.BadRequest)
                {
                    return (null, null, null);
                }

                byte[] errorBody = await ReadBodyBytesAsync(response, operation, cancellationToken).ConfigureAwait(false);
                MailBridgeLog.Info(
                    "MailCom",
                    "An attachment endpoint refused the download.",
                    new Dictionary<string, object?>
                    {
                        ["status"] = (int)response.StatusCode,
                        ["body"] = Preview(errorBody),
                        ["path"] = DescribeUrlForLog(url),
                    });
                return (null, null, null);
            }

            byte[] bytes = await ReadBodyBytesAsync(response, operation, cancellationToken).ConfigureAwait(false);
            string? fileName = response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
            string? contentType = response.Content.Headers.ContentType?.MediaType;
            return (bytes, contentType, fileName);
        }
        catch (MailComTemporaryException ex)
        {
            MailBridgeLog.Info("MailCom", "An attachment endpoint failed; trying the next one.", new Dictionary<string, object?> { ["reason"] = ex.Message, ["path"] = DescribeUrlForLog(url) });
            return (null, null, null);
        }
        catch (MailComProviderChangedException ex)
        {
            MailBridgeLog.Info("MailCom", "An attachment endpoint returned an unexpected response; trying the next one.", new Dictionary<string, object?> { ["reason"] = ex.Message, ["path"] = DescribeUrlForLog(url) });
            return (null, null, null);
        }
    }

    private static string DescribeUrlForLog(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return uri.Scheme + "://" + uri.Host + uri.AbsolutePath;
        }

        return "(unparsed)";
    }

    private static string? ReadDownloadPath(byte[] body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("path", out JsonElement path)
                && path.ValueKind == JsonValueKind.String)
            {
                string? value = path.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <inheritdoc />
    public Task SetReadStateAsync(Guid accountId, string providerMessageId, bool isRead, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return SetCollectorStateAsync(
            accountId,
            providerMessageId,
            "read",
            isRead,
            isRead ? "mark message read" : "mark message unread",
            cancellationToken);
    }

    /// <inheritdoc />
    public Task SetFlaggedStateAsync(Guid accountId, string providerMessageId, bool isFlagged, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return SetCollectorStateAsync(
            accountId,
            providerMessageId,
            "flagged",
            isFlagged,
            isFlagged ? "flag message" : "unflag message",
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ProviderSubmissionResult> SubmitAsync(Guid accountId, ProviderOutgoingMessage message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();

        MimeMessage parsed;
        try
        {
            using MemoryStream input = new(message.Content, writable: false);
            parsed = await MimeMessage.LoadAsync(input, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return new ProviderSubmissionResult(
                ProviderSubmissionOutcome.Rejected,
                null,
                "The outgoing message is not a valid MIME document: " + ex.Message);
        }

        MimeMessage built;
        IReadOnlyList<string> to;
        IReadOnlyList<string> cc;
        IReadOnlyList<string> bcc;
        try
        {
            built = await BuildOutgoingMimeAsync(message, parsed, cancellationToken).ConfigureAwait(false);
            to = AddressListToEnvelope(message.To, built.To);
            cc = AddressListToEnvelope(message.Cc, built.Cc);
            bcc = AddressListToEnvelope(message.Bcc, built.Bcc);
        }
        catch (FormatException ex)
        {
            return new ProviderSubmissionResult(
                ProviderSubmissionOutcome.Rejected,
                null,
                "An outgoing address or message header could not be parsed: " + ex.Message);
        }

        if (to.Count == 0)
        {
            return new ProviderSubmissionResult(ProviderSubmissionOutcome.Rejected, null, "The outgoing message has no recipients.");
        }

        int attachmentCount = 0;
        foreach (MimeEntity _ in parsed.Attachments)
        {
            attachmentCount++;
        }

        if (attachmentCount > 0)
        {
            return new ProviderSubmissionResult(
                ProviderSubmissionOutcome.TemporarilyFailed,
                null,
                "The message has " + attachmentCount.ToString(CultureInfo.InvariantCulture)
                + " attachment(s). Attachments cannot be sent until the mail.com send flow is observed live; the message was not sent.");
        }

        ComposeDraft draft = new(
            message.From ?? string.Empty,
            to,
            cc,
            bcc,
            built.Subject ?? string.Empty,
            parsed.TextBody,
            parsed.HtmlBody,
            attachmentCount);

        BrowserSession session;
        try
        {
            session = await GetSessionAsync(accountId, cancellationToken).ConfigureAwait(false);
        }
        catch (MailComAuthenticationRequiredException ex)
        {
            return new ProviderSubmissionResult(ProviderSubmissionOutcome.AuthenticationRequired, null, ex.Message);
        }
        catch (MailComTemporaryException ex)
        {
            return new ProviderSubmissionResult(ProviderSubmissionOutcome.TemporarilyFailed, null, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new ProviderSubmissionResult(ProviderSubmissionOutcome.TemporarilyFailed, null, ex.Message);
        }

        if (session.LoginState != LoginState.Authenticated)
        {
            return new ProviderSubmissionResult(
                ProviderSubmissionOutcome.AuthenticationRequired,
                null,
                "The mail.com browser session is not authenticated.");
        }

        DateTimeOffset sentAtOrAfter = _timeProvider.GetUtcNow().AddMinutes(-5);
        ComposeSendResult compose = await session.SendViaComposeAsync(draft, cancellationToken).ConfigureAwait(false);
        if (!compose.SendClicked)
        {
            string reason = string.IsNullOrWhiteSpace(compose.FailureReason)
                ? "The mail.com compose panel could not be driven, so the message was not sent."
                : compose.FailureReason;
            MailBridgeLog.Warn(
                "MailCom",
                "The mail.com send flow did not reach the send control; reporting a temporary failure and no success.",
                new Dictionary<string, object?>
                {
                    ["submissionId"] = message.SubmissionId,
                    ["reason"] = reason,
                });
            return new ProviderSubmissionResult(ProviderSubmissionOutcome.TemporarilyFailed, null, reason);
        }

        // The send control was clicked. The only reliable evidence of what happened is the provider's own
        // Sent folder, so the outcome is confirmed there before reporting acceptance.
        try
        {
            ProviderMessage? confirmed = null;
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                try
                {
                    confirmed = await FindSentMessageAsync(
                        accountId,
                        built.Subject ?? string.Empty,
                        to,
                        sentAtOrAfter,
                        cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (ProviderThrottledException ex) when (attempt < 4)
                {
                    // The message is already sent at this point. Waiting for the budget to open is safe;
                    // retrying the send would not be, so the confirmation waits instead.
                    MailBridgeLog.Info(
                        "MailCom",
                        "The Sent folder confirmation is deferred by the request budget; waiting to retry.",
                        new Dictionary<string, object?>
                        {
                            ["submissionId"] = message.SubmissionId,
                            ["attempt"] = attempt,
                            ["reason"] = ex.Message,
                        });
                    await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                }
            }

            if (confirmed is not null)
            {
                MailBridgeLog.Info(
                    "MailCom",
                    "The submission was confirmed in the provider Sent folder.",
                    new Dictionary<string, object?>
                    {
                        ["submissionId"] = message.SubmissionId,
                        ["providerMessageId"] = confirmed.ProviderMessageId,
                    });
                return new ProviderSubmissionResult(ProviderSubmissionOutcome.Accepted, confirmed.ProviderMessageId, null);
            }

            MailBridgeLog.Warn(
                "MailCom",
                "The send control was clicked but the message was not found in the provider Sent folder; reporting an uncertain outcome.",
                new Dictionary<string, object?> { ["submissionId"] = message.SubmissionId });
            return new ProviderSubmissionResult(
                ProviderSubmissionOutcome.Uncertain,
                null,
                "The send control was clicked, but the message did not appear in the provider Sent folder during confirmation.");
        }
        catch (Exception ex) when (ex is MailComAuthenticationRequiredException or MailComTemporaryException or MailComProviderChangedException or ProviderThrottledException)
        {
            MailBridgeLog.Warn(
                "MailCom",
                "The send control was clicked but Sent folder confirmation failed; reporting an uncertain outcome.",
                new Dictionary<string, object?>
                {
                    ["submissionId"] = message.SubmissionId,
                    ["reason"] = ex.Message,
                });
            return new ProviderSubmissionResult(
                ProviderSubmissionOutcome.Uncertain,
                null,
                "The send control was clicked, but Sent folder confirmation failed: " + ex.Message);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }

        _budget.Dispose();
    }

    private static async Task<MimeMessage> BuildOutgoingMimeAsync(
        ProviderOutgoingMessage message,
        MimeMessage parsed,
        CancellationToken cancellationToken)
    {
        MimeMessage built = new()
        {
            Subject = !string.IsNullOrEmpty(message.Subject) ? message.Subject : parsed.Subject ?? string.Empty,
        };

        if (!string.IsNullOrWhiteSpace(message.From))
        {
            built.From.Add(MailboxAddress.Parse(message.From));
        }
        else if (parsed.From.Count > 0)
        {
            built.From.AddRange(parsed.From);
        }

        AddAddresses(built.To, message.To);
        AddAddresses(built.Cc, message.Cc);
        AddAddresses(built.Bcc, message.Bcc);

        if (built.To.Count == 0 && parsed.To.Count > 0)
        {
            built.To.AddRange(parsed.To);
        }

        if (built.Cc.Count == 0 && parsed.Cc.Count > 0)
        {
            built.Cc.AddRange(parsed.Cc);
        }

        if (built.Bcc.Count == 0 && parsed.Bcc.Count > 0)
        {
            built.Bcc.AddRange(parsed.Bcc);
        }

        built.Body = parsed.Body ?? new TextPart("plain") { Text = string.Empty };

        // Serialize the database of the outgoing message exactly as MimeKit builds it, so malformed
        // structures are rejected here rather than half entered into the compose panel.
        using MemoryStream verification = new();
        await built.WriteToAsync(verification, cancellationToken).ConfigureAwait(false);
        return built;
    }

    private static void AddAddresses(InternetAddressList target, IReadOnlyList<string> addresses)
    {
        foreach (string address in addresses)
        {
            if (!string.IsNullOrWhiteSpace(address))
            {
                target.Add(MailboxAddress.Parse(address));
            }
        }
    }

    private static IReadOnlyList<string> AddressListToEnvelope(IReadOnlyList<string> envelope, InternetAddressList header)
    {
        if (envelope.Count > 0)
        {
            List<string> cleaned = [];
            foreach (string address in envelope)
            {
                if (!string.IsNullOrWhiteSpace(address))
                {
                    cleaned.Add(address.Trim());
                }
            }

            if (cleaned.Count > 0)
            {
                return cleaned;
            }
        }

        List<string> result = new(header.Count);
        foreach (InternetAddress address in header)
        {
            result.Add(address.ToString());
        }

        return result;
    }

    private async Task<IReadOnlyList<ProviderFolder>> FetchFoldersAsync(Guid accountId, CancellationToken cancellationToken)
    {
        string token = await GetTokenAsync(accountId, ScopeMailboxRead, cancellationToken).ConfigureAwait(false);
        string foldersUrl = FoldersUrl + "?absoluteURI=false&no_cache=" + NoCacheToken();
        using HttpRequestMessage request = CreateApiRequest(HttpMethod.Get, foldersUrl, token, FoldersAccept, SidebarUiApp);
        using HttpResponseMessage response = await SendWithBudgetAsync(
            accountId,
            request,
            RequestKind.SteadyState,
            "list folders",
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            ThrowForUnexpectedStatus(response, "list folders");
        }

        byte[] body = await ReadBodyBytesAsync(response, "list folders", cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ProviderFolder> folders = ParseModel<MailComFolderListResponse, IReadOnlyList<ProviderFolder>>(
            body,
            "list folders",
            static model => ProviderModelMapper.ToFolders(model));

        AccountState state = GetAccountState(accountId);
        state.FolderCatalog.Clear();
        foreach (ProviderFolder folder in folders)
        {
            state.FolderCatalog[folder.ProviderFolderId] = folder;
        }

        return folders;
    }

    private async Task<BrowserSession> GetSessionAsync(Guid accountId, CancellationToken cancellationToken)
    {
        string address = _addresses.TryGetValue(accountId, out string? registered) && registered is not null
            ? registered
            : string.Empty;
        BrowserSession? existing = _browserSessions.FindSession(accountId);
        if (existing is not null)
        {
            if (existing.LoginState == LoginState.Authenticated)
            {
                _userAgent = existing.UserAgent ?? _userAgent;
                return existing;
            }

            throw new MailComAuthenticationRequiredException(
                "The mail.com browser session is not authenticated (state: " + existing.LoginState.ToString() + ")."
                + OperatorAdvice(address));
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            throw new InvalidOperationException(
                "No mail.com address is registered for account " + accountId.ToString("N", CultureInfo.InvariantCulture)
                + ". Register the account before starting a browser session.");
        }

        try
        {
            BrowserSession session = await _browserSessions.GetOrCreateSessionAsync(
                accountId,
                address,
                operatorInitiated: false,
                cancellationToken).ConfigureAwait(false);
            _userAgent = session.UserAgent ?? _userAgent;
            return session;
        }
        catch (BrowserAuthenticationRequiredException ex)
        {
            throw new MailComAuthenticationRequiredException(
                "The mail.com browser session requires the operator (" + ex.State.ToString() + "): " + ex.Message
                + OperatorAdvice(address),
                ex);
        }
        catch (BrowserUnavailableException ex)
        {
            throw new MailComTemporaryException("The mail.com browser session could not be started: " + ex.Message, ex);
        }
    }

    /// <summary>What the operator has to do when the provider session needs a person.</summary>
    /// <param name="address">The account address, when it is known.</param>
    /// <returns>The advice to append to the message, or an empty string when the address is unknown.</returns>
    private static string OperatorAdvice(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return string.Empty;
        }

        return " Sign in again with mailbridge-cli login " + address
            + " and restart the sync service if automatic recovery does not complete.";
    }

    private async Task<string> GetTokenAsync(Guid accountId, string scope, CancellationToken cancellationToken)
    {
        BrowserSession session = await GetSessionAsync(accountId, cancellationToken).ConfigureAwait(false);
        BrowserAccessToken? token = session.Tokens.GetLatest(scope);
        if (token is null)
        {
            try
            {
                token = await session.Tokens.WaitForTokenAsync(scope, _tokenWaitTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                throw new MailComAuthenticationRequiredException(
                    "The mail.com browser session did not obtain a bearer token for scope " + scope + " within "
                    + _tokenWaitTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " seconds.",
                    ex);
            }
            catch (ObjectDisposedException ex)
            {
                throw new MailComAuthenticationRequiredException(
                    "The mail.com browser session closed before it obtained a bearer token for scope " + scope + ".",
                    ex);
            }
        }

        if (token.IsExpired(_timeProvider.GetUtcNow()))
        {
            await _browserSessions.MarkSessionExpiredAsync(
                accountId,
                "The mail.com bearer token for scope " + scope + " expired.",
                cancellationToken).ConfigureAwait(false);
            throw new MailComAuthenticationRequiredException(
                "The mail.com bearer token for scope " + scope + " has expired. The browser session was reset and automatic re-login will be attempted on the next scheduled pass.");
        }

        _tokenScopes[token.Token] = scope;
        return token.Token;
    }

    /// <summary>Builds an identical copy of a request so it can be sent a second time.</summary>
    private static async Task<HttpRequestMessage?> CloneRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpRequestMessage clone = new(request.Method, request.RequestUri);
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (request.Content is not null)
        {
            byte[] bytes = request.Content is ByteArrayContent buffered
                ? await buffered.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
                : [];
            ByteArrayContent body = new(bytes);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers)
            {
                if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    body.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            clone.Content = body;
        }

        return clone;
    }

    /// <summary>
    /// Builds a copy of a request that came back with <c>401 invalid_token</c> using the newest token the
    /// application has obtained for the same scope. The webmail rotates its tokens while it runs, so a
    /// request can carry a token that was replaced a moment earlier; trying the newest one avoids ending
    /// the session over a refresh race. Returns null when there is no newer token.
    /// </summary>
    private async Task<HttpRequestMessage?> TryCloneWithFreshTokenAsync(
        Guid accountId,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        BrowserSession? session = _browserSessions.FindSession(accountId);
        if (session is null)
        {
            return null;
        }

        string? usedToken = null;
        bool bearer = false;
        string? authorization = request.Headers.Authorization?.ToString();
        bool hasAuthorization = !string.IsNullOrEmpty(authorization);
        if (hasAuthorization)
        {
            if (authorization!.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                bearer = true;
                usedToken = authorization["Bearer ".Length..].Trim();
            }
            else
            {
                usedToken = authorization.Trim();
            }
        }
        else if (request.Content is not null)
        {
            byte[] original = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            string form = Encoding.UTF8.GetString(original);
            const string Prefix = "access_token=";
            if (form.StartsWith(Prefix, StringComparison.Ordinal))
            {
                string encoded = form[Prefix.Length..];
                int ampersand = encoded.IndexOf('&', StringComparison.Ordinal);
                if (ampersand >= 0)
                {
                    encoded = encoded[..ampersand];
                }

                usedToken = Uri.UnescapeDataString(encoded);
            }
        }

        if (string.IsNullOrEmpty(usedToken) || !_tokenScopes.TryGetValue(usedToken, out string? scope))
        {
            return null;
        }

        BrowserAccessToken? latest = session.Tokens.GetLatest(scope);
        if (latest is null || string.Equals(latest.Token, usedToken, StringComparison.Ordinal))
        {
            return null;
        }

        HttpRequestMessage clone = new(request.Method, request.RequestUri);
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            if (!string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        if (request.Content is not null)
        {
            byte[] bytes = request.Content is ByteArrayContent buffered
                ? await buffered.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
                : [];
            if (!hasAuthorization)
            {
                bytes = Encoding.UTF8.GetBytes("access_token=" + Uri.EscapeDataString(latest.Token));
            }

            ByteArrayContent body = new(bytes);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers)
            {
                if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    body.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            clone.Content = body;
        }

        if (hasAuthorization)
        {
            clone.Headers.TryAddWithoutValidation("Authorization", bearer ? "Bearer " + latest.Token : latest.Token);
        }

        _tokenScopes[latest.Token] = scope;
        return clone;
    }

    private async Task<HttpResponseMessage> SendWithBudgetAsync(
        Guid accountId,
        HttpRequestMessage request,
        RequestKind kind,
        string operation,
        CancellationToken cancellationToken)
    {
        RequestBudgetDecision decision = await _budget.TryAcquireAsync(kind, cancellationToken).ConfigureAwait(false);
        if (!decision.Allowed && !_budget.IsStopped)
        {
            // Wait for the rolling window to open and retry the same request, so a pass keeps moving at
            // the budget's pace instead of stopping at every refusal. A refusal that needs a long wait (the
            // hourly backfill allowance) is not waited for here: it is reported so the worker resumes later.
            DateTimeOffset waitDeadline = DateTimeOffset.UtcNow.AddSeconds(90);
            int waits = 0;
            while (!decision.Allowed && !_budget.IsStopped && waits < 60 && DateTimeOffset.UtcNow < waitDeadline)
            {
                TimeSpan wait = (decision.RetryAfter ?? TimeSpan.FromMilliseconds(500)) + TimeSpan.FromMilliseconds(150);
                if (DateTimeOffset.UtcNow + wait > waitDeadline)
                {
                    break;
                }

                waits++;
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                decision = await _budget.TryAcquireAsync(kind, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!decision.Allowed)
        {
            string reason = decision.Reason ?? "the request budget refused the request";
            MailBridgeLog.Warn(
                "MailCom",
                "A mail.com request was refused by the request budget.",
                new Dictionary<string, object?>
                {
                    ["operation"] = operation,
                    ["reason"] = reason,
                });

            if (_budget.IsStopped)
            {
                throw new MailComTemporaryException("The mail.com request budget refused " + operation + ": " + reason + ".");
            }

            // A rolling allowance is a pause, not a failure: the pass stops here and the next pass resumes.
            throw new ProviderThrottledException("The mail.com request budget deferred " + operation + ": " + reason + ".", decision.RetryAfter);
        }

        try
        {
            string? userAgent = _userAgent;
            if (!string.IsNullOrEmpty(userAgent) && !request.Headers.Contains("User-Agent"))
            {
                // The API calls go out as the same browser that obtained the token, so the request carries
                // the user agent that browser reported.
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            }

            HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 401)
            {
                // The application rotates its tokens; a request that went out with the token that was just
                // replaced comes back as invalid_token. Retry once with the newest token before treating
                // the session as ended.
                HttpRequestMessage? refreshed = await TryCloneWithFreshTokenAsync(accountId, request, cancellationToken).ConfigureAwait(false);
                if (refreshed is not null)
                {
                    response.Dispose();
                    using (refreshed)
                    {
                        response = await _http.SendAsync(refreshed, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        status = (int)response.StatusCode;
                    }
                }
            }

            if (status >= 500 && status != 503)
            {
                // A server-side error on one call is often transient; retry the same request once after a
                // short pause before failing the pass. A 503 from the body service is retried by the sync
                // engine on the next pass instead, because it usually lasts a little longer.
                HttpRequestMessage? retry = await CloneRequestAsync(request, cancellationToken).ConfigureAwait(false);
                if (retry is not null)
                {
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken).ConfigureAwait(false);
                    using (retry)
                    {
                        response = await _http.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        status = (int)response.StatusCode;
                    }
                }
            }

            if (status == 401 || status == 403)
            {
                string detail = string.Empty;
                string wwwAuthenticate = response.Headers.WwwAuthenticate.ToString();
                try
                {
                    byte[] errorBody = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    detail = Encoding.UTF8.GetString(errorBody, 0, Math.Min(errorBody.Length, 400)).Trim();
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                {
                }

                response.Dispose();
                string failure = "HTTP " + status.ToString(CultureInfo.InvariantCulture) + " from " + operation;
                MailBridgeLog.Warn(
                    "MailCom",
                    "The mail.com API refused a request.",
                    new Dictionary<string, object?>
                    {
                        ["operation"] = operation,
                        ["status"] = status,
                        ["body"] = detail,
                        ["wwwAuthenticate"] = wwwAuthenticate,
                    });

                if (wwwAuthenticate.Contains("insufficient_scope", StringComparison.OrdinalIgnoreCase))
                {
                    // The session is fine; this particular endpoint wants a token with a different scope.
                    _budget.RecordFailure(failure);
                    throw new MailComProviderChangedException(
                        "The mail.com API refused " + operation + " with HTTP " + status.ToString(CultureInfo.InvariantCulture)
                        + ": the access token has insufficient scope.");
                }

                _budget.RecordFailure(failure);
                await _browserSessions.MarkSessionExpiredAsync(
                    accountId,
                    "The mail.com API returned " + failure + ".",
                    cancellationToken).ConfigureAwait(false);
                throw new MailComAuthenticationRequiredException(
                    "The mail.com API refused " + operation + " with HTTP " + status.ToString(CultureInfo.InvariantCulture)
                    + (detail.Length > 0 ? " (provider said: " + detail + ")" : string.Empty)
                    + ". The browser session was reset and automatic re-login will be attempted on the next scheduled pass.");
            }

            if (status == 429 || status >= 500)
            {
                string errorPreview = string.Empty;
                try
                {
                    byte[] errorBody = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    errorPreview = Preview(errorBody);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                {
                }

                response.Dispose();
                _budget.RecordFailure("HTTP " + status.ToString(CultureInfo.InvariantCulture) + " from " + operation);
                throw new MailComTemporaryException(
                    "The mail.com API returned HTTP " + status.ToString(CultureInfo.InvariantCulture) + " for " + operation
                    + (errorPreview.Length > 0 ? " (response starts with: " + errorPreview + ")" : string.Empty) + ".");
            }

            _budget.RecordSuccess();
            return response;
        }
        catch (HttpRequestException ex)
        {
            _budget.RecordFailure("network error during " + operation);
            throw new MailComTemporaryException("The mail.com request failed (" + operation + "): " + ex.Message, ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _budget.RecordFailure("timeout during " + operation);
            throw new MailComTemporaryException("The mail.com request timed out (" + operation + ").", ex);
        }
    }

    private void ThrowForUnexpectedStatus(HttpResponseMessage response, string operation)
    {
        int status = (int)response.StatusCode;
        _budget.RecordFailure("HTTP " + status.ToString(CultureInfo.InvariantCulture) + " from " + operation);
        throw new MailComTemporaryException(
            "The mail.com API returned HTTP " + status.ToString(CultureInfo.InvariantCulture) + " for " + operation + ".");
    }

    private async Task<byte[]> ReadBodyBytesAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _budget.RecordFailure("response read failed during " + operation);
            throw new MailComTemporaryException("The mail.com response could not be read (" + operation + ").", ex);
        }
        catch (IOException ex)
        {
            _budget.RecordFailure("response read failed during " + operation);
            throw new MailComTemporaryException("The mail.com response could not be read (" + operation + ").", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _budget.RecordFailure("response read timed out during " + operation);
            throw new MailComTemporaryException("The mail.com response read timed out (" + operation + ").", ex);
        }
    }

    private TResult ParseModel<TModel, TResult>(byte[] body, string operation, Func<TModel, TResult> map)
        where TModel : class
    {
        try
        {
            TModel model = MailComJson.Deserialize<TModel>(body)
                ?? throw new MailComProviderChangedException("The mail.com response for " + operation + " was empty.");
            return map(model);
        }
        catch (JsonException ex)
        {
            _budget.RecordFailure("unexpected provider response during " + operation);
            throw new MailComProviderChangedException(
                "The mail.com response for " + operation + " was not the expected JSON shape. Response starts with: " + Preview(body),
                ex);
        }
        catch (MailComProviderChangedException)
        {
            _budget.RecordFailure("unexpected provider response during " + operation);
            throw;
        }
    }

    private static HttpRequestMessage CreateApiRequest(HttpMethod method, string url, string token, string accept, string uiApp)
    {
        HttpRequestMessage request = new(method, url);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("Origin", WebmailerOrigin);
        request.Headers.TryAddWithoutValidation("Referer", WebmailerReferer);
        request.Headers.TryAddWithoutValidation("X-UI-App", uiApp);
        request.Headers.TryAddWithoutValidation("Cache-Control", "max-age=0");
        request.Headers.TryAddWithoutValidation("X-Request-Id", Guid.NewGuid().ToString());
        return request;
    }

    /// <summary>
    /// Builds the cache buster the webmail application appends as <c>no_cache</c> to its API calls. A fresh
    /// value is generated for every request.
    /// </summary>
    private static string NoCacheToken()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return "a-" + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Renders the start of a response for an error message, replacing control characters.</summary>
    private static string Preview(byte[] body)
    {
        int length = Math.Min(body.Length, 160);
        if (length == 0)
        {
            return "(empty)";
        }

        string text = Encoding.UTF8.GetString(body, 0, length);
        Span<char> buffer = stackalloc char[length];
        for (int i = 0; i < length; i++)
        {
            buffer[i] = char.IsControl(text[i]) ? '.' : text[i];
        }

        return new string(buffer);
    }

    private static void AddJsonBody(HttpRequestMessage request, string json, string contentType)
    {
        ByteArrayContent content = new(Encoding.UTF8.GetBytes(json));
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        request.Content = content;
    }

    private static ProviderMessagePage BuildMessagePage(MailComMailListResponse model, string providerFolderId, int page)
    {
        if (model.MailListElements is null)
        {
            throw new MailComProviderChangedException("The mail.com message list response did not contain a mailListElements array.");
        }

        List<ProviderMessage> messages = new(model.MailListElements.Count);
        foreach (MailComMailListElement element in model.MailListElements)
        {
            if (element is null)
            {
                continue;
            }

            if (element.RawData is null)
            {
                throw new MailComProviderChangedException("A mail.com message list element did not contain rawData.");
            }

            messages.Add(ProviderModelMapper.ToMessage(element.RawData, providerFolderId));
        }

        string? continuationToken = null;
        if (messages.Count >= PageSize)
        {
            long consumed = (long)(page + 1) * PageSize;
            if (model.TotalCount is null || consumed < model.TotalCount.Value)
            {
                continuationToken = (page + 1).ToString(CultureInfo.InvariantCulture);
            }
        }

        return new ProviderMessagePage(messages, continuationToken, model.TotalCount, model.UnreadCount);
    }

    private static int ParsePageToken(string? continuationToken)
    {
        if (string.IsNullOrWhiteSpace(continuationToken))
        {
            return 0;
        }

        if (int.TryParse(continuationToken, NumberStyles.None, CultureInfo.InvariantCulture, out int page) && page >= 0)
        {
            return page;
        }

        throw new MailComTemporaryException("The mail.com message list continuation token is not valid.");
    }

    private async Task<ListRequestTemplate> ResolveListTemplateAsync(Guid accountId, string providerFolderId, CancellationToken cancellationToken)
    {
        AccountState state = GetAccountState(accountId);
        if (state.FolderTemplates.TryGetValue(providerFolderId, out ListRequestTemplate? cached))
        {
            bool expiredFallback = cached.IsFallback && _timeProvider.GetUtcNow() - cached.ObservedAtUtc >= _fallbackRetryInterval;
            if (!expiredFallback)
            {
                return cached;
            }

            state.FolderTemplates.TryRemove(providerFolderId, out _);
        }

        BrowserSession? session = _browserSessions.FindSession(accountId);
        if (session is not null && !session.IsClosed && session.LoginState == LoginState.Authenticated)
        {
            (string? name, string? fullName) = await TryResolveFolderLabelsAsync(accountId, providerFolderId, state, cancellationToken).ConfigureAwait(false);
            foreach (string label in DistinctLabels(name, fullName))
            {
                BrowserClickResult click = await session.ClickAndObserveRequestAsync(
                    label,
                    _folderClickSelectors,
                    IsMailListRequest,
                    _templateObservationTimeout,
                    cancellationToken).ConfigureAwait(false);
                if (!click.Clicked)
                {
                    continue;
                }

                if (click.Request is not null && IsMailListRequest(click.Request))
                {
                    ListRequestTemplate observed = ListRequestTemplate.FromObserved(click.Request, providerFolderId, isFallback: false);
                    state.FolderTemplates[providerFolderId] = observed;
                    MailBridgeLog.Info(
                        "MailCom",
                        "Observed the application's own message list request for a folder and cached it as the replay template.",
                        new Dictionary<string, object?>
                        {
                            ["folderId"] = providerFolderId,
                            ["section"] = observed.Section ?? string.Empty,
                            ["tagId"] = observed.TagId ?? string.Empty,
                            ["observedPath"] = ListRequestTemplate.PathOf(click.Request.Url),
                            ["observedFolder"] = ListRequestTemplate.FolderParameterOf(click.Request.Url),
                        });
                    return observed;
                }

                MailBridgeLog.Warn(
                    "MailCom",
                    "Selecting the folder did not produce an observable message list request; falling back to the sidebar template.",
                    new Dictionary<string, object?> { ["folderId"] = providerFolderId });
                break;
            }
        }

        ListRequestTemplate? sidebar = await GetSidebarTemplateAsync(state, session, cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        ListRequestTemplate fallback = sidebar is not null
            ? sidebar.AsFallback(providerFolderId, now)
            : CreateDefaultSidebarTemplate().AsFallback(providerFolderId, now);
        state.FolderTemplates[providerFolderId] = fallback;

        if (sidebar is not null)
        {
            MailBridgeLog.Warn(
                "MailCom",
                "No observed per-folder message list template is available for folder " + providerFolderId
                + "; falling back to the observed sidebar template.",
                new Dictionary<string, object?>
                {
                    ["folderId"] = providerFolderId,
                    ["section"] = sidebar.Section ?? string.Empty,
                    ["tagId"] = sidebar.TagId ?? string.Empty,
                });
        }
        else
        {
            MailBridgeLog.Warn(
                "MailCom",
                "No observed message list template is available for folder " + providerFolderId
                + "; using the default sidebar request shape (section=" + MailComMailListRequestBuilder.SidebarSection
                + ", tagId=" + MailComMailListRequestBuilder.SidebarTagId + ").",
                new Dictionary<string, object?> { ["folderId"] = providerFolderId });
        }

        return fallback;
    }

    private async Task<(string? Name, string? FullName)> TryResolveFolderLabelsAsync(
        Guid accountId,
        string providerFolderId,
        AccountState state,
        CancellationToken cancellationToken)
    {
        if (!state.FolderCatalog.TryGetValue(providerFolderId, out ProviderFolder? folder))
        {
            try
            {
                _ = await FetchFoldersAsync(accountId, cancellationToken).ConfigureAwait(false);
                state.FolderCatalog.TryGetValue(providerFolderId, out folder);
            }
            catch (MailComAuthenticationRequiredException)
            {
                throw;
            }
            catch (MailComTemporaryException)
            {
            }
            catch (MailComProviderChangedException)
            {
            }
        }

        if (folder is null)
        {
            return (null, null);
        }

        string? name = string.IsNullOrWhiteSpace(folder.Name) ? null : folder.Name;
        string? fullName = string.IsNullOrWhiteSpace(folder.FullName) ? null : folder.FullName;
        return (name, fullName);
    }

    private static IEnumerable<string> DistinctLabels(string? name, string? fullName)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            yield return name;
        }

        if (!string.IsNullOrWhiteSpace(fullName)
            && !string.Equals(fullName, name, StringComparison.OrdinalIgnoreCase))
        {
            yield return fullName;
        }
    }

    private async Task<ListRequestTemplate?> GetSidebarTemplateAsync(
        AccountState state,
        BrowserSession? session,
        CancellationToken cancellationToken)
    {
        if (state.TemplatesByKey.TryGetValue(ListRequestTemplate.SidebarKey, out ListRequestTemplate? cachedSidebar))
        {
            return cachedSidebar;
        }

        if (session is null || session.IsClosed)
        {
            return null;
        }

        IReadOnlyList<BrowserObservedRequest> observed = session.ObservedRequests;
        for (int index = observed.Count - 1; index >= 0; index--)
        {
            BrowserObservedRequest request = observed[index];
            if (IsMailListRequest(request) && IsSidebarTemplate(request))
            {
                ListRequestTemplate template = ListRequestTemplate.FromObserved(request, string.Empty, isFallback: false);
                state.TemplatesByKey[ListRequestTemplate.SidebarKey] = template;
                return template;
            }
        }

        try
        {
            BrowserObservedRequest? arrived = await session.WaitForRequestAsync(
                static request => IsMailListRequest(request) && IsSidebarTemplate(request),
                _sidebarObservationTimeout,
                cancellationToken).ConfigureAwait(false);
            if (arrived is not null)
            {
                ListRequestTemplate template = ListRequestTemplate.FromObserved(arrived, string.Empty, isFallback: false);
                state.TemplatesByKey[ListRequestTemplate.SidebarKey] = template;
                return template;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        return null;
    }

    private async Task SetCollectorStateAsync(
        Guid accountId,
        string providerMessageId,
        string field,
        bool value,
        string operation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerMessageId);
        string token = await GetTokenAsync(accountId, ScopeMailboxWrite, cancellationToken).ConfigureAwait(false);
        string url = MailBatchUpdateUrl + "?absoluteURI=false&no_cache=" + NoCacheToken();
        using HttpRequestMessage request = CreateApiRequest(
            HttpMethod.Post,
            url,
            token,
            "application/vnd.ui.trinity.message.batchupdate.result-v2+json",
            MailListUiApp);
        string json = "{\"" + field + "\":" + (value ? "true" : "false")
            + ",\"mailURIs\":[" + JsonSerializer.Serialize("../../Mail/" + providerMessageId) + "]}";
        AddJsonBody(
            request,
            json,
            "application/vnd.ui.trinity.message.batchupdate-v2+json");

        using HttpResponseMessage response = await SendWithBudgetAsync(
            accountId,
            request,
            RequestKind.SteadyState,
            operation,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            ThrowForUnexpectedStatus(response, operation);
        }

        byte[] body = await ReadBodyBytesAsync(response, operation, cancellationToken).ConfigureAwait(false);
        ValidateBatchUpdateResult(body, operation);
    }

    private static void ValidateBatchUpdateResult(byte[] body, string operation)
    {
        if (body.Length == 0)
        {
            return;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (JsonProperty item in document.RootElement.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object
                    || !item.Value.TryGetProperty("status", out JsonElement status)
                    || status.ValueKind != JsonValueKind.Number
                    || !status.TryGetInt32(out int statusCode)
                    || statusCode is >= 200 and < 300)
                {
                    continue;
                }

                string detail = item.Value.TryGetProperty("detail", out JsonElement detailElement)
                    && detailElement.ValueKind == JsonValueKind.String
                    ? detailElement.GetString() ?? string.Empty
                    : "status " + statusCode.ToString(CultureInfo.InvariantCulture);
                throw new MailComTemporaryException(
                    "The mail.com batch update returned a per-message failure for " + operation + ": " + detail);
            }
        }
        catch (JsonException)
        {
            // Some provider deployments return an empty or non-JSON acknowledgement. The HTTP
            // status remains authoritative in that case, and the next provider listing confirms
            // whether the requested state was applied.
        }
    }

    private async Task<ProviderMessage?> FindSentMessageAsync(
        Guid accountId,
        string subject,
        IReadOnlyList<string> recipients,
        DateTimeOffset sentAtOrAfter,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ProviderFolder> folders = await FetchFoldersAsync(accountId, cancellationToken).ConfigureAwait(false);
        ProviderFolder? sent = null;
        foreach (ProviderFolder folder in folders)
        {
            if (folder.Type.Equals("SENT", StringComparison.OrdinalIgnoreCase)
                || folder.FullName.Equals("Sent", StringComparison.OrdinalIgnoreCase)
                || folder.Name.Equals("Sent", StringComparison.OrdinalIgnoreCase))
            {
                sent = folder;
                break;
            }
        }

        if (sent is null)
        {
            MailBridgeLog.Warn("MailCom", "No Sent folder was found in the mail.com folder list, so the submission cannot be confirmed.");
            return null;
        }

        ProviderMessagePage page = await ListMessagesAsync(
            accountId,
            sent.ProviderFolderId,
            continuationToken: null,
            limit: PageSize,
            cancellationToken).ConfigureAwait(false);

        string wantedSubject = subject.Trim();
        foreach (ProviderMessage item in page.Messages)
        {
            if (item.DateUtc < sentAtOrAfter)
            {
                continue;
            }

            if (!string.Equals(item.Subject.Trim(), wantedSubject, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (RecipientsMatch(item.To, recipients))
            {
                return item;
            }
        }

        return null;
    }

    private static bool RecipientsMatch(IReadOnlyList<string> providerRecipients, IReadOnlyList<string> expected)
    {
        int expectedCount = 0;
        foreach (string address in expected)
        {
            string trimmed = address.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            expectedCount++;
            string bare = ExtractBareAddress(trimmed);
            bool found = false;
            foreach (string candidate in providerRecipients)
            {
                string candidateTrimmed = candidate.Trim();
                if (candidateTrimmed.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                    || (bare.Length > 0 && ExtractBareAddress(candidateTrimmed).Equals(bare, StringComparison.OrdinalIgnoreCase)))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return expectedCount > 0;
    }

    private static string ExtractBareAddress(string value)
    {
        int lt = value.IndexOf('<', StringComparison.Ordinal);
        int gt = value.IndexOf('>', StringComparison.Ordinal);
        if (lt >= 0 && gt > lt)
        {
            return value[(lt + 1)..gt].Trim();
        }

        return value.Trim();
    }

    private static MailComAttachment? FindAttachment(MailComAttachments attachments, string attachmentId)
    {
        foreach (MailComAttachment attachment in attachments.Attachment ?? [])
        {
            if (attachment is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(attachment.Identifier)
                && string.Equals(attachment.Identifier, attachmentId, StringComparison.Ordinal))
            {
                return attachment;
            }

            if (!string.IsNullOrWhiteSpace(attachment.AttachmentUri)
                && (string.Equals(attachment.AttachmentUri, attachmentId, StringComparison.Ordinal)
                    || AttachmentUriMatches(attachment.AttachmentUri, attachmentId)
                    || string.Equals(LastSegment(attachment.AttachmentUri), LastSegment(attachmentId), StringComparison.Ordinal)))
            {
                return attachment;
            }
        }

        return null;
    }

    private static string LastSegment(string value)
    {
        string trimmed = value.Trim().TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    private static bool AttachmentUriMatches(string attachmentUri, string attachmentId)
    {
        string trimmed = attachmentUri.TrimEnd('/');
        return trimmed.EndsWith("/" + attachmentId, StringComparison.Ordinal)
            || trimmed.EndsWith("/" + Uri.EscapeDataString(attachmentId), StringComparison.Ordinal);
    }

    private static bool IsMailListRequest(BrowserObservedRequest request)
    {
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        return uri.Host.Equals("maillist.mail.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith("/Mailbox/Mail", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSidebarTemplate(BrowserObservedRequest request)
    {
        if (!TryReadListContext(request.PostData, out string section, out string tagId))
        {
            return false;
        }

        return string.Equals(section, MailComMailListRequestBuilder.SidebarSection, StringComparison.Ordinal)
            && string.Equals(tagId, MailComMailListRequestBuilder.SidebarTagId, StringComparison.Ordinal);
    }

    private static bool TryReadListContext(string? postData, out string section, out string tagId)
    {
        section = string.Empty;
        tagId = string.Empty;
        if (string.IsNullOrWhiteSpace(postData))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(postData);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("aditionContext", out JsonElement context)
                || context.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (context.TryGetProperty("section", out JsonElement sectionElement) && sectionElement.ValueKind == JsonValueKind.String)
            {
                section = sectionElement.GetString() ?? string.Empty;
            }

            if (context.TryGetProperty("tagid", out JsonElement tagElement) && tagElement.ValueKind == JsonValueKind.String)
            {
                tagId = tagElement.GetString() ?? string.Empty;
            }

            return section.Length > 0 || tagId.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private AccountState GetAccountState(Guid accountId)
    {
        return _accounts.GetOrAdd(accountId, static _ => new AccountState());
    }

    private sealed class AccountState
    {
        public ConcurrentDictionary<string, ProviderFolder> FolderCatalog { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, ListRequestTemplate> FolderTemplates { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, ListRequestTemplate> TemplatesByKey { get; } = new(StringComparer.Ordinal);

        /// <summary>Attachment metadata per message, learned while fetching message headers, so each attachment does not fetch the header again.</summary>
        public ConcurrentDictionary<string, CachedAttachments> AttachmentCatalog { get; } = new(StringComparer.Ordinal);

        /// <summary>Download authorisation paths per message, reused for every attachment of the message while fresh.</summary>
        public ConcurrentDictionary<string, CachedAuthorization> AuthorizationCatalog { get; } = new(StringComparer.Ordinal);

    }

    private sealed record CachedAttachments(MailComAttachments Attachments, DateTimeOffset ObservedAtUtc);

    private sealed record CachedAuthorization(string Path, DateTimeOffset ObservedAtUtc);

    internal sealed class ListRequestTemplate
    {
        public const string SidebarKey = "sidebar";
        private const string MailListPath = "/Mailbox/Mail";
        private const string ConditionPathPrefix = "/Mailbox/Mails/";

        /// <summary>The path of an observed request URL, for the diagnosis log.</summary>
        /// <param name="url">The observed URL.</param>
        /// <returns>The path, or an empty string when the URL is not absolute.</returns>
        public static string PathOf(string? url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.AbsolutePath : string.Empty;
        }

        /// <summary>The folder parameter of an observed request URL, for the diagnosis log.</summary>
        /// <param name="url">The observed URL.</param>
        /// <returns>The folder value, or an empty string when the URL carries none.</returns>
        public static string FolderParameterOf(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Query))
            {
                return string.Empty;
            }

            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=', StringComparison.Ordinal);
                string key = equals >= 0 ? pair[..equals] : pair;
                if (key.Contains("folder", StringComparison.OrdinalIgnoreCase))
                {
                    return equals >= 0 ? Uri.UnescapeDataString(pair[(equals + 1)..]) : string.Empty;
                }
            }

            return string.Empty;
        }

        public string ProviderFolderId { get; init; } = string.Empty;

        public string RequestUrl { get; init; } = MailListUrl;

        public string Method { get; init; } = "POST";

        public IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; } = [];

        public string? BodyTemplate { get; init; }

        public string? ContentType { get; init; }

        public string? Section { get; init; }

        public string? TagId { get; init; }

        public bool IsFallback { get; init; }

        public DateTimeOffset ObservedAtUtc { get; init; }

        public static ListRequestTemplate FromObserved(BrowserObservedRequest observed, string providerFolderId, bool isFallback)
        {
            TryReadListContext(observed.PostData, out string section, out string tagId);
            return new ListRequestTemplate
            {
                ProviderFolderId = providerFolderId,
                RequestUrl = observed.Url,
                Method = string.IsNullOrWhiteSpace(observed.Method) ? "POST" : observed.Method,
                Headers = observed.Headers,
                BodyTemplate = observed.PostData,
                ContentType = observed.ContentType,
                Section = section.Length == 0 ? null : section,
                TagId = tagId.Length == 0 ? null : tagId,
                IsFallback = isFallback,
                ObservedAtUtc = observed.ObservedAtUtc,
            };
        }

        public ListRequestTemplate AsFallback(string providerFolderId, DateTimeOffset now)
        {
            return new ListRequestTemplate
            {
                ProviderFolderId = providerFolderId,
                RequestUrl = RequestUrl,
                Method = Method,
                Headers = Headers,
                BodyTemplate = BodyTemplate,
                ContentType = ContentType,
                Section = Section,
                TagId = TagId,
                IsFallback = true,
                ObservedAtUtc = now,
            };
        }

        public string BuildBody(int page)
        {
            if (string.IsNullOrWhiteSpace(BodyTemplate))
            {
                MailComMailListRequest request = MailComMailListRequestBuilder.Create(
                    string.IsNullOrWhiteSpace(Section) ? MailComMailListRequestBuilder.SidebarSection : Section,
                    string.IsNullOrWhiteSpace(TagId) ? MailComMailListRequestBuilder.SidebarTagId : TagId,
                    page,
                    0);
                return MailComJson.Serialize(request);
            }

            if (page == 0)
            {
                return BodyTemplate;
            }

            try
            {
                if (JsonNode.Parse(BodyTemplate) is JsonObject root)
                {
                    if (root["mailboxContext"] is not JsonObject mailboxContext)
                    {
                        mailboxContext = new JsonObject();
                        root["mailboxContext"] = mailboxContext;
                    }

                    mailboxContext["currentPage"] = page;
                    return root.ToJsonString();
                }
            }
            catch (JsonException)
            {
            }

            return BodyTemplate;
        }

        public string BuildUrl(int page, string folderKey, bool conditionPath)
        {
            // The observed URL carries the folder, the paging window, the ordering and a cache buster. The
            // page, the folder and the cache buster are rebuilt for every request so that paging past the
            // first page actually advances and a replay never looks like a cached duplicate.
            //
            // System folders other than the inbox are selected with a base64 condition in the path
            // (condition=mail.folder.id.in:<id>). The observed path names the folder the request was
            // observed on, so it is rebuilt for the folder being requested as well.
            string baseUrl = string.IsNullOrWhiteSpace(RequestUrl) ? MailListUrl : RequestUrl;
            Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? observed);
            string origin = observed?.GetLeftPart(UriPartial.Authority) ?? "https://maillist.mail.com";
            string observedPath = observed?.AbsolutePath ?? MailListPath;
            string path;
            if (conditionPath)
            {
                path = origin + ConditionPathPrefix + FolderCondition(folderKey);
            }
            else
            {
                bool observedCondition = observedPath.StartsWith(ConditionPathPrefix, StringComparison.OrdinalIgnoreCase);
                path = origin + (observedCondition || observedPath.Length == 0 ? MailListPath : observedPath);
            }

            return path
                + "?folderTypeOrId=" + Uri.EscapeDataString(folderKey)
                + "&offset=" + (page * PageSize).ToString(CultureInfo.InvariantCulture)
                + "&amount=" + PageSize.ToString(CultureInfo.InvariantCulture)
                + "&orderBy=" + Uri.EscapeDataString("INTERNALDATE DESC")
                + "&no_cache=" + NoCacheToken();
        }

        private static string FolderCondition(string folderKey)
        {
            string condition = "condition=mail.folder.id.in:" + folderKey;
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(condition)).TrimEnd('=');
        }

        public HttpRequestMessage CreateRequest(string token, string body, string? requestUrl = null)
        {
            HttpRequestMessage request = new(new HttpMethod(string.IsNullOrWhiteSpace(Method) ? "POST" : Method), string.IsNullOrWhiteSpace(requestUrl) ? MailListUrl : requestUrl);
            bool hasAccept = false;
            bool hasUiApp = false;
            bool hasOrigin = false;
            bool hasReferer = false;

            foreach (KeyValuePair<string, string> header in Headers)
            {
                string name = header.Key;
                if (name.StartsWith(':'))
                {
                    continue;
                }

                if (name.Equals("authorization", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cookie", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("content-length", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("host", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("content-type", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("accept-encoding", StringComparison.OrdinalIgnoreCase))
                {
                    // Accept-Encoding is dropped so the provider answers uncompressed; the HTTP client is
                    // not configured to decompress, and copying the browser's value would get br or zstd
                    // bytes back that the JSON parser cannot read.
                    continue;
                }

                if (name.Equals("accept", StringComparison.OrdinalIgnoreCase))
                {
                    hasAccept = true;
                }
                else if (name.Equals("x-ui-app", StringComparison.OrdinalIgnoreCase))
                {
                    hasUiApp = true;
                }
                else if (name.Equals("origin", StringComparison.OrdinalIgnoreCase))
                {
                    hasOrigin = true;
                }
                else if (name.Equals("referer", StringComparison.OrdinalIgnoreCase))
                {
                    hasReferer = true;
                }

                _ = request.Headers.TryAddWithoutValidation(name, header.Value);
            }

            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            if (!hasAccept)
            {
                request.Headers.TryAddWithoutValidation("Accept", MailListAccept);
            }

            if (!hasUiApp)
            {
                request.Headers.TryAddWithoutValidation("X-UI-App", MailListUiApp);
            }

            if (!hasOrigin)
            {
                request.Headers.TryAddWithoutValidation("Origin", WebmailerOrigin);
            }

            if (!hasReferer)
            {
                request.Headers.TryAddWithoutValidation("Referer", WebmailerReferer);
            }

            ByteArrayContent content = new(Encoding.UTF8.GetBytes(body));
            content.Headers.TryAddWithoutValidation("Content-Type", string.IsNullOrWhiteSpace(ContentType) ? MailListContentType : ContentType);
            request.Content = content;
            return request;
        }
    }

    private static ListRequestTemplate CreateDefaultSidebarTemplate()
    {
        return new ListRequestTemplate
        {
            RequestUrl = MailListUrl,
            Method = "POST",
            Headers =
            [
                new KeyValuePair<string, string>("Accept", MailListAccept),
                new KeyValuePair<string, string>("Content-Type", MailListContentType),
                new KeyValuePair<string, string>("Origin", WebmailerOrigin),
                new KeyValuePair<string, string>("Referer", WebmailerReferer),
                new KeyValuePair<string, string>("X-UI-App", MailListUiApp),
            ],
            BodyTemplate = null,
            ContentType = MailListContentType,
            Section = MailComMailListRequestBuilder.SidebarSection,
            TagId = MailComMailListRequestBuilder.SidebarTagId,
            IsFallback = true,
            ObservedAtUtc = DateTimeOffset.UtcNow,
        };
    }
}
