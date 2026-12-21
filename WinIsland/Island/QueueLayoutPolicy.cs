namespace WinIsland.Island;

/// <summary>Queue geometry, adaptive visible count, and paging selection, independent of XAML and window state.</summary>
internal static class QueueLayoutPolicy
{
    internal const string HeightLimitKey = "island.queueHeightLimit";
    internal const string FitContentKey = "island.fitQueueContent";
    internal const string PageModeKey = "island.queuePageMode";
    internal const string PageModeSingle = "single";
    internal const string PageModePage = "page";

    internal const int MaxVisibleCards = 3;
    internal const int DefaultHeightLimit = 240;
    internal const int MinHeightLimit = 40;
    internal const int MaxHeightLimit = 4096;

    internal static bool IsFullPageMode(string? mode)
        => string.Equals(mode, PageModePage, StringComparison.OrdinalIgnoreCase);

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
