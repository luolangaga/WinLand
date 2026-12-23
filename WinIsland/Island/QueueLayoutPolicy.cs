namespace WinIsland.Island;

internal enum QueuePageMode
{
    Single = 0,
    Page = 1,
    Scroll = 2,
}

internal enum QueueIndicatorMode
{
    None = 0,
    Always = 1,
    Auto = 2,
}

/// <summary>Queue geometry, adaptive visible count, paging/scroll math, and indicator policy, independent of XAML and window state.</summary>
internal static class QueueLayoutPolicy
{
    internal const string HeightLimitKey = "island.queueHeightLimit";
    internal const string FitContentKey = "island.fitQueueContent";
    internal const string PageModeKey = "island.queuePageMode";
    internal const string PageModeSingle = "single";
    internal const string PageModePage = "page";
    internal const string PageModeScroll = "scroll";

    internal const string IndicatorModeKey = "island.queueIndicator";
    internal const string IndicatorModeNone = "none";
    internal const string IndicatorModeAlways = "always";
    internal const string IndicatorModeAuto = "auto";
    internal const string ResetOnOpenKey = "island.resetQueueOnOpen";

    internal const int MaxVisibleCards = 3;
    internal const int DefaultHeightLimit = 240;
    internal const int MinHeightLimit = 40;
    internal const int MaxHeightLimit = 4096;
    internal const double MinScrollbarThumbHeight = 22;

    internal static QueuePageMode ParsePageMode(string? mode)
    {
        if (string.Equals(mode, PageModePage, StringComparison.OrdinalIgnoreCase)) return QueuePageMode.Page;
        if (string.Equals(mode, PageModeScroll, StringComparison.OrdinalIgnoreCase)) return QueuePageMode.Scroll;
        return QueuePageMode.Single;
    }

    internal static string FormatPageMode(QueuePageMode mode) => mode switch
    {
        QueuePageMode.Page => PageModePage,
        QueuePageMode.Scroll => PageModeScroll,
        _ => PageModeSingle,
    };

    internal static bool IsFullPageMode(string? mode) => ParsePageMode(mode) == QueuePageMode.Page;

    internal static bool IsScrollMode(string? mode) => ParsePageMode(mode) == QueuePageMode.Scroll;

    internal static QueueIndicatorMode ParseIndicatorMode(string? mode)
    {
        if (string.Equals(mode, IndicatorModeAlways, StringComparison.OrdinalIgnoreCase)) return QueueIndicatorMode.Always;
        if (string.Equals(mode, IndicatorModeAuto, StringComparison.OrdinalIgnoreCase)) return QueueIndicatorMode.Auto;
        return QueueIndicatorMode.None;
    }

    internal static string FormatIndicatorMode(QueueIndicatorMode mode) => mode switch
    {
        QueueIndicatorMode.Always => IndicatorModeAlways,
        QueueIndicatorMode.Auto => IndicatorModeAuto,
        _ => IndicatorModeNone,
    };

    internal static int ResolveTailIndex(IReadOnlyList<string> owners, string? owner, int fallback, int visible)
    {
        visible = Math.Max(1, visible);
        int minSlot = visible - 1;
        for (int i = minSlot; i < owners.Count; i++)
            if (!string.IsNullOrEmpty(owner) && owners[i] == owner) return i;
        return Math.Clamp(fallback, minSlot, Math.Max(minSlot, owners.Count - 1));
    }

    internal static int PageCount(int count, int visible)
    {
        visible = Math.Max(1, visible);
        return count <= 0 ? 0 : (count + visible - 1) / visible;
    }

    internal static int PageStart(int count, int visible, int page)
    {
        visible = Math.Max(1, visible);
        int pages = PageCount(count, visible);
        if (pages <= 1) return 0;
        int clamped = Math.Clamp(page, 0, pages - 1);
        return Math.Min(clamped * visible, Math.Max(0, count - visible));
    }

    internal static int ResolvePageIndex(IReadOnlyList<string> owners, string? anchorOwner, int fallbackPage, int visible)
    {
        visible = Math.Max(1, visible);
        int pages = PageCount(owners.Count, visible);
        if (pages <= 1) return 0;
        if (!string.IsNullOrEmpty(anchorOwner))
        {
            for (int i = 0; i < owners.Count; i++)
                if (owners[i] == anchorOwner) return Math.Clamp(i / visible, 0, pages - 1);
            return Math.Clamp(fallbackPage, 0, pages - 1);
        }
        return 0;
    }

