using System.Net;
using System.Text;
using MailBridge.Core.Logging;
using Microsoft.Playwright;

namespace MailBridge.Browser;

/// <summary>The fields a compose panel is asked to send through the provider's webmail.</summary>
/// <param name="From">The sender address of the outgoing message.</param>
/// <param name="To">The primary recipients.</param>
/// <param name="Cc">The carbon copy recipients.</param>
/// <param name="Bcc">The blind carbon copy recipients.</param>
/// <param name="Subject">The subject line.</param>
/// <param name="PlainTextBody">The plain text body, when the message has one.</param>
/// <param name="HtmlBody">The HTML body, when the message has one.</param>
/// <param name="AttachmentCount">The number of attachments the message carries.</param>
public sealed record ComposeDraft(
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string? PlainTextBody,
    string? HtmlBody,
    int AttachmentCount);

/// <summary>What the compose automation managed to do.</summary>
/// <param name="PanelLocated">Whether the compose panel was found.</param>
/// <param name="SendClicked">Whether every field was filled and the send control was clicked.</param>
/// <param name="FailureReason">A clear description of why sending did not happen, when it did not.</param>
public sealed record ComposeSendResult(bool PanelLocated, bool SendClicked, string? FailureReason);

/// <summary>
/// Drives the provider's compose panel with Playwright locators rooted per frame. The send flow was not
/// observed live, so every step locates controls by visible labels and attributes and fails clearly with
/// a reason instead of clicking a control it could not identify.
/// </summary>
internal static class ComposeAutomation
{
    private static readonly string[] _composeTriggerSelectors =
    [
        "button:has-text(\"Compose\")",
        "a:has-text(\"Compose\")",
        "[role=\"button\"]:has-text(\"Compose\")",
        "button:has-text(\"New message\")",
        "a:has-text(\"New message\")",
        "button:has-text(\"Write\")",
        "a[href*=\"compose\" i]",
        "[aria-label*=\"compose\" i]",
        "[data-testid*=\"compose\" i]",
    ];

    private static readonly string[] _toSelectors =
    [
        "input#compose-empf-input-to",
        "input.compose-recipient__input",
        "input[id*=\"compose\"][id*=\"-to\" i]",
        "input[placeholder*=\"To\" i]",
        "input[aria-label*=\"To\" i]",
        "input[name*=\"to\" i]",
        "input[type=\"email\"]",
        "input[data-testid*=\"to\" i]",
    ];

    private static readonly string[] _ccSelectors =
    [
        "input#compose-empf-input-cc",
        "input[id*=\"compose\"][id*=\"-cc\" i]",
        "input[placeholder*=\"Cc\" i]",
        "input[aria-label*=\"Cc\" i]",
        "input[name*=\"cc\" i]",
        "input[data-testid*=\"cc\" i]",
    ];

    private static readonly string[] _ccToggleSelectors =
    [
        "button:has-text(\"Cc\")",
        "[role=\"button\"]:has-text(\"Cc\")",
        "a:has-text(\"Cc\")",
        "[aria-label*=\"Cc\" i]",
    ];

    private static readonly string[] _bccSelectors =
    [
        "input#compose-empf-input-bcc",
        "input[id*=\"compose\"][id*=\"-bcc\" i]",
        "input[placeholder*=\"Bcc\" i]",
        "input[aria-label*=\"Bcc\" i]",
        "input[name*=\"bcc\" i]",
        "input[data-testid*=\"bcc\" i]",
    ];

    private static readonly string[] _bccToggleSelectors =
    [
        "button:has-text(\"Bcc\")",
        "[role=\"button\"]:has-text(\"Bcc\")",
        "a:has-text(\"Bcc\")",
        "[aria-label*=\"Bcc\" i]",
    ];

    private static readonly string[] _subjectSelectors =
    [
        "input[data-testid=\"compose-recipients-subject\"]",
        "input.compose-recipients__subject-input",
        "input[placeholder*=\"Subject\" i]",
        "input[aria-label*=\"Subject\" i]",
        "input[name*=\"subject\" i]",
        "input[data-testid*=\"subject\" i]",
    ];

    private static readonly string[] _bodySelectors =
    [
        "body[contenteditable=\"true\"]",
        "body#tinymce",
        "[contenteditable=\"true\"][role=\"textbox\"]",
        "[contenteditable=\"true\"]",
        "textarea[aria-label*=\"Message\" i]",
        "textarea[placeholder*=\"Message\" i]",
        "textarea[data-testid*=\"body\" i]",
        "textarea[aria-label*=\"Body\" i]",
        "textarea",
    ];

