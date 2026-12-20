using System.Globalization;
using MailBridge.ProviderProbe.Logging;
using MailBridge.ProviderProbe.Model;
using Microsoft.Playwright;

namespace MailBridge.ProviderProbe.Capture;

/// <summary>
/// Provider agnostic post-login explorer. It never assumes specific selectors: it enumerates visible links
/// and buttons whose text, href, aria-label or title match generic mail keywords, clicks them one at a
/// time, then tries to open the first visible message row and click raw or attachment controls inside it.
/// Every action is best effort and bounded by small caps.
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

    private const string NavigationCandidatesScript = """
        (keywords) => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          const results = [];
          const seen = new Set();
          document.querySelectorAll('[data-mbprobe-nav]').forEach((el) => el.removeAttribute('data-mbprobe-nav'));
          let index = 0;
          for (const el of document.querySelectorAll('a[href], button, [role="button"], input[type="submit"], input[type="button"]')) {
            if (!isVisible(el) || el.disabled) { continue; }
            const text = ((el.innerText || el.value || '') + '').replace(/\s+/g, ' ').trim().slice(0, 80);
            const href = (el.getAttribute('href') || '').trim();
            const aria = (el.getAttribute('aria-label') || el.getAttribute('title') || '').trim();
            const haystack = (text + ' ' + href + ' ' + aria).toLowerCase();
            if (!keywords.some((keyword) => haystack.includes(keyword))) { continue; }
            if (/^javascript:/i.test(href)) { continue; }
            // Stay inside the provider's own application. A link to another origin is a different
            // service, not a mailbox folder, and following it wastes requests and pollutes the
            // endpoint inventory with unrelated hosts.
            if (href && !href.startsWith('#')) {
              try {
                const target = new URL(href, window.location.href);
                if (target.origin !== window.location.origin) { continue; }
              } catch (error) {
                // An unparseable href is skipped rather than followed.
                continue;
              }
            }
            const key = (text.toLowerCase() + '|' + href.toLowerCase()).slice(0, 160);
            if (seen.has(key)) { continue; }
            seen.add(key);
            el.setAttribute('data-mbprobe-nav', String(index));
            results.push([String(index), key, (text || href || aria || 'element').slice(0, 80)]);
            index++;
          }
          return results;
        }
        """;

    private const string MessageRowScript = """
        () => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          document.querySelectorAll('[data-mbprobe-msg]').forEach((el) => el.removeAttribute('data-mbprobe-msg'));
          const inNavigation = (el) => el.closest('nav, aside, [role="navigation"], [role="banner"], [role="contentinfo"]') !== null;
          const selectors = [
            '[data-message-id]', '[data-mail-id]', '[data-item-id]',
            '[class*="message-row" i]', '[class*="mail-row" i]', '[class*="messageitem" i]',
            'tr[class*="message" i]', 'li[class*="message" i]', 'tr', '[role="row"]',
            'a[href*="/message" i]', 'a[href*="/mail" i]', 'a[href*="/read" i]'
          ];
          const ignored = new Set(['inbox', 'sent', 'drafts', 'trash', 'compose', 'settings', 'search', 'archive', 'spam', 'junk']);
          for (const selector of selectors) {
            for (const el of document.querySelectorAll(selector)) {
              if (!isVisible(el) || inNavigation(el)) { continue; }
              const text = ((el.innerText || '') + '').replace(/\s+/g, ' ').trim();
              if (text.length < 3) { continue; }
              if (ignored.has(text.toLowerCase())) { continue; }
              let target = el;
              if (!el.matches('a, button, [role="button"]')) {
                const inner = el.querySelector('a, button, [role="button"]');
                if (inner) { target = inner; }
              }
              target.setAttribute('data-mbprobe-msg', '1');
              return text.slice(0, 80);
            }
          }
          return null;
        }
        """;

    private const string DetailCandidatesScript = """
        (args) => {
          const keywords = args.keywords || [];
          const blocked = args.blocked || [];
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          const results = [];
          const seen = new Set();
          document.querySelectorAll('[data-mbprobe-detail]').forEach((el) => el.removeAttribute('data-mbprobe-detail'));
          let index = 0;
          for (const el of document.querySelectorAll('a[href], button, [role="button"]')) {
            if (!isVisible(el) || el.disabled) { continue; }
            const text = ((el.innerText || el.value || '') + '').replace(/\s+/g, ' ').trim().slice(0, 80);
            const href = (el.getAttribute('href') || '').trim();
            const aria = (el.getAttribute('aria-label') || el.getAttribute('title') || '').trim();
            const download = el.getAttribute('download') || '';
            const haystack = (text + ' ' + href + ' ' + aria + ' ' + download).toLowerCase();
            if (!keywords.some((keyword) => haystack.includes(keyword))) { continue; }
            if (blocked.some((keyword) => haystack.includes(keyword))) { continue; }
            if (/^javascript:/i.test(href)) { continue; }
            const key = (text.toLowerCase() + '|' + href.toLowerCase()).slice(0, 160);
            if (seen.has(key)) { continue; }
            seen.add(key);
            el.setAttribute('data-mbprobe-detail', String(index));
            results.push([String(index), key, (text || href || aria || 'element').slice(0, 80)]);
            index++;
          }
          return results;
        }
        """;

    public async Task<ExplorationSummary> ExploreAsync(IPage page, string fallbackUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);

        List<string> actions = [];
        HashSet<string> visitedNavigation = new(StringComparer.Ordinal);
        int navigationActions = 0;

        for (int step = 0; step < MaxNavigationActions; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<Candidate> candidates = await EnumerateAsync(page, NavigationCandidatesScript, _navigationKeywords, cancellationToken).ConfigureAwait(false);
            Candidate? next = FirstUnvisited(candidates, visitedNavigation);
            if (next is null)
            {
                break;
            }

            visitedNavigation.Add(next.Key);
            string urlBefore = PageSignals.SafeUrl(page);
            if (!await ClickTaggedAsync(page, "data-mbprobe-nav", next.Index.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false))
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
            string? messageLabel = await TagFirstMessageRowAsync(page, cancellationToken).ConfigureAwait(false);
            if (messageLabel is null && await TryOpenInboxAsync(page, cancellationToken).ConfigureAwait(false))
            {
                messageLabel = await TagFirstMessageRowAsync(page, cancellationToken).ConfigureAwait(false);
            }

            if (messageLabel is not null && await ClickTaggedAsync(page, "data-mbprobe-msg", "1").ConfigureAwait(false))
            {
                messageOpened = true;
                actions.Add("message: " + messageLabel);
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
                if (!await ClickTaggedAsync(page, "data-mbprobe-detail", next.Index.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false))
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

    private static async Task<List<Candidate>> EnumerateAsync(
        IPage page,
        string script,
        string[] keywords,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string[][]? rows = await page.EvaluateAsync<string[][]>(script, keywords).ConfigureAwait(false);
            return ParseCandidates(rows);
        }
        catch (PlaywrightException)
        {
            return [];
        }
        catch (TimeoutException)
        {
            return [];
        }
    }

    private static async Task<List<Candidate>> EnumerateDetailAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string[][]? rows = await page.EvaluateAsync<string[][]>(
                DetailCandidatesScript,
                new { keywords = _detailKeywords, blocked = _blockedDetailKeywords }).ConfigureAwait(false);
            return ParseCandidates(rows);
        }
        catch (PlaywrightException)
        {
            return [];
        }
        catch (TimeoutException)
        {
            return [];
        }
    }

    private static List<Candidate> ParseCandidates(string[][]? rows)
    {
        List<Candidate> candidates = [];
        if (rows is null)
        {
            return candidates;
        }

        foreach (string[] row in rows)
        {
            if (row.Length < 3)
            {
                continue;
            }

            if (!int.TryParse(row[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            {
                continue;
            }

            candidates.Add(new Candidate(index, row[1] ?? string.Empty, row[2] ?? string.Empty));
        }

        return candidates;
    }

    private static async Task<string?> TagFirstMessageRowAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string? label = await page.EvaluateAsync<string>(MessageRowScript).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(label) ? null : label;
        }
        catch (PlaywrightException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static async Task<bool> TryOpenInboxAsync(IPage page, CancellationToken cancellationToken)
    {
        List<Candidate> candidates = await EnumerateAsync(page, NavigationCandidatesScript, _navigationKeywords, cancellationToken).ConfigureAwait(false);
        foreach (Candidate candidate in candidates)
        {
            bool isInbox = candidate.Display.Contains("inbox", StringComparison.OrdinalIgnoreCase)
                || candidate.Key.Contains("inbox", StringComparison.OrdinalIgnoreCase);
            if (!isInbox)
            {
                continue;
            }

            if (!await ClickTaggedAsync(page, "data-mbprobe-nav", candidate.Index.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false))
            {
                continue;
            }

            await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private static async Task<bool> ClickTaggedAsync(IPage page, string attribute, string value)
    {
        try
        {
            ILocator locator = page.Locator("[" + attribute + "=\"" + value + "\"]").First;
            if (await locator.CountAsync().ConfigureAwait(false) == 0)
            {
                return false;
            }

            if (!await locator.IsVisibleAsync().ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                await locator.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The click may have landed before navigation or rendering stalled; treat it as attempted.
                return true;
            }
            catch (PlaywrightException ex)
            {
                ProbeLog.Debug("Explorer", "Click failed for [" + attribute + "=\"" + value + "\"]: " + ex.Message);
                return false;
            }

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

    private static async Task WaitForQuietAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 4000 }).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (PlaywrightException)
        {
        }

        await Task.Delay(350, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReturnToAsync(IPage page, string targetUrl, string fallbackUrl, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string target = string.IsNullOrEmpty(targetUrl) ? fallbackUrl : targetUrl;
        try
        {
            await page.GoBackAsync(new PageGoBackOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 6000,
            }).ConfigureAwait(false);
        }
        catch (PlaywrightException)
        {
        }
        catch (TimeoutException)
        {
        }

        await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
        string current = PageSignals.SafeUrl(page);
        if (!string.Equals(current, target, StringComparison.Ordinal) && !string.IsNullOrEmpty(target))
        {
            try
            {
                await page.GotoAsync(target, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 10000,
                }).ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }
            catch (TimeoutException)
            {
            }

            await WaitForQuietAsync(page, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record Candidate(int Index, string Key, string Display);
}
