using System.ComponentModel;
using System.Diagnostics;
using MailBridge.ProviderProbe.Model;
using MailBridge.ProviderProbe.Security;
using Microsoft.Playwright;

namespace MailBridge.ProviderProbe.Capture;

internal sealed record ChallengeDetection(bool Detected, IReadOnlyList<string> Reasons);

internal sealed record LoginState(bool LoggedIn, bool PasswordFieldVisible, bool NewSessionCookie, string Url, IReadOnlyList<string> Markers);

/// <summary>
/// Generic page state detection used by the live capture flow. Nothing here knows provider specific
/// selectors: challenge and login markers are visible-text, visible-element and URL heuristics.
/// </summary>
internal static class PageSignals
{
    private const string ChallengeScript = """
        () => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          const reasons = [];
          const url = (window.location.href || '').toLowerCase();
          const urlMatch = url.match(/(challenge|mfa|captcha|two-factor|2fa|verify|otp|totp|security-check)/);
          if (urlMatch) { reasons.push('url:' + urlMatch[1]); }
          const bodyText = (document.body && document.body.innerText ? document.body.innerText : '').toLowerCase();
          const phrases = ['captcha', 'verification code', 'verify your identity', 'two-factor', 'two factor', 'authenticator', 'enter the code', 'security check', 'confirm your identity', 'one-time code'];
          // A phrase on its own is not a challenge. A single page application keeps its dialog templates
          // mounted, so the words "enter the code" stay in the rendered text long after the second factor
          // has been completed. A phrase only counts when the page is also asking for something, that is,
          // when a visible input wants a password, a code or a token.
          const asksForSomething = Array.from(document.querySelectorAll('input')).some((input) => {
            if (!isVisible(input)) { return false; }
            const hint = ((input.getAttribute('name') || '') + ' ' + (input.getAttribute('id') || '') + ' ' + (input.getAttribute('placeholder') || '') + ' ' + (input.getAttribute('autocomplete') || '') + ' ' + (input.getAttribute('aria-label') || '')).toLowerCase();
            const type = (input.getAttribute('type') || 'text').toLowerCase();
            return type === 'password' || /(^|[^a-z])(code|otp|token|pin|mfa)([^a-z]|$)/.test(hint);
          });
          for (const phrase of phrases) {
            if (bodyText.includes(phrase) && asksForSomething) { reasons.push('text:' + phrase); }
          }
          for (const frame of document.querySelectorAll('iframe')) {
            if (!isVisible(frame)) { continue; }
            const source = ((frame.getAttribute('src') || '') + ' ' + (frame.getAttribute('title') || '')).toLowerCase();
            if (/(captcha|recaptcha|hcaptcha|turnstile|challenge)/.test(source)) { reasons.push('challenge-iframe'); break; }
          }
          for (const el of document.querySelectorAll('[class*="captcha" i], [id*="captcha" i], [class*="challenge" i], [id*="challenge" i]')) {
            if (isVisible(el)) { reasons.push('challenge-element'); break; }
          }
          return reasons.slice(0, 4);
        }
        """;

    private const string LoginStateScript = """
        (initialUrl) => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          const markers = [];
          let passwordVisible = false;
          for (const input of document.querySelectorAll('input[type="password"]')) {
            if (isVisible(input)) { passwordVisible = true; break; }
          }
          markers.push(passwordVisible ? 'password-visible' : 'password-absent');
          const url = window.location.href || '';
          let urlChanged = false;
          let originChanged = false;
          try {
            const before = new URL(initialUrl);
            const current = new URL(url);
            const normalize = (path) => path.replace(/\/+$/, '');
            originChanged = before.origin !== current.origin;
            urlChanged = originChanged || normalize(before.pathname) !== normalize(current.pathname) || before.search !== current.search;
          } catch (error) {
            urlChanged = url !== initialUrl;
          }
          markers.push(urlChanged ? 'url-changed' : 'url-same');
          markers.push(originChanged ? 'origin-changed' : 'origin-same');
          // Word boundary matching, not substring matching. A plain substring match is not good enough:
          // "sent" appears inside "consent", and every page with a cookie consent wall contains it.
          const hasWord = (haystack, needle) => {
            const escaped = needle.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            return new RegExp('(^|[^a-z0-9])' + escaped + '([^a-z0-9]|$)').test(haystack);
          };
          // Match on visible interactive elements only. Matching the whole body text is far too loose:
          // a marketing landing page mentions inboxes and drafts, and that is not a mailbox.
          const strongMarkers = ['sign out', 'log out', 'signout', 'logout', 'compose', 'mailbox', 'new message'];
          const weakMarkers = ['inbox', 'sent', 'drafts', 'folders', 'archive', 'spam', 'trash'];
          const nodes = Array.from(document.querySelectorAll('a[href], button, [role="button"], [role="menuitem"], [role="tab"], li, [class*="folder" i], [class*="mailbox" i]'));
          let strong = 0;
          let weak = 0;
          for (const el of nodes) {
            if (!isVisible(el) || el.disabled) { continue; }
            const text = ((el.innerText || '') + '').replace(/\s+/g, ' ').trim();
            // A container's text describes many things at once, so only short, specific labels count.
            if (text.length === 0 || text.length > 60) { continue; }
            const label = ((el.getAttribute('aria-label') || '') + ' ' + (el.getAttribute('title') || '')).toLowerCase();
            const haystack = text.toLowerCase() + ' ' + label;
            for (const marker of strongMarkers) {
              if (hasWord(haystack, marker)) { markers.push('strong:' + marker); strong++; }
            }
            for (const marker of weakMarkers) {
              if (hasWord(haystack, marker)) { markers.push('weak:' + marker); weak++; }
            }
          }
          markers.push('strong-count:' + strong);
          markers.push('weak-count:' + weak);
          return markers;
        }
        """;

