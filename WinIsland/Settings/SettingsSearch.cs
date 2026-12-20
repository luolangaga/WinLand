using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WinIsland.Core;

namespace WinIsland.Settings;

/// <summary>
/// 设置搜索结果：要么是「打开某个设置页」，要么是「页面里的某个设置项」。
/// 点击后由 <see cref="SettingsWindow"/> 负责导航，再由 <see cref="SettingsSearchIndex.Reveal"/> 滚动定位。
/// </summary>
internal sealed record SettingsHit(
    string PageId,
    string PageTitle,
    string Glyph,
    string Text,
    string Kind,
    int Ordinal,
    int PageOrder,
    int Score)
{
    /// <summary>无障碍读屏与 UI 自动化拿到的名字（默认的 record ToString 会把内部字段全抖出来）。</summary>
    public override string ToString() => $"{PageTitle}：{Text}";

    /// <summary>结果条目第二行：页内项显示命中的设置项；页面条目说明它会打开整页。</summary>
    public string Detail => Ordinal < 0 ? "打开此设置页" : Text;
}

/// <summary>
/// 设置页的全文索引。宿主页与插件页走同一条路：调用页面工厂拿一棵元素树，
/// 按深度优先顺序收集每个可读文本（TextBlock 的 Text / Run，以及带 Header 的控件）。
/// 索引只读取构造阶段就已生成的元素，不把页面挂进可视树、不触发 Loaded，
/// 因此不会启动插件页里的后台加载（插件中心就是靠这一点保持安静）。
/// </summary>
internal sealed class SettingsSearchIndex
{
    private sealed record Entry(
        string PageId,
        string PageTitle,
        string Glyph,
        string Text,
        string Kind,
        int Ordinal,
        int PageOrder);

    /// <summary>页面正文列的最大宽度；测量用，避免按无限宽排版。</summary>
    private const double MeasureWidth = 720;

    private readonly Func<IReadOnlyList<SettingsPageDescriptor>> _pages;
    private List<Entry>? _entries;

    public SettingsSearchIndex(Func<IReadOnlyList<SettingsPageDescriptor>> pages) => _pages = pages;

    /// <summary>页面注册表变了（插件启停）就丢掉旧索引，下次搜索时重建。</summary>
    public void Invalidate() => _entries = null;

    public IReadOnlyList<SettingsHit> Query(string query, int limit = 60)
    {
        var needle = query.Trim();
        if (needle.Length == 0) return Array.Empty<SettingsHit>();

        var entries = Build();
        var tokens = needle.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = new List<SettingsHit>();

        foreach (var entry in entries)
        {
            var score = Score(entry, needle, tokens);
            if (score <= 0) continue;
            hits.Add(new SettingsHit(entry.PageId, entry.PageTitle, entry.Glyph, entry.Text,
                entry.Kind, entry.Ordinal, entry.PageOrder, score));
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.PageOrder)
            .ThenBy(h => h.Ordinal)
            .Take(limit)
            .ToList();
    }

    private List<Entry> Build()
    {
        if (_entries != null) return _entries;

        var pages = _pages();

        var list = new List<Entry>();
        for (var pageIndex = 0; pageIndex < pages.Count; pageIndex++)
        {
            var page = pages[pageIndex];
            var isPlugin = IsPluginPage(page.Id);

            // 页面本身也算一条结果：搜「插件」「关于」时能直接打开那一页。
            list.Add(new Entry(page.Id, page.Title, GlyphOrFallback(page.Glyph),
                page.Title, isPlugin ? "插件" : "设置页", -1, pageIndex));

            var root = CreatePageRoot(page);
            if (root == null) continue;

            try
            {
                if (root is FrameworkElement element) MeasureForText(element);
            }
            catch
            {
                // 测量失败不影响遍历：多数设置项在构造函数里就已经定好文本。
            }

            var ordinal = 0;
            Walk(root, node =>
            {
                if (!IsAnchor(node)) return;
                var text = LabelOf(node);
                var index = ordinal++;
                if (string.IsNullOrWhiteSpace(text)) return;
                var normalized = Normalize(text);
                if (normalized.Length < 2) return;
                // 页面标题本身已经在上面单独成条，页内再重复一遍只会让结果看起来「同一项两条」。
                if (string.Equals(normalized, page.Title, StringComparison.OrdinalIgnoreCase)) return;
                list.Add(new Entry(page.Id, page.Title, GlyphOrFallback(page.Glyph),
                    normalized, isPlugin ? "插件" : "设置项", index, pageIndex));
            });
        }

        _entries = list;
        return list;
    }

