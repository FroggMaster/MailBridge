using Microsoft.Playwright;

namespace MailBridge.Browser;

/// <summary>
/// A place a locator can be rooted: the page itself or one of its frames. The provider's webmail renders
/// its application inside shadow roots, which Playwright locators pierce, and its mailbox inside an iframe,
/// which a locator does not cross, so every lookup searches the page and each frame separately.
/// </summary>
/// <param name="Page">The page when this root is the top level document.</param>
/// <param name="Frame">The frame when this root is a child frame.</param>
internal sealed record FrameRoot(IPage? Page, IFrame? Frame)
{
    /// <summary>Creates a locator rooted at this page or frame.</summary>
    /// <param name="selector">The Playwright selector.</param>
    /// <returns>The locator.</returns>
    public ILocator Locator(string selector)
    {
        return Page is not null ? Page.Locator(selector) : Frame!.Locator(selector);
    }
}

/// <summary>Builds the page and frame roots for a page.</summary>
internal static class FrameRoots
{
    /// <summary>Returns the page followed by every child frame.</summary>
    /// <param name="page">The page to inspect.</param>
    /// <returns>The roots, with the page first.</returns>
    public static IReadOnlyList<FrameRoot> For(IPage page)
    {
        List<FrameRoot> roots = [new FrameRoot(page, null)];
        foreach (IFrame frame in page.Frames)
        {
            // The main frame is included in the frame list and the page is already the first root, so it
            // is skipped here. Otherwise every element in the page would be found twice.
            if (page.MainFrame is not null && ReferenceEquals(frame, page.MainFrame))
            {
                continue;
            }

            roots.Add(new FrameRoot(null, frame));
        }

        return roots;
    }
}
