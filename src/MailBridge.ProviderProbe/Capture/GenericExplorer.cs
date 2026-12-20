using System.Globalization;
using MailBridge.ProviderProbe.Logging;
using MailBridge.ProviderProbe.Model;
using Microsoft.Playwright;

namespace MailBridge.ProviderProbe.Capture;

/// <summary>
/// Explores a webmail application generically, by clicking things whose text or attributes match a
/// keyword, and reports what it did.
///
/// Two things about the provider's application shape the implementation.
///
/// Its elements are rendered inside shadow roots, so a script that queries the document finds none of the
/// application's own elements. Playwright's selector engine pierces open shadow roots, so the enumeration
/// uses locators rather than in page scripting.
///
/// Its mailbox is rendered inside an iframe, and a locator does not cross a frame boundary. Every lookup
/// therefore searches the page and each of its frames, and a candidate remembers where it was found.
/// </summary>
internal sealed class GenericExplorer
{
    private static readonly string[] _navigationKeywords =
    [
        "folder", "inbox", "sent", "draft", "trash", "archive", "spam", "junk", "settings", "compose",
    ];

    private static readonly string[] _detailKeywords =
    [
        "raw", ".eml", "download", "original", "source", "attachment", "attach", "save",
    ];

    private static readonly string[] _blockedDetailKeywords =
    [
        "compose", "send", "delete", "remove", "sign out", "signout", "logout", "log out", "settings", "reply", "forward",
    ];

    private const int MaxNavigationActions = 8;
    private const int MaxDetailActions = 5;
    private const int MaxCandidates = 250;

    private const string NavigationSelector = "a[href], button, [role=\"button\"], [role=\"tab\"], [role=\"menuitem\"]";
    private const string DetailSelector = "a[href], button, [role=\"button\"], [role=\"menuitem\"]";
    private const string RowSelector = "tr, li, [role=\"row\"], [class*=\"message\" i], [class*=\"mail-item\" i], [class*=\"mailrow\" i], [class*=\"entry\" i], a[href*=\"/mail/\" i]";
    private const string MessageRowSelector = "[data-message-id], [data-mail-id], [data-item-id], [class*=\"message-row\" i], [class*=\"mail-row\" i], [class*=\"messageitem\" i], tr[class*=\"message\" i], li[class*=\"message\" i], [class*=\"mail-item\" i]";