    /// <summary>
    /// Indicator dot count and 0-based active step for <see cref="QueuePageMode.Single"/> and <see cref="QueuePageMode.Page"/>.
    /// Returns <c>(0, 0)</c> when all items fit on a single screen (<c>owners.Count &lt;= visible</c>).
    /// </summary>
    internal static (int Count, int ActiveStep) ResolveIndicatorDots(
        IReadOnlyList<string> owners, QueuePageMode mode, string? owner, int fallbackTail, int fallbackPage, int visible)
    {
        visible = Math.Max(1, visible);
        int q = owners.Count;
        if (q <= visible) return (0, 0);

        if (mode == QueuePageMode.Page)
        {
            int pages = PageCount(q, visible);
            int active = ResolvePageIndex(owners, owner, fallbackPage, visible);
            return (pages, Math.Clamp(active, 0, pages - 1));
        }

        int steps = q - (visible - 1);
        int tail = ResolveTailIndex(owners, owner, fallbackTail, visible);
        return (steps, Math.Clamp(tail - (visible - 1), 0, steps - 1));
    }

    /// <summary>Queue viewport height (visible card slots + gaps between them, excluding pager button).</summary>
    internal static double ViewportHeight(int count, int visible, double cardHeight, double gap)
    {
        int shown = Math.Min(count, Math.Max(1, visible));
        return shown <= 0 ? 0 : shown * cardHeight + (shown - 1) * gap;
    }

    /// <summary>Total scrollable content height across all <paramref name="count"/> queue cards.</summary>
    internal static double ScrollContentHeight(int count, double cardHeight, double gap)
        => count <= 0 ? 0 : count * cardHeight + (count - 1) * gap;

    /// <summary>Maximum vertical scroll offset in DIPs for smooth-scroll mode.</summary>
    internal static double MaxScrollOffset(int count, int visible, double cardHeight, double gap)
        => Math.Max(0, ScrollContentHeight(count, cardHeight, gap) - ViewportHeight(count, visible, cardHeight, gap));

    /// <summary>
    /// Resolves logical scroll distance away from the main island (<c>0..MaxScrollOffset</c>) from a remembered owner.
    /// <c>0</c> means the default resting viewport nearest the main island.
    /// </summary>
    internal static double ResolveLogicalScrollOffset(
        IReadOnlyList<string> owners, string? anchorOwner, double fallbackLogicalOffset, int visible, double cardHeight, double gap)
    {
        visible = Math.Max(1, visible);
        double max = MaxScrollOffset(owners.Count, visible, cardHeight, gap);
        if (max <= 0) return 0;
        if (fallbackLogicalOffset >= 0) return Math.Clamp(fallbackLogicalOffset, 0, max);
        if (string.IsNullOrEmpty(anchorOwner)) return 0;

        double pitch = cardHeight + gap;
        for (int i = visible; i < owners.Count; i++)
        {
            if (owners[i] == anchorOwner)
                return Math.Clamp((i - (visible - 1)) * pitch, 0, max);
        }
        return 0;
    }

    /// <summary>Computes scrollbar thumb height and top offset within <paramref name="trackHeight"/>.</summary>
    internal static (double ThumbTop, double ThumbHeight) ScrollbarThumb(
        double trackHeight, double viewportHeight, double contentHeight, double scrollOffset, double maxOffset)
    {
        if (trackHeight <= 0) return (0, 0);
        if (contentHeight <= viewportHeight || maxOffset <= 0) return (0, trackHeight);

        double minThumb = Math.Min(MinScrollbarThumbHeight, trackHeight);
        double thumbHeight = Math.Clamp(trackHeight * (viewportHeight / contentHeight), minThumb, trackHeight);
        double ratio = Math.Clamp(scrollOffset / maxOffset, 0, 1);
        double thumbTop = (trackHeight - thumbHeight) * ratio;
        return (thumbTop, thumbHeight);
    }