    private static readonly string[] _sendButtonSelectors =
    [
        "button[data-testid=\"compose-send-button\"]",
        "button:has-text(\"Send\")",
        "[role=\"button\"]:has-text(\"Send\")",
        "button[aria-label*=\"Send\" i]",
        "[role=\"button\"][aria-label*=\"Send\" i]",
        "button[type=\"submit\"]:has-text(\"Send\")",
    ];

    private static readonly string[] _blockedSendLabels = ["later", "schedule", "separately", "sent", "sender"];

    /// <summary>Drives the compose panel and clicks the send control.</summary>
    /// <param name="page">The top level page of the mail application.</param>
    /// <param name="draft">The message fields to enter.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome. When the send control was not clicked the result carries a clear reason.</returns>
    internal static async Task<ComposeSendResult> SendAsync(IPage page, ComposeDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(draft);
        cancellationToken.ThrowIfCancellationRequested();

        if (draft.AttachmentCount > 0)
        {
            return new ComposeSendResult(false, false, "Attachments cannot be sent through the compose panel because the mail.com send flow was not observed live.");
        }

        if (draft.To.Count == 0)
        {
            return new ComposeSendResult(false, false, "The message has no recipients.");
        }

        try
        {
            ILocator? toField = await FindFieldAsync(page, _toSelectors, cancellationToken).ConfigureAwait(false);
            bool panelLocated = toField is not null;
            if (!panelLocated)
            {
                ILocator? trigger = await FindFirstVisibleAsync(page, _composeTriggerSelectors, cancellationToken).ConfigureAwait(false);
                if (trigger is null)
                {
                    return new ComposeSendResult(false, false, "The compose control was not found in the page or any frame.");
                }

                MailBridgeLog.Info(
                    "Browser",
                    "Clicking the compose trigger.",
                    new Dictionary<string, object?>
                    {
                        ["tag"] = await trigger.EvaluateAsync<string>("el => el.tagName.toLowerCase()").ConfigureAwait(false),
                        ["label"] = await ReadLabelAsync(trigger).ConfigureAwait(false),
                    });
                await trigger.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    toField = await FindFieldAsync(page, _toSelectors, cancellationToken).ConfigureAwait(false);
                    if (toField is not null)
                    {
                        panelLocated = true;
                        break;
                    }

                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }

                if (!panelLocated || toField is null)
                {
                    string description = await DescribePageAsync(page, cancellationToken).ConfigureAwait(false);
                    MailBridgeLog.Info("Browser", "Compose panel diagnostics after clicking the trigger: " + description);
                    return new ComposeSendResult(false, false, "The compose control was clicked but the compose panel and its recipient field were not found.");
                }
            }

            if (toField is null)
            {
                return new ComposeSendResult(false, false, "The compose recipient field could not be located.");
            }

            await FillRecipientsAsync(toField, draft.To, cancellationToken).ConfigureAwait(false);

            if (draft.Cc.Count > 0)
            {
                ILocator? ccField = await FindFieldAsync(page, _ccSelectors, cancellationToken).ConfigureAwait(false);
                if (ccField is null)
                {
                    _ = await TryClickFirstAsync(page, _ccToggleSelectors, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                    ccField = await FindFieldAsync(page, _ccSelectors, cancellationToken).ConfigureAwait(false);
                }

                if (ccField is null)
                {
                    return new ComposeSendResult(panelLocated, false, "The compose Cc field could not be located, so the message was not sent.");
                }

                await FillRecipientsAsync(ccField, draft.Cc, cancellationToken).ConfigureAwait(false);
            }

            if (draft.Bcc.Count > 0)
            {
                ILocator? bccField = await FindFieldAsync(page, _bccSelectors, cancellationToken).ConfigureAwait(false);
                if (bccField is null)
                {
                    _ = await TryClickFirstAsync(page, _bccToggleSelectors, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                    bccField = await FindFieldAsync(page, _bccSelectors, cancellationToken).ConfigureAwait(false);
                }

                if (bccField is null)
                {
                    return new ComposeSendResult(panelLocated, false, "The compose Bcc field could not be located, so the message was not sent.");
                }

                await FillRecipientsAsync(bccField, draft.Bcc, cancellationToken).ConfigureAwait(false);
            }

            ILocator? subjectField = await FindFieldAsync(page, _subjectSelectors, cancellationToken).ConfigureAwait(false);
            if (subjectField is null)
            {
                return new ComposeSendResult(panelLocated, false, "The compose subject field could not be located, so the message was not sent.");
            }

            await subjectField.FillAsync(draft.Subject ?? string.Empty, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);

            ILocator? bodyField = await FindFieldAsync(page, _bodySelectors, cancellationToken).ConfigureAwait(false);
            if (bodyField is null)
            {
                return new ComposeSendResult(panelLocated, false, "The compose body field could not be located, so the message was not sent.");
            }

            await FillBodyAsync(bodyField, draft).ConfigureAwait(false);

            ILocator? sendButton = await FindSendButtonAsync(page, cancellationToken).ConfigureAwait(false);
            if (sendButton is null)
            {
                return new ComposeSendResult(panelLocated, false, "The compose send control could not be located, so the message was not sent.");
            }

            await sendButton.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
            return new ComposeSendResult(true, true, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PlaywrightException ex)
        {
            MailBridgeLog.Warn("Browser", "The mail.com compose panel could not be driven: " + ex.Message);
            return new ComposeSendResult(false, false, "The compose panel could not be driven: " + ex.Message);
        }
        catch (TimeoutException)
        {
            return new ComposeSendResult(false, false, "The compose panel could not be driven before the operation timeout elapsed.");
        }
    }

    private static async Task FillRecipientsAsync(ILocator field, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
    {
        // The recipient box turns each address into a chip when Enter is pressed, so addresses are entered
        // one at a time.
        foreach (string address in addresses)
        {
            string trimmed = address.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            await field.FillAsync(trimmed, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);
            await field.PressAsync("Enter").ConfigureAwait(false);
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task FillBodyAsync(ILocator bodyField, ComposeDraft draft)
    {
        bool editable = await bodyField.EvaluateAsync<bool>("el => el.isContentEditable === true").ConfigureAwait(false);
        if (editable && !string.IsNullOrEmpty(draft.HtmlBody))
        {
            await bodyField.EvaluateAsync(
                "(el, html) => { el.innerHTML = html; el.dispatchEvent(new Event('input', { bubbles: true })); }",
                draft.HtmlBody).ConfigureAwait(false);
            return;
        }

        string text = draft.PlainTextBody ?? (draft.HtmlBody is null ? string.Empty : HtmlToText(draft.HtmlBody));
        await bodyField.FillAsync(text, new LocatorFillOptions { Timeout = 5000 }).ConfigureAwait(false);
    }

    private static string HtmlToText(string html)
    {
        StringBuilder builder = new(html.Length);
        bool inTag = false;
        foreach (char character in html)
        {
            if (character == '<')
            {
                inTag = true;
                continue;
            }

            if (character == '>')
            {
                inTag = false;
                builder.Append(' ');
                continue;
            }

            if (!inTag)
            {
                builder.Append(character);
            }
        }

        return WebUtility.HtmlDecode(builder.ToString());
    }

    private static async Task<string> DescribePageAsync(IPage page, CancellationToken cancellationToken)
    {
        StringBuilder summary = new();
        try
        {
            summary.Append("url=").Append(page.Url).Append("; ");
            string script = """
                () => {
                  const isVisible = (el) => {
                    if (!el) { return false; }
                    const rect = el.getBoundingClientRect();
                    if (rect.width <= 0 || rect.height <= 0) { return false; }
                    const style = window.getComputedStyle(el);
                    return style.visibility !== 'hidden' && style.display !== 'none' && style.opacity !== '0';
                  };
                  const seen = new Set();
                  const out = { buttons: [], inputs: [], editables: [], frames: 0 };
                  const label = (el) => ((el.innerText || el.textContent || '') + ' | ' + (el.getAttribute('aria-label') || '') + ' | ' + (el.getAttribute('title') || '') + ' | ' + (el.getAttribute('data-testid') || '')).replace(/\s+/g, ' ').trim().slice(0, 80);
                  const visit = (root) => {
                    if (!root || seen.has(root)) { return; }
                    seen.add(root);
                    const collect = (scope) => {
                      for (const el of scope.querySelectorAll('button, [role="button"], a')) {
                        if (isVisible(el)) { out.buttons.push(el.tagName.toLowerCase() + ': ' + label(el)); }
                      }
                      for (const el of scope.querySelectorAll('input, textarea')) {
                        if (isVisible(el)) { out.inputs.push(el.tagName.toLowerCase() + ' type=' + (el.getAttribute('type') || 'text') + ' name=' + (el.getAttribute('name') || '') + ' placeholder=' + (el.getAttribute('placeholder') || '') + ' aria=' + (el.getAttribute('aria-label') || '') + ' id=' + (el.id || '')); }
                      }
                      for (const el of scope.querySelectorAll('[contenteditable="true"], [role="textbox"]')) {
                        if (isVisible(el)) { out.editables.push(el.tagName.toLowerCase() + ' role=' + (el.getAttribute('role') || '') + ' aria=' + (el.getAttribute('aria-label') || '') + ' placeholder=' + (el.getAttribute('data-placeholder') || el.getAttribute('aria-placeholder') || '') + ' id=' + (el.id || '')); }
                      }
                      for (const el of scope.querySelectorAll('*')) {
                        if (el.shadowRoot) { visit(el.shadowRoot); }
                      }
                      for (const frame of scope.querySelectorAll('iframe')) {
                        out.frames++;
                      }
                    };
                    collect(root);
                  };
                  visit(document);
                  out.buttons = out.buttons.slice(0, 40);
                  out.inputs = out.inputs.slice(0, 40);
                  out.editables = out.editables.slice(0, 20);
                  return JSON.stringify(out);
                }
                """;
            int frameIndex = 0;
            foreach (IFrame frame in page.Frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page.MainFrame is not null && ReferenceEquals(frame, page.MainFrame))
                {
                    continue;
                }

                frameIndex++;
                try
                {
                    string frameJson = await frame.EvaluateAsync<string>(script).ConfigureAwait(false);
                    summary.Append("frame").Append(frameIndex).Append('[').Append(frame.Url).Append("]=").Append(frameJson).Append("; ");
                }
                catch (PlaywrightException ex)
                {
                    summary.Append("frame").Append(frameIndex).Append("=unavailable(").Append(ex.Message).Append("); ");
                }
                catch (TimeoutException)
                {
                    summary.Append("frame").Append(frameIndex).Append("=timeout; ");
                }
            }
        }
        catch (PlaywrightException ex)
        {
            summary.Append("diagnostics failed: ").Append(ex.Message);
        }
        catch (TimeoutException)
        {
            summary.Append("diagnostics timed out");
        }

        return summary.ToString();
    }

    private static async Task<ILocator?> FindFieldAsync(IPage page, string[] selectors, CancellationToken cancellationToken)
    {
        foreach (FrameRoot root in FrameRoots.For(page))
        {
            foreach (string selector in selectors)
            {
                ILocator? found = await FindVisibleAsync(root, selector, cancellationToken).ConfigureAwait(false);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static async Task<ILocator?> FindFirstVisibleAsync(IPage page, string[] selectors, CancellationToken cancellationToken)
    {
        return await FindFieldAsync(page, selectors, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TryClickFirstAsync(IPage page, string[] selectors, CancellationToken cancellationToken)
    {
        ILocator? locator = await FindFieldAsync(page, selectors, cancellationToken).ConfigureAwait(false);
        if (locator is null)
        {
            return false;
        }

        try
        {
            await locator.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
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

    private static async Task<ILocator?> FindVisibleAsync(FrameRoot root, string selector, CancellationToken cancellationToken)
    {
        try
        {
            ILocator locator = root.Locator(selector);
            int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), 20);
            for (int index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ILocator candidate = locator.Nth(index);
                if (await candidate.IsVisibleAsync().ConfigureAwait(false))
                {
                    return candidate;
                }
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

    private static async Task<ILocator?> FindSendButtonAsync(IPage page, CancellationToken cancellationToken)
    {
        foreach (FrameRoot root in FrameRoots.For(page))
        {
            foreach (string selector in _sendButtonSelectors)
            {
                try
                {
                    ILocator locator = root.Locator(selector);
                    int count = Math.Min(await locator.CountAsync().ConfigureAwait(false), 20);
                    for (int index = 0; index < count; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ILocator candidate = locator.Nth(index);
                        if (!await candidate.IsVisibleAsync().ConfigureAwait(false))
                        {
                            continue;
                        }

                        string label = await ReadLabelAsync(candidate).ConfigureAwait(false);
                        if (!HasWord(label, "send"))
                        {
                            continue;
                        }

                        bool blocked = false;
                        foreach (string word in _blockedSendLabels)
                        {
                            if (HasWord(label, word))
                            {
                                blocked = true;
                                break;
                            }
                        }

                        if (blocked)
                        {
                            continue;
                        }

                        return candidate;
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

        return null;
    }

    private static async Task<string> ReadLabelAsync(ILocator locator)
    {
        string text = string.Empty;
        string aria = string.Empty;
        string title = string.Empty;
        try
        {
            text = (await locator.InnerTextAsync().ConfigureAwait(false) ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
            aria = (await locator.GetAttributeAsync("aria-label").ConfigureAwait(false)) ?? string.Empty;
            title = (await locator.GetAttributeAsync("title").ConfigureAwait(false)) ?? string.Empty;
        }
        catch (PlaywrightException)
        {
        }
        catch (TimeoutException)
        {
        }

        return (text + " " + aria + " " + title).Trim();
    }

    private static bool HasWord(string haystack, string word)
    {
        if (string.IsNullOrEmpty(haystack))
        {
            return false;
        }

        int start = 0;
        while (start <= haystack.Length - word.Length)
        {
            int index = haystack.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            bool leftBoundary = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            int end = index + word.Length;
            bool rightBoundary = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftBoundary && rightBoundary)
            {
                return true;
            }

            start = index + 1;
        }

        return false;
    }
}