    private const string PasswordVisibleScript = """
        () => {
          const isVisible = (el) => {
            if (!el) { return false; }
            const rect = el.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) { return false; }
            const style = window.getComputedStyle(el);
            return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
          };
          for (const input of document.querySelectorAll('input[type="password"]')) {
            if (isVisible(input)) { return true; }
          }
          return false;
        }
        """;

    public static async Task<ChallengeDetection> DetectChallengeAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string[]? reasons = await page.EvaluateAsync<string[]>(ChallengeScript).ConfigureAwait(false);
            string[] list = reasons ?? [];
            return new ChallengeDetection(list.Length > 0, list);
        }
        catch (PlaywrightException)
        {
            return new ChallengeDetection(false, []);
        }
        catch (TimeoutException)
        {
            return new ChallengeDetection(false, []);
        }
    }

    /// <summary>
    /// Looks for a cookie that the provider issued during the wait, on the host that is now open. This is
    /// the signal that a login actually completed, and it does not depend on the page's markup.
    /// </summary>
    private static async Task<bool> HasNewSessionCookieAsync(IPage page, string url, IReadOnlySet<string>? baselineCookieKeys)
    {
        if (baselineCookieKeys is null)
        {
            return false;
        }

        try
        {
            string host = new Uri(url).Host;
            IReadOnlyList<BrowserContextCookiesResult> cookies = await page.Context.CookiesAsync().ConfigureAwait(false);
            foreach (BrowserContextCookiesResult cookie in cookies)
            {
                string domain = cookie.Domain.TrimStart('.');
                if (!domain.EndsWith(host, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string key = cookie.Domain + "|" + cookie.Path + "|" + cookie.Name;
                if (!baselineCookieKeys.Contains(key))
                {
                    return true;
                }
            }
        }
        catch (PlaywrightException)
        {
        }
        catch (TimeoutException)
        {
        }
        catch (UriFormatException)
        {
        }

        return false;
    }
    /// <summary>
    /// Reads the authentication state of the page.
    /// </summary>
    /// <param name="page">The page to inspect.</param>
    /// <param name="initialUrl">The URL the capture started at.</param>
    /// <param name="baselineCookieKeys">Cookies that already existed before the wait began, as
    /// domain, path and name triples. A cookie that appears afterwards, on the host that is now open, is
    /// the provider issuing a session.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<LoginState> GetLoginStateAsync(
        IPage page,
        string initialUrl,
        IReadOnlySet<string>? baselineCookieKeys,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The evaluation has to survive a page that navigates or re-renders underneath it. A single page
        // application replaces its execution context when it swaps views, and the evaluation then fails with
        // "execution context was destroyed". Treating that as "not authenticated" made the probe wait out
        // the whole window on a mailbox it was already looking at, so the evaluation is retried.
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                string[]? markers = await page.EvaluateAsync<string[]>(LoginStateScript, initialUrl).ConfigureAwait(false);
                return await InterpretLoginStateAsync(markers ?? [], initialUrl, page, baselineCookieKeys).ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
                if (attempt == 4) { break; }
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (attempt == 4) { break; }
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }

        return new LoginState(false, false, false, SafeUrl(page), []);
    }

    private static async Task<LoginState> InterpretLoginStateAsync(
        string[] list,
        string initialUrl,
        IPage page,
        IReadOnlySet<string>? baselineCookieKeys)
    {
        try
        {
            bool passwordVisible = list.Contains("password-visible", StringComparer.Ordinal);
            bool urlChanged = list.Contains("url-changed", StringComparer.Ordinal);
            bool originChanged = list.Contains("origin-changed", StringComparer.Ordinal);
            int strong = ReadCount(list, "strong-count:");
            int weak = ReadCount(list, "weak-count:");
            string url = SafeUrl(page);
            bool looksLikeLogin = LooksLikeLoginUrl(url);

            // Authenticated means all of the following:
            //   no password field on screen,
            //   the URL is not a login URL,
            //   and either the page moved to a different origin and shows mailbox
            //   vocabulary, or the page moved and shows an unambiguous
            //   authenticated-only control such as Compose.
            // A public landing page fails all of these, which is the point: it
            // mentions inboxes and drafts in its marketing copy but is not a
            // mailbox.
            // A session cookie that the provider just issued is an authentication signal that does not
            // depend on the page rendering anything the detector can read. That matters because the
            // provider's webmail renders inside shadow DOM, where a query of the document finds nothing.
            bool newSessionCookie = await HasNewSessionCookieAsync(page, url, baselineCookieKeys).ConfigureAwait(false);

            // Either the page moved to a different origin and shows mailbox vocabulary, which is the
            // ordinary case, or the provider issued a session cookie while the page stayed put, which is
            // what happens when the webmail renders inside shadow DOM and no marker text can be read.
            bool loggedIn = !passwordVisible
                && !looksLikeLogin
                && ((originChanged && (strong + weak) >= 1) || newSessionCookie);

            return new LoginState(loggedIn, passwordVisible, newSessionCookie, url, list);
        }
        catch (PlaywrightException)
        {
            return new LoginState(false, false, false, SafeUrl(page), []);
        }
        catch (TimeoutException)
        {
            return new LoginState(false, false, false, SafeUrl(page), []);
        }
    }

    private static int ReadCount(string[] markers, string prefix)
    {
        foreach (string marker in markers)
        {
            if (marker.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(marker.AsSpan(prefix.Length), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int value))
            {
                return value;
            }
        }

        return 0;
    }

    public static async Task<bool> IsLoginFormVisibleAsync(IPage page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await page.EvaluateAsync<bool>(PasswordVisibleScript).ConfigureAwait(false);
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

    public static string SafeUrl(IPage page)
    {
        try
        {
            return page.Url ?? string.Empty;
        }
        catch (PlaywrightException)
        {
            return string.Empty;
        }
        catch (ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    public static bool LooksLikeLoginUrl(string url)
    {
        string working = url.ToLowerInvariant();
        int schemeIndex = working.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            int slash = working.IndexOf('/', schemeIndex + 3);
            working = slash >= 0 ? working[slash..] : "/";
        }

        return working.Contains("login", StringComparison.Ordinal)
            || working.Contains("signin", StringComparison.Ordinal)
            || working.Contains("sign-in", StringComparison.Ordinal)
            || working.Contains("sign_in", StringComparison.Ordinal);
    }
}

/// <summary>
/// Detects an expired session from HTTP 401 and 403 responses and from the page returning to a login form.
/// </summary>
internal static class ExpiredAuthDetector
{
    public static IReadOnlyList<SessionExpiryIndicator> FromExchanges(IReadOnlyList<CapturedExchange> exchanges)
    {
        Redactor redactor = new();
        List<SessionExpiryIndicator> indicators = [];
        foreach (CapturedExchange exchange in exchanges)
        {
            int? status = exchange.Response?.Status;
            if (status is 401 or 403)
            {
                string method = exchange.Request.Method;
                string url = redactor.RedactUrl(exchange.Request.Url, "probe-report.sessionExpiry");
                indicators.Add(new SessionExpiryIndicator(
                    "http-status",
                    exchange.StartedAtUtc,
                    "HTTP " + status.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " from " + method + " " + url,
                    status,
                    method,
                    url));
            }
        }

        return indicators;
    }

    public static IReadOnlyList<SessionExpiryIndicator> FromPage(bool passwordFieldVisible, string currentUrl, DateTimeOffset atUtc)
    {
        Redactor redactor = new();
        List<SessionExpiryIndicator> indicators = [];
        string url = redactor.RedactUrl(currentUrl, "probe-report.sessionExpiry");
        if (passwordFieldVisible)
        {
            indicators.Add(new SessionExpiryIndicator(
                "login-form",
                atUtc,
                "A visible password field was detected after authentication at " + url,
                null,
                null,
                url));
        }

        if (PageSignals.LooksLikeLoginUrl(url))
        {
            indicators.Add(new SessionExpiryIndicator(
                "login-url",
                atUtc,
                "The page is on a login-like URL after authentication: " + url,
                null,
                null,
                url));
        }

        return indicators;
    }
}

/// <summary>
/// Converts Playwright cookie results into <see cref="CapturedCookie"/> records.
/// </summary>
internal static class CookieMapper
{
    public static CapturedCookie ToCapturedCookie(BrowserContextCookiesResult cookie)
    {
        DateTimeOffset? expires = null;
        if (cookie.Expires is > 0 and < 253402300799)
        {
            expires = DateTimeOffset.FromUnixTimeSeconds((long)cookie.Expires);
        }

        return new CapturedCookie(
            cookie.Name,
            cookie.Value,
            cookie.Domain,
            cookie.Path,
            expires,
            cookie.HttpOnly,
            cookie.Secure,
            cookie.SameSite.ToString());
    }
}

/// <summary>
/// Finds Playwright installed Chromium processes so the selftest can verify that no browser process is
/// left behind after the harness closes its context.
/// </summary>
internal static class BrowserProcessInspector
{
    private static readonly string[] _processNames = ["chrome", "chromium", "headless_shell", "chrome-headless-shell"];

    /// <summary>
    /// Finds the Playwright installed Chromium processes on the machine.
    ///
    /// This is a machine wide list, so a caller that needs to know which browsers belong to one run has
    /// to take a snapshot before and after launching its own browser and use the difference. A machine can
    /// run more than one probe at a time, and a browser started by another program must not be reported
    /// as an orphan of this run.
    /// </summary>
    public static IReadOnlySet<int> FindProbeBrowserProcessIds(int? rootProcessId = null)
    {
        int root = rootProcessId ?? Environment.ProcessId;
        HashSet<int> ids = [];
        foreach (string name in _processNames)
        {
            System.Diagnostics.Process[] processes;
            try
            {
                processes = System.Diagnostics.Process.GetProcessesByName(name);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            foreach (System.Diagnostics.Process process in processes)
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (path is not null
                        && (path.Contains("ms-playwright", StringComparison.OrdinalIgnoreCase)
                            || path.Contains("playwright", StringComparison.OrdinalIgnoreCase))
                        && IsDescendantOf(process.Id, root))
                    {
                        ids.Add(process.Id);
                    }
                }
                catch (Win32Exception)
                {
                }
                catch (InvalidOperationException)
                {
                }
                catch (NotSupportedException)
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// Walks the parent chain of a process to find out whether it descends from the given root.
    ///
    /// Ancestry is the only reliable way to tell this run's browser from another program's. A machine can
    /// run more than one probe at a time, and Chromium spawns renderer processes lazily, so a before and
    /// after snapshot of the process list picks up the other browser's children as well.
    /// </summary>
    private static bool IsDescendantOf(int processId, int rootProcessId)
    {
        int currentId = processId;
        for (int depth = 0; depth < 8; depth++)
        {
            if (currentId == rootProcessId)
            {
                return true;
            }

            if (!TryGetParentProcessId(currentId, out int parentId))
            {
                return false;
            }

            currentId = parentId;
        }

        return false;
    }

    /// <summary>
    /// Reads the parent process id of a process, without taking a dependency on a platform specific
    /// management package.
    /// </summary>
    private static bool TryGetParentProcessId(int processId, out int parentProcessId)
    {
        parentProcessId = 0;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(processId);
                NativeProcessBasicInformation information = default;
                int length = System.Runtime.InteropServices.Marshal.SizeOf<NativeProcessBasicInformation>();
                int returned;
                int status = NtQueryInformationProcess(
                    process.Handle,
                    0,
                    ref information,
                    length,
                    out returned);
                if (status == 0)
                {
                    long parent = information.InheritedFromUniqueProcessId.ToInt64();
                    if (parent > 0)
                    {
                        parentProcessId = (int)parent;
                        return true;
                    }
                }
            }
            catch (ArgumentException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }

            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                string stat = File.ReadAllText("/proc/" + processId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/stat");
                int close = stat.LastIndexOf(')');
                if (close < 0)
                {
                    return false;
                }

                string[] fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length >= 2 && int.TryParse(fields[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int linuxParent))
                {
                    parentProcessId = linuxParent;
                    return true;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return false;
        }

        return false;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeProcessBasicInformation
    {
        public IntPtr ExitStatus;

        public IntPtr PebBaseAddress;

        public IntPtr AffinityMask;

        public IntPtr BasePriority;

        public IntPtr UniqueProcessId;

        public IntPtr InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll", SetLastError = true)]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref NativeProcessBasicInformation processInformation,
        int processInformationLength,
        out int returnLength);
    public static async Task<IReadOnlySet<int>> WaitForProbeBrowserExitAsync(
        IReadOnlySet<int> baselineIds,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            HashSet<int> remaining = new(FindProbeBrowserProcessIds());
            remaining.ExceptWith(baselineIds);
            if (remaining.Count == 0 || DateTimeOffset.UtcNow >= deadline)
            {
                return remaining;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }
}