    /// <summary>
    /// Prefers placing the page indicator on the right side of the queue cards;
    /// falls back to the left side when the right side lacks sufficient window-canvas or display space.
    /// </summary>
    internal static bool PlaceIndicatorRight(
        double clientLeftPx, double clientRightPx, int windowWidthPx,
        double screenLeftPx, double screenRightPx, int displayLeftPx, int displayRightPx,
        double neededPx)
    {
        double rightRoom = Math.Min(windowWidthPx - clientRightPx, displayRightPx - screenRightPx);
        if (rightRoom + 0.5 >= neededPx) return true;

        double leftRoom = Math.Min(clientLeftPx, screenLeftPx - displayLeftPx);
        if (leftRoom + 0.5 >= neededPx) return false;

        return rightRoom >= leftRoom;
    }

    internal static int[] SelectVisibleIndices(IReadOnlyList<string> owners, bool fullPage,
        string? owner, int fallbackTail, int fallbackPage, int visible)
    {
        visible = Math.Max(1, visible);
        int q = owners.Count;
        int shown = Math.Min(q, visible);
        if (shown <= 0) return Array.Empty<int>();

        var indices = new int[shown];
        if (q <= visible)
        {
            for (int i = 0; i < shown; i++) indices[i] = i;
            return indices;
        }

        if (fullPage)
        {
            int page = ResolvePageIndex(owners, owner, fallbackPage, visible);
            int start = PageStart(q, visible, page);
            for (int i = 0; i < shown; i++) indices[i] = start + i;
            return indices;
        }

        for (int i = 0; i < shown - 1; i++) indices[i] = i;
        indices[shown - 1] = ResolveTailIndex(owners, owner, fallbackTail, visible);
        return indices;
    }

    /// <summary>
    /// Adaptively lowers the number of simultaneously visible queue cards (down to 1) on high-DPI
    /// or vertically constrained displays so cards can render at their target height without internal scrolling.
    /// Accounts for the pager button appearing whenever <paramref name="count"/> exceeds the candidate visible count.
    /// </summary>
    internal static int VisibleCards(double naturalHeight, double availableHeight, double mainHeight,
        int count, int maxVisible, double spacing, double gap, double pagerSize, bool fitContent = false,
        int heightLimit = DefaultHeightLimit)
    {
        maxVisible = Math.Max(1, maxVisible);
        if (count <= 1 || naturalHeight <= 0) return maxVisible;

        double target = TargetHeight(naturalHeight, fitContent, heightLimit);
        int start = Math.Min(count, maxVisible);
        for (int v = start; v > 1; v--)
        {
            if (SlotBudget(availableHeight, mainHeight, count, v, spacing, gap, pagerSize) >= target)
                return v == start ? maxVisible : v;
        }
        return 1;
    }

    // A large (possibly hidden) plugin must not inflate every queue card.
    // Keep slots stable while paging, but bound them by both a readable card size
    // and the space available on the anchored display (already converted to DIPs).
    internal static double CardHeight(double naturalHeight, double availableHeight, double mainHeight,
        int count, int visible, double spacing, double gap, double pagerSize, bool fitContent = false,
        int heightLimit = DefaultHeightLimit)
    {
        int shown = Math.Min(count, visible);
        if (shown <= 0) return 0;
        double budget = SlotBudget(availableHeight, mainHeight, count, visible, spacing, gap, pagerSize);
        if (!fitContent) budget = Math.Min(budget, Math.Clamp(heightLimit, MinHeightLimit, MaxHeightLimit));
        return Math.Max(1, Math.Min(naturalHeight, budget));
    }

    internal static double TotalHeight(double mainHeight, int count, int visible, double cardHeight,
        double spacing, double cardGap, double pagerSize)
    {
        if (count == 0) return mainHeight;
        int shown = Math.Min(count, visible);
        return mainHeight + spacing + shown * cardHeight + (shown - 1) * cardGap
            + (count > visible ? cardGap + pagerSize : 0);
    }

    private static double TargetHeight(double naturalHeight, bool fitContent, int heightLimit)
    {
        double target = fitContent
            ? naturalHeight
            : Math.Min(naturalHeight, Math.Clamp(heightLimit, MinHeightLimit, MaxHeightLimit));
        return Math.Max(1, target);
    }

    private static double SlotBudget(double availableHeight, double mainHeight, int count, int visible,
        double spacing, double gap, double pagerSize)
    {
        int shown = Math.Min(count, visible);
        if (shown <= 0) return 0;
        double overhead = mainHeight + spacing + (shown - 1) * gap
            + (count > visible ? gap + pagerSize : 0);
        return Math.Max(1, (availableHeight - overhead) / shown);
    }
}
