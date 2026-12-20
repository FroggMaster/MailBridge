using System.Globalization;
using MailBridge.ProviderProbe.Logging;

using MailBridge.ProviderProbe.Model;
using Microsoft.Playwright;

namespace MailBridge.ProviderProbe.Capture;

/// <summary>
/// Explores a webmail application generically, by clicking things whose text or attributes match a
/// keyword, and reports what it did.
///
/// The enumeration uses Playwright locators rather than a script that queries the document. That is not a
/// style choice. The provider's webmail renders inside shadow roots, so a query of the document finds
/// none of the application's elements, while Playwright's own selector engine pierces open shadow roots.
/// An earlier version of this class used in page scripting and silently found nothing against the real
/// application.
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
    /// <param name="page">The page to explore.</param>
    /// <param name="fallbackUrl">The URL to return to if an action navigates away.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<ExplorationSummary> ExploreAsync(IPage page, string fallbackUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);

        List<string> actions = [];
        HashSet<string> visitedNavigation = new(StringComparer.Ordinal);
        int navigationActions = 0;

        for (int step = 0; step < MaxNavigationActions; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<Candidate> candidates = await EnumerateAsync(page, NavigationSelector, _navigationKeywords, cancellationToken).ConfigureAwait(false);
            Candidate? next = FirstUnvisited(candidates, visitedNavigation);
            if (next is null)
            {
                break;
            }

            visitedNavigation.Add(next.Key);
            string urlBefore = PageSignals.SafeUrl(page);
            if (!await ClickAsync(page, NavigationSelector, next.Index, cancellationToken).ConfigureAwait(false))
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

        bool messageOpened = false;
        int detailActions = 0;

        if (!await PageSignals.IsLoginFormVisibleAsync(page, cancellationToken).ConfigureAwait(false))
        {
            (string? rowSelector, int? rowIndex) = await FindMessageRowAsync(page, cancellationToken).ConfigureAwait(false);
            if (rowIndex is null && await TryOpenInboxAsync(page, cancellationToken).ConfigureAwait(false))
            {
                (rowSelector, rowIndex) = await FindMessageRowAsync(page, cancellationToken).ConfigureAwait(false);
            }

            if (rowSelector is not null
                && rowIndex is not null
                && await ClickMessageRowAsync(page, rowSelector, rowIndex.Value, cancellationToken).ConfigureAwait(false))
            {
                messageOpened = true;
                actions.Add("message: row " + rowIndex.Value.ToString(CultureInfo.InvariantCulture));
                await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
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
                if (!await ClickAsync(page, DetailSelector, next.Index, cancellationToken).ConfigureAwait(false))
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
    /// Enumerates the elements matching a selector, keeping the ones whose text, href or label mentions
    /// one of the keywords.
    /// </summary>
    private static async Task<List<Candidate>> EnumerateAsync(IPage page, string selector, string[] keywords, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<Candidate> candidates = [];
        try
        {
            ILocator locator = page.Locator(selector);
            int count = await locator.CountAsync().ConfigureAwait(false);
            count = Math.Min(count, MaxCandidates);

            for (int index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ILocator item = locator.Nth(index);
                if (!await item.IsVisibleAsync().ConfigureAwait(false))
                {
                    continue;
                }

                string text = await SafeTextAsync(item, "innerText").ConfigureAwait(false);
                string href = await SafeAttributeAsync(item, "href").ConfigureAwait(false);
                string aria = await SafeAttributeAsync(item, "aria-label").ConfigureAwait(false);
                string title = await SafeAttributeAsync(item, "title").ConfigureAwait(false);
                string id = await SafeAttributeAsync(item, "id").ConfigureAwait(false);
                string className = await SafeAttributeAsync(item, "class").ConfigureAwait(false);

                // The id and the class count too. Plenty of applications label an action only in its markup
                // and leave it with no text and no label of its own.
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

                candidates.Add(new Candidate(index, (text + "|" + href).ToLowerInvariant(), display.Length == 0 ? "(unlabelled)" : display));
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (TimeoutException)
        {
        }

        return candidates;
    }

    private static async Task<List<Candidate>> EnumerateDetailAsync(IPage page, CancellationToken cancellationToken)
    {
        List<Candidate> candidates = await EnumerateAsync(page, DetailSelector, _detailKeywords, cancellationToken).ConfigureAwait(false);
        ProbeLog.Debug("Explorer", "Detail candidates: " + candidates.Count.ToString(CultureInfo.InvariantCulture)
            + (candidates.Count == 0 ? string.Empty : " (" + string.Join(", ", candidates.Select(static c => c.Display)) + ")"));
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
    /// Finds the first element that looks like a message row.
    /// </summary>
    private static async Task<(string? Selector, int? Index)> FindMessageRowAsync(IPage page, CancellationToken cancellationToken)
    {
        int? narrow = await FirstVisibleRowAsync(page, MessageRowSelector, 8, cancellationToken).ConfigureAwait(false);

        if (narrow is not null)
        {
            return (MessageRowSelector, narrow);
        }

        int? broad = await FirstVisibleRowAsync(page, RowSelector, 25, cancellationToken).ConfigureAwait(false);
        return broad is null ? (null, null) : (RowSelector, broad);
    }

    /// <summary>
    /// Tries to open the inbox, which is where the messages are.
    /// </summary>
    /// <summary>
    /// Returns the index of the first visible row that looks like a message rather than a folder.
    /// </summary>
    private static async Task<int?> FirstVisibleRowAsync(IPage page, string selector, int minimumLength, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ILocator locator = page.Locator(selector);
            int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), MaxCandidates);
            for (int index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ILocator item = locator.Nth(index);
                if (!await item.IsVisibleAsync().ConfigureAwait(false))
                {
                    continue;
                }

                string text = await SafeTextAsync(item, "innerText").ConfigureAwait(false);
                string collapsed = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
                if (collapsed.Length < minimumLength)
                {
                    continue;
                }

                if (_ignoredRowLabels.Contains(collapsed))
                {
                    continue;
                }

                return index;
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (TimeoutException)
        {
        }

        return null;
    }
    private static async Task<bool> TryOpenInboxAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (string keyword in new[] { "INBOX", "Posteingang", "Inbox" })
        {
            try
            {
                // Only actionable elements. A container that merely contains the text matches the same
                // query, and in document order the container comes first, so clicking it would do nothing:
                // the handler is on the control inside it.
                ILocator locator = page.Locator("a[href]:has-text(\"" + keyword + "\"), button:has-text(\"" + keyword + "\"), [role=\"menuitem\"]:has-text(\"" + keyword + "\"), [role=\"tab\"]:has-text(\"" + keyword + "\")");
                int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), 20);
                for (int index = 0; index < count; index++)
                {
                    ILocator item = locator.Nth(index);
                    if (!await item.IsVisibleAsync().ConfigureAwait(false))
                    {
                        continue;
                    }

                    await item.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                    await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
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

        return false;
    }

    /// <summary>
    /// Opens a message row. The clickable part of a row is usually a link or a button inside it, so the
    /// descendant is preferred and the row itself is the fallback.
    /// </summary>
    private static async Task<bool> ClickMessageRowAsync(IPage page, string selector, int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ILocator row = page.Locator(selector).Nth(index);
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
    private static async Task<bool> ClickAsync(IPage page, string selector, int index, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ILocator item = page.Locator(selector).Nth(index);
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

    private static async Task<string> SafeTextAsync(ILocator item, string what)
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

    private sealed record Candidate(int Index, string Key, string Display);
}