    private static UIElement? CreatePageRoot(SettingsPageDescriptor page)
    {
        try
        {
            return page.Factory();
        }
        catch
        {
            // 插件已停用、页面构造失败：跳过这一页，搜索仍要能正常出结果。
            return null;
        }
    }

    private static void MeasureForText(FrameworkElement element)
    {
        element.Measure(new Windows.Foundation.Size(MeasureWidth, double.PositiveInfinity));
        element.Arrange(new Windows.Foundation.Rect(0, 0, MeasureWidth, element.DesiredSize.Height));
    }

    private static int Score(Entry entry, string needle, string[] tokens)
    {
        var title = entry.PageTitle;
        var text = entry.Text;
        var kind = entry.Kind;

        foreach (var token in tokens)
        {
            if (!text.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                !title.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
        }

        var score = 1;
        if (title.Contains(needle, StringComparison.OrdinalIgnoreCase)) score += 40;
        if (text.Contains(needle, StringComparison.OrdinalIgnoreCase)) score += 20;
        if (text.StartsWith(needle, StringComparison.OrdinalIgnoreCase)) score += 12;
        // 页面条目排在它自己页内条目前面一点点，但不能盖过「精确命中设置项」。
        if (entry.Ordinal < 0 && kind == "设置页") score += 4;
        return score;
    }

    private static string Normalize(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        var lastSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) builder.Append(' ');
                lastSpace = true;
            }
            else
            {
                builder.Append(ch);
                lastSpace = false;
            }
        }
        return builder.ToString().Trim();
    }

    private static string GlyphOrFallback(string glyph)
        => string.IsNullOrWhiteSpace(glyph) ? "\uE713" : glyph;

    /// <summary>插件注册的设置页 id 一定带 <c>插件id/页面id</c> 前缀；宿主页没有斜杠。</summary>
    internal static bool IsPluginPage(string pageId) => pageId.IndexOf('/') > 0;

    // ---------------- 元素树遍历 ----------------

    /// <summary>
    /// 逻辑树的子元素。不能依赖 VisualTreeHelper：页面还没挂进窗口时可视树是空的，
    /// 而逻辑结构（Content / Children / Child）在构造时就已经完整。
    /// </summary>
    private static IEnumerable<DependencyObject> Children(DependencyObject node)
    {
        if (node is ContentControl content && content.Content is DependencyObject contentChild)
        {
            yield return contentChild;
        }

        // 设置页的根都是 UserControl —— 它不是 ContentControl，少了这一支整页正文都遍历不到。
        if (node is UserControl user && user.Content is DependencyObject userChild)
        {
            yield return userChild;
        }

        if (node is ContentPresenter presenter && presenter.Content is DependencyObject presented)
        {
            yield return presented;
        }

        if (node is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is DependencyObject dependency) yield return dependency;
            }
        }

        if (node is Border border && border.Child is DependencyObject borderChild)
        {
            yield return borderChild;
        }

        if (node is Viewbox viewbox && viewbox.Child is DependencyObject viewboxChild)
        {
            yield return viewboxChild;
        }

        if (node is ScrollViewer scroller && scroller.Content is DependencyObject scrollerChild)
        {
            yield return scrollerChild;
        }

        if (node is ItemsControl items)
        {
            // 尚未布局的 ItemsControl 没有生成容器；这里的 Items 只是数据对象，
            // 对设置搜索没意义（插件中心的可搜索内容就是它自己的标题）。
            _ = items;
        }
    }

    private static void Walk(DependencyObject root, Action<DependencyObject> visit)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        var guard = 0;
        while (stack.Count > 0 && guard++ < 20000)
        {
            var node = stack.Pop();
            visit(node);
            foreach (var child in Children(node)) stack.Push(child);
        }
    }

    /// <summary>定位锚点：TextBlock 无条件计数（文字可能动态变空），带 Header/Content 文字的控件也算。</summary>
    private static bool IsAnchor(DependencyObject node)
    {
        if (node is TextBlock) return true;
        var label = LabelOf(node);
        return !string.IsNullOrEmpty(label);
    }

    private static string? LabelOf(DependencyObject node)
    {
        switch (node)
        {
            case TextBlock text:
                if (!string.IsNullOrEmpty(text.Text)) return text.Text;
                if (text.Inlines.Count == 0) return "";
                var builder = new System.Text.StringBuilder();
                foreach (var inline in text.Inlines)
                {
                    if (inline is Run run) builder.Append(run.Text);
                    else if (inline is LineBreak) builder.Append(' ');
                }
                return builder.ToString();

            case TextBox box: return AsString(box.Header) ?? box.PlaceholderText;
            case PasswordBox box: return AsString(box.Header) ?? box.PlaceholderText;
            case ComboBox box: return AsString(box.Header);
            case NumberBox box: return AsString(box.Header);
            case ToggleSwitch toggle: return AsString(toggle.Header);
            case Expander expander: return AsString(expander.Header);
            case CheckBox check: return AsString(check.Content);
            case RadioButton radio: return AsString(radio.Content);
            case Button button: return AsString(button.Content);
            case HyperlinkButton link: return AsString(link.Content);
            case AutoSuggestBox suggest: return suggest.PlaceholderText;
            default: return null;
        }
    }

    private static string? AsString(object? value) => value is string text ? text : null;

    // ---------------- 导航后的定位与高亮 ----------------

    private static (Border Border, Brush? Brush, Thickness Thickness)? _highlight;
    private static DispatcherQueueTimer? _highlightTimer;

    /// <summary>
    /// 在刚导航好的页面里找到命中的设置项：先按索引时的序号取，序号对不上就按文本兜底，
    /// 都找不到就滚到页首。找到后滚动到视野中部并让所在卡片闪一下强调色边框。
    /// </summary>
    internal static void Reveal(FrameworkElement pageRoot, string text, int ordinal)
    {
        var anchors = new List<DependencyObject>();
        Walk(pageRoot, node =>
        {
            if (IsAnchor(node)) anchors.Add(node);
        });

        DependencyObject? target = null;
        if (ordinal >= 0 && ordinal < anchors.Count) target = anchors[ordinal];

        if (!Matches(target, text))
        {
            target = anchors.FirstOrDefault(node => Contains(node, text));
        }

        try
        {
            if (target is UIElement element)
            {
                element.StartBringIntoView(new BringIntoViewOptions
                {
                    AnimationDesired = Island.Motion.Enabled,
                    VerticalAlignmentRatio = 0.3,
                });
            }
        }
        catch
        {
            // 页面还没完成布局时 StartBringIntoView 可能无事发生，不影响导航本身。
        }

        Highlight(target);
    }

    private static bool Matches(DependencyObject? node, string text)
    {
        if (node == null) return false;
        var label = LabelOf(node);
        if (string.IsNullOrWhiteSpace(label)) return false;
        return label.Contains(text, StringComparison.OrdinalIgnoreCase) ||
               text.Contains(label, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(DependencyObject node, string text)
    {
        var label = LabelOf(node);
        return !string.IsNullOrWhiteSpace(label) &&
               label.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    private static void Highlight(DependencyObject? target)
    {
        if (target == null) return;
        var card = FindCard(target);
        if (card == null) return;

        RestoreHighlight();

        var border = card;
        var savedBrush = border.BorderBrush;
        var savedThickness = border.BorderThickness;
        border.BorderBrush = AccentBrush();
        border.BorderThickness = new Thickness(Math.Max(2, savedThickness.Left));

        var queue = target.DispatcherQueue;
        if (queue == null) return;

        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(1400);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            RestoreHighlight();
            timer.Stop();
        };
        timer.Start();

        _highlight = (border, savedBrush, savedThickness);
        _highlightTimer = timer;
    }

    private static void RestoreHighlight()
    {
        var timer = _highlightTimer;
        _highlightTimer = null;
        if (timer != null)
        {
            try { timer.Stop(); } catch { }
        }

        if (_highlight is not { } saved) return;
        _highlight = null;
        try
        {
            saved.Border.BorderBrush = saved.Brush;
            saved.Border.BorderThickness = saved.Thickness;
        }
        catch
        {
            // 页面已经切走，目标元素可能已从树里摘掉。
        }
    }

    private static Border? FindCard(DependencyObject node)
    {
        var current = node;
        for (var depth = 0; depth < 10; depth++)
        {
            var parent = VisualTreeHelper.GetParent(current);
            if (parent == null) break;
            current = parent;
            if (current is Border border && border.Background is not null) return border;
        }
        return null;
    }

    private static Brush AccentBrush()
    {
        if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var value) &&
            value is Brush brush)
        {
            return brush;
        }
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212));
    }
}