    private static readonly HashSet<string> _ignoredRowLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "inbox", "sent", "drafts", "trash", "compose", "settings", "search", "archive", "spam", "junk",
        "posteingang", "gesendet", "entw\u00fcrfe", "papierkorb", "spamverdacht", "gel\u00f6scht",
    };

    /// <summary>
    /// Explores the application and returns what it managed to do.
    /// </summary>
    public async Task<ExplorationSummary> ExploreAsync(IPage page, string fallbackUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);

        List<string> actions = [];
        HashSet<string> visitedNavigation = new(StringComparer.Ordinal);
        int navigationActions = 0;

        bool messageOpened = false;
        int detailActions = 0;

        // The mailbox is opened and a message is read first. The navigation phase that follows moves
        // around the application and can change the page under the explorer, so the part that matters most
        // happens while the page is still the one the login left behind.
        if (!await PageSignals.IsLoginFormVisibleAsync(page, cancellationToken).ConfigureAwait(false))
        {
            await TryOpenInboxAsync(page, cancellationToken).ConfigureAwait(false);

            for (int attempt = 0; attempt < 3 && !messageOpened; attempt++)
            {
                (string? rowSelector, int? rowRoot, int? rowIndex) = await FindMessageRowAsync(page, cancellationToken).ConfigureAwait(false);
                if (rowSelector is null || rowRoot is null || rowIndex is null)
                {
                    continue;
                }

                if (await ClickMessageRowAsync(page, rowSelector, rowRoot.Value, rowIndex.Value, cancellationToken).ConfigureAwait(false))
                {
                    messageOpened = true;
                    actions.Add("message: row " + rowIndex.Value.ToString(CultureInfo.InvariantCulture));
                    await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (messageOpened)
        {
            HashSet<string> visitedDetail = new(StringComparer.Ordinal);
            for (int step = 0; step < MaxDetailActions; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await PageSignals.IsLoginFormVisibleAsync(page, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                List<Candidate> candidates = await EnumerateDetailAsync(page, cancellationToken).ConfigureAwait(false);
                Candidate? next = FirstUnvisited(candidates, visitedDetail);
                if (next is null)
                {
                    break;
                }

                visitedDetail.Add(next.Key);
                string urlBefore = PageSignals.SafeUrl(page);
                if (!await ClickAsync(page, DetailSelector, next.Root, next.Index, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                detailActions++;
                actions.Add("detail: " + next.Display);
                await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
                string urlAfter = PageSignals.SafeUrl(page);
                if (!string.Equals(urlBefore, urlAfter, StringComparison.Ordinal))
                {
                    await ReturnToAsync(page, urlBefore, fallbackUrl, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        for (int step = 0; step < MaxNavigationActions; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<Candidate> candidates = await EnumerateAsync(page, NavigationSelector, _navigationKeywords, cancellationToken).ConfigureAwait(false);
            ProbeLog.Info("Explorer", "Navigation candidates: " + candidates.Count.ToString(CultureInfo.InvariantCulture)
                + (candidates.Count == 0 ? string.Empty : " (" + string.Join(" | ", candidates.Select(static c => c.Display)) + ")"));
            Candidate? next = FirstUnvisited(candidates, visitedNavigation);
            if (next is null)
            {
                break;
            }

            visitedNavigation.Add(next.Key);
            string urlBefore = PageSignals.SafeUrl(page);
            if (!await ClickAsync(page, NavigationSelector, next.Root, next.Index, cancellationToken).ConfigureAwait(false))
            {
                ProbeLog.Debug("Explorer", "Navigation candidate could not be clicked: " + next.Display);
                continue;
            }

            navigationActions++;
            actions.Add("nav: " + next.Display);
            await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
            string urlAfter = PageSignals.SafeUrl(page);
            if (!string.Equals(urlBefore, urlAfter, StringComparison.Ordinal))
            {
                await ReturnToAsync(page, urlBefore, fallbackUrl, cancellationToken).ConfigureAwait(false);
            }

            if (await PageSignals.IsLoginFormVisibleAsync(page, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }



        return new ExplorationSummary(navigationActions, messageOpened, detailActions, actions);
    }

    private static Candidate? FirstUnvisited(List<Candidate> candidates, HashSet<string> visited)
    {
        foreach (Candidate candidate in candidates)
        {
            if (!visited.Contains(candidate.Key))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Enumerates the elements matching a selector in the page and in each of its frames, keeping the ones
    /// whose text, href, label, id or class mentions one of the keywords.
    /// </summary>
    private static async Task<List<Candidate>> EnumerateAsync(IPage page, string selector, string[] keywords, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<Candidate> candidates = [];

        IReadOnlyList<Root> roots = Roots(page);
        for (int rootIndex = 0; rootIndex < roots.Count; rootIndex++)
        {
            try
            {
                ILocator locator = roots[rootIndex].Locator(selector);
                int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), MaxCandidates);

                for (int index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ILocator item = locator.Nth(index);
                    if (!await item.IsVisibleAsync().ConfigureAwait(false))
                    {
                        continue;
                    }

                    string text = await SafeTextAsync(item).ConfigureAwait(false);
                    string href = await SafeAttributeAsync(item, "href").ConfigureAwait(false);
                    string aria = await SafeAttributeAsync(item, "aria-label").ConfigureAwait(false);
                    string title = await SafeAttributeAsync(item, "title").ConfigureAwait(false);
                    string id = await SafeAttributeAsync(item, "id").ConfigureAwait(false);
                    string className = await SafeAttributeAsync(item, "class").ConfigureAwait(false);

                    // The id and the class count too. Plenty of applications label an action only in its
                    // markup and leave the control with no text of its own.
                    string haystack = (text + " " + href + " " + aria + " " + title + " " + id + " " + className).ToLowerInvariant();
                    if (!keywords.Any(keyword => haystack.Contains(keyword, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    string display = text.Length > 0 ? text : (href.Length > 0 ? href : (aria.Length > 0 ? aria : id));
                    if (display.Length > 80)
                    {
                        display = display[..80];
                    }

                    candidates.Add(new Candidate(rootIndex, index, (text + "|" + href).ToLowerInvariant(), display.Length == 0 ? "(unlabelled)" : display));
                }
            }
            catch (PlaywrightException)
            {
            }
            catch (TimeoutException)
            {
            }
        }

        return candidates;
    }

    private static async Task<List<Candidate>> EnumerateDetailAsync(IPage page, CancellationToken cancellationToken)
    {
        List<Candidate> candidates = await EnumerateAsync(page, DetailSelector, _detailKeywords, cancellationToken).ConfigureAwait(false);
        List<Candidate> filtered = [];
        foreach (Candidate candidate in candidates)
        {
            string haystack = candidate.Display.ToLowerInvariant();
            if (_blockedDetailKeywords.Any(keyword => haystack.Contains(keyword, StringComparison.Ordinal)))
            {
                continue;
            }

            filtered.Add(candidate);
        }

        return filtered;
    }

    /// <summary>
    /// Finds the first element that looks like a message row, in the page or in any frame.
    /// </summary>
    private static async Task<(string? Selector, int? Root, int? Index)> FindMessageRowAsync(IPage page, CancellationToken cancellationToken)
    {
        (int? root, int? index) = await FirstVisibleRowAsync(page, MessageRowSelector, 8, cancellationToken).ConfigureAwait(false);
        ProbeLog.Info("Explorer", "Row search (message markup): " + (index is null ? "none" : "frame " + root!.Value.ToString(CultureInfo.InvariantCulture) + ", row " + index.Value.ToString(CultureInfo.InvariantCulture)));
        if (index is not null)
        {
            return (MessageRowSelector, root, index);
        }

        (int? broadRoot, int? broadIndex) = await FirstVisibleRowAsync(page, RowSelector, 25, cancellationToken).ConfigureAwait(false);
        ProbeLog.Info("Explorer", "Row search (broad): " + (broadIndex is null ? "none" : "frame " + broadRoot!.Value.ToString(CultureInfo.InvariantCulture) + ", row " + broadIndex.Value.ToString(CultureInfo.InvariantCulture)));
        return broadIndex is null ? (null, null, null) : (RowSelector, broadRoot, broadIndex);
    }

    private static async Task<(int? Root, int? Index)> FirstVisibleRowAsync(IPage page, string selector, int minimumLength, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<Root> roots = Roots(page);

        for (int rootIndex = 0; rootIndex < roots.Count; rootIndex++)
        {
            try
            {
                ILocator locator = roots[rootIndex].Locator(selector);
                int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), MaxCandidates);
                for (int index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ILocator item = locator.Nth(index);
                    if (!await item.IsVisibleAsync().ConfigureAwait(false))
                    {
                        continue;
                    }

                    string text = await SafeTextAsync(item).ConfigureAwait(false);
                    string collapsed = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
                    if (collapsed.Length < minimumLength)
                    {
                        continue;
                    }

                    if (_ignoredRowLabels.Contains(collapsed))
                    {
                        continue;
                    }

                    return (rootIndex, index);
                }
            }
            catch (PlaywrightException)
            {
            }
            catch (TimeoutException)
            {
            }
        }

        return (null, null);
    }

    /// <summary>
    /// Opens the mailbox. The application opens on a navigation menu rather than on the mailbox, so the
    /// mailbox has to be opened before there is anything to explore. The main navigation comes first, then
    /// the folder entries, then a plain text search as a last resort.
    /// </summary>
    private static async Task TryOpenInboxAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (string word in new[] { "Email", "Mail", "E-mail" })
        {
            if (await ClickMatchingAsync(page, new[] { "button.nav-main-item", "button.nav-menu-item", "button.nav-fallback-item" }, word, cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(2500, cancellationToken).ConfigureAwait(false);
                break;
            }
        }

        foreach (string word in new[] { "INBOX", "Posteingang", "Inbox", "Eingang" })
        {
            if (await ClickMatchingAsync(page, new[] { "button.nav-menu-item", "button.nav-main-item", "button.nav-fallback-item", "[role=\"menuitem\"]", "[class*=\"folder\" i]" }, word, cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(2500, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        foreach (string word in new[] { "INBOX", "Posteingang", "Inbox", "Eingang" })
        {
            // Only actionable elements. A container that merely contains the text matches the same query and,
            // in document order, the container comes first, so clicking it would do nothing: the handler is
            // on the control inside it.
            if (await ClickMatchingAsync(page, new[] { "a[href]", "button", "[role=\"menuitem\"]", "[role=\"tab\"]" }, word, cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(2500, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>
    /// Clicks the first visible element of one of the given selectors whose text mentions the word, in the
    /// page or in any frame.
    /// </summary>
    private static async Task<bool> ClickMatchingAsync(IPage page, string[] selectors, string word, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<Root> roots = Roots(page);

        foreach (Root root in roots)
        {
            foreach (string selector in selectors)
            {
                try
                {
                    ILocator locator = root.Locator(selector + ":has-text(\"" + word + "\")");
                    int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), 20);
                    for (int index = 0; index < count; index++)
                    {
                        ILocator item = locator.Nth(index);
                        if (!await item.IsVisibleAsync().ConfigureAwait(false))
                        {
                            continue;
                        }

                        await item.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                        ProbeLog.Info("Explorer", "Clicked " + selector + " matching '" + word + "'.");
                        return true;
                    }
                }
                catch (PlaywrightException)
                {
                }
                catch (TimeoutException)
                {
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Opens a message row. The clickable part of a row is usually a link or a button inside it, so the
    /// descendant is preferred and the row itself is the fallback.
    /// </summary>
    private static async Task<bool> ClickMessageRowAsync(IPage page, string selector, int root, int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            IReadOnlyList<Root> roots = Roots(page);
            if (root >= roots.Count)
            {
                return false;
            }

            ILocator row = roots[root].Locator(selector).Nth(index);
            ILocator actionable = row.Locator("a[href], button, [role=\"button\"]");
            if (await actionable.CountAsync().ConfigureAwait(false) > 0)
            {
                await actionable.First.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                return true;
            }

            await row.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
            return true;
        }
        catch (PlaywrightException)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static async Task<bool> ClickAsync(IPage page, string selector, int root, int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            IReadOnlyList<Root> roots = Roots(page);
            if (root >= roots.Count)
            {
                return false;
            }

            ILocator item = roots[root].Locator(selector).Nth(index);
            await item.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
            return true;
        }
        catch (PlaywrightException)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static async Task<string> SafeTextAsync(ILocator item)
    {
        try
        {
            string value = await item.InnerTextAsync().ConfigureAwait(false);
            return (value ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        }
        catch (PlaywrightException)
        {
            return string.Empty;
        }
        catch (TimeoutException)
        {
            return string.Empty;
        }
    }

    private static async Task<string> SafeAttributeAsync(ILocator item, string name)
    {
        try
        {
            return (await item.GetAttributeAsync(name).ConfigureAwait(false)) ?? string.Empty;
        }
        catch (PlaywrightException)
        {
            return string.Empty;
        }
        catch (TimeoutException)
        {
            return string.Empty;
        }
    }

    private static async Task WaitForQuietAsync(IPage page, CancellationToken cancellationToken)
    {
        try
        {
            await page.WaitForTimeoutAsync(700).ConfigureAwait(false);
        }
        catch (PlaywrightException)
        {
        }
    }

    private static async Task ReturnToAsync(IPage page, string url, string fallbackUrl, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string target = url.Length > 0 ? url : fallbackUrl;
        if (target.Length == 0)
        {
            return;
        }

        try
        {
            await page.GotoAsync(target, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 }).ConfigureAwait(false);
            await Task.Delay(700, cancellationToken).ConfigureAwait(false);
        }
        catch (PlaywrightException)
        {
            ProbeLog.Debug("Explorer", "Could not return to " + target);
        }
        catch (TimeoutException)
        {
        }
    }

    /// <summary>
    /// A candidate element, and the frame it was found in.
    /// </summary>
    private sealed record Candidate(int Root, int Index, string Key, string Display);

    /// <summary>
    /// A place a locator can be rooted: the page itself, or one of its frames.
    /// </summary>
    private sealed record Root(IPage? Page, IFrame? Frame)
    {
        public ILocator Locator(string selector)
        {
            return Page is not null ? Page.Locator(selector) : Frame!.Locator(selector);
        }
    }

    private static IReadOnlyList<Root> Roots(IPage page)
    {
        List<Root> roots = [new(page, null)];
        foreach (IFrame frame in page.Frames)
        {
            // The main frame is included in the frame list, and the page is already the first root, so it is
            // skipped here. Otherwise every element in the page would be found twice.
            if (frame == page.MainFrame)
            {
                continue;
            }

            roots.Add(new Root(null, frame));
        }

        return roots;
    }
}
