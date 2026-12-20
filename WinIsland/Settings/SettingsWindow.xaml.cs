using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using WinIsland.Core;

namespace WinIsland.Settings;

/// <summary>
/// 设置窗口：左侧导航自动列出所有模块注册的设置页面。
/// 主程序不硬编码任何页面——全部由插件通过 AddSettingsPage 提供。
///
/// 导航分两层：常规设置平铺，「插件」是一个可折叠分组，插件中心和各插件的设置页都收在里面。
/// 顶部搜索框覆盖页面内的具体设置项：索引由 <see cref="SettingsSearchIndex"/> 建立，
/// 点击结果直接跳到那一页并把对应卡片滚进视野、闪一次强调色边框。
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private const string LastPageKey = "ui.settings.lastPage";
    private const string PluginsExpandedKey = "ui.settings.pluginsExpanded";

    private readonly IslandService _service;
    private readonly SettingsService _settings;
    private readonly SettingsSearchIndex _search;
    private string? _selectedPage;
    private int _selectedIndex = -1;
    private NavigationViewItem? _pluginsGroup;
    private bool _restored;
    private bool _suppressSearch;
    private (string Text, int Ordinal)? _pendingReveal;

    public SettingsWindow(IslandService service, SettingsService settings)
    {
        _service = service;
        _settings = settings;
        _search = new SettingsSearchIndex(() => _service.SettingsPages);
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon("Assets/AppIcon.ico");
        ResizeLogical(1010, 720);

        _service.SettingsPagesChanged += RebuildNav;
        Closed += (_, _) => _service.SettingsPagesChanged -= RebuildNav;

        RebuildNav();
    }

    private void ResizeLogical(double w, double h)
    {
        var scale = Core.Win32.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(
            Math.Min((int)(w * scale), area.Width), Math.Min((int)(h * scale), area.Height)));
        AppWindow.Move(new Windows.Graphics.PointInt32(
            area.X + (area.Width - AppWindow.Size.Width) / 2,
            area.Y + (area.Height - AppWindow.Size.Height) / 2));
    }

    // ---------------- 导航 ----------------

    private void RebuildNav()
    {
        // Keep the page the user is on alive across plugin enable/disable refreshes:
        // re-navigating would rebuild the page and throw away scroll position (and the
        // plugin center's own install state).
        var target = _selectedPage;

        _search.Invalidate();
        Nav.MenuItems.Clear();
        Nav.FooterMenuItems.Clear();
        _pluginsGroup = null;

        var pages = _service.SettingsPages;
        var hostPages = pages.Where(p => !SettingsSearchIndex.IsPluginPage(p.Id)).OrderBy(p => p.Order).ToList();
        var pluginPages = pages.Where(p => SettingsSearchIndex.IsPluginPage(p.Id)).OrderBy(p => p.Order).ToList();

        NavigationViewItem? about = null;
        foreach (var page in hostPages)
        {
            if (page.Id == "about")
            {
                about = BuildNavItem(page);
                continue;
            }

            Nav.MenuItems.Add(BuildNavItem(page));
            // 插件中心留在常规项里；只有插件自己的设置页收进分组，紧跟在它后面。
            if (page.Id == "plugins" && pluginPages.Count > 0)
            {
                Nav.MenuItems.Add(BuildPluginGroup(pluginPages));
            }
        }

        // 插件中心页缺席但插件设置页还在：分组仍然要有。
        if (_pluginsGroup == null && pluginPages.Count > 0)
        {
            Nav.MenuItems.Add(BuildPluginGroup(pluginPages));
        }

        if (about != null) Nav.FooterMenuItems.Add(about);

        if (target == null && !_restored)
        {
            var saved = _settings.Get(LastPageKey, "");
            if (!string.IsNullOrEmpty(saved)) target = saved;
        }
        _restored = true;

        if (target != null && FindItem(target) is { } item)
        {
            EnsureGroupExpanded(item);
            Nav.SelectedItem = item;
        }
        else
        {
            _selectedPage = null;
            if (Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault() is { } first)
            {
                Nav.SelectedItem = first;
            }
            else
            {
                ContentFrame.Content = null;
            }
        }
    }

    private static NavigationViewItem BuildNavItem(SettingsPageDescriptor page)
    {
        var item = new NavigationViewItem
        {
            Content = page.Title,
            Tag = page.Id,
            Icon = new FontIcon { Glyph = page.Glyph },
        };
        AutomationProperties.SetAutomationId(item, "SettingsNav." + page.Id);
        return item;
    }

    private NavigationViewItem BuildPluginGroup(IReadOnlyList<SettingsPageDescriptor> pluginPages)
    {
        var group = new NavigationViewItem
        {
            Content = "插件设置",
            Icon = new FontIcon { Glyph = "\uE71D" },
            // 折叠时也一眼看见里面有几个插件设置页。
            InfoBadge = new InfoBadge { Value = pluginPages.Count },
            // 分组本身不是页面：点它只负责展开/收起，不改变右侧内容。
            // 默认折叠：插件多时侧栏不至于被整页插件列表撑长；展开状态照旧记住。
            SelectsOnInvoked = false,
            IsExpanded = _settings.Get(PluginsExpandedKey, false),
        };
        AutomationProperties.SetAutomationId(group, "SettingsNav.plugins.group");

        foreach (var page in pluginPages) group.MenuItems.Add(BuildNavItem(page));

        group.RegisterPropertyChangedCallback(NavigationViewItem.IsExpandedProperty, (_, _) =>
        {
            _settings.Set(PluginsExpandedKey, group.IsExpanded);
        });

        _pluginsGroup = group;
        return group;
    }

    /// <summary>在常规项与分组项里按 Tag 找导航项（只有一层子项）。</summary>
    private NavigationViewItem? FindItem(string pageId)
    {
        foreach (var item in AllItems())
        {
            if (item.Tag is string tag && tag == pageId) return item;
            foreach (var child in item.MenuItems.OfType<NavigationViewItem>())
            {
                if (child.Tag is string childTag && childTag == pageId) return child;
            }
        }
        return null;
    }

    private IEnumerable<NavigationViewItem> AllItems()
        => Nav.MenuItems.OfType<NavigationViewItem>().Concat(Nav.FooterMenuItems.OfType<NavigationViewItem>());

    private void EnsureGroupExpanded(NavigationViewItem item)
    {
        if (_pluginsGroup == null) return;
        if (_pluginsGroup.MenuItems.Contains(item)) _pluginsGroup.IsExpanded = true;
    }

    /// <summary>切换到指定页面（深链接、托盘菜单、搜索结果都走这里）。</summary>
    public void SelectPage(string pageId)
    {
        if (pageId == "marketplace") pageId = "plugins";
        var item = FindItem(pageId);
        if (item == null) return;

        EnsureGroupExpanded(item);
        if (ReferenceEquals(Nav.SelectedItem, item))
        {
            Navigate(item);
            return;
        }

        Nav.SelectedItem = item;
        // SelectionChanged 在最坏情况下可能因为导航尚未加载而不来：兜底再走一次。
        Navigate(item);
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item) Navigate(item);
    }

    private void Navigate(NavigationViewItem item)
    {
        if (item.Tag is not string id) return;
        var page = _service.SettingsPages.FirstOrDefault(p => p.Id == id);
        if (page == null || _selectedPage == id) return;

        int index = 0;
        for (var i = 0; i < _service.SettingsPages.Count; i++)
        {
            if (_service.SettingsPages[i].Id == id) { index = i; break; }
        }

        // 页面交给 Frame 承载，切换时播放 NavigationThemeTransition（淡入 + 轻微位移）
        NavigationTransitionInfo transition = WinIsland.Island.Motion.Enabled
            ? new SlideNavigationTransitionInfo
            {
                Effect = index >= _selectedIndex
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft,
            }
            : new SuppressNavigationTransitionInfo();
        ContentFrame.Navigate(typeof(SettingsPageHost), page.Factory(), transition);
        _selectedPage = id;
        _selectedIndex = index;
        AppTitleBar.Subtitle = page.Title;
        _settings.Set(LastPageKey, id);
    }

    // ---------------- 搜索 ----------------

    private void FocusSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        SearchBox.Focus(FocusState.Programmatic);
        if (SearchBox.Text.Trim().Length > 0) ShowResults(SearchBox.Text);
    }

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressSearch) return;
        var query = sender.Text.Trim();
        if (query.Length == 0)
        {
            HideSearch(clearText: false);
            return;
        }
        ShowResults(query);
    }

    private void ShowResults(string query)
    {
        var hits = _search.Query(query);
        SearchResults.ItemsSource = hits;
        SearchResults.SelectedIndex = -1;

        var empty = hits.Count == 0;
        SearchSummary.Text = empty
            ? "没有找到匹配的设置"
            : $"找到 {hits.Count} 项 · 点条目直接跳转，或用向下键在列表里选择";
        SearchEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SearchResults.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (SearchLayer.Visibility == Visibility.Visible) return;
        SearchLayer.Visibility = Visibility.Visible;
        WinIsland.Island.Motion.Reveal(SearchLayer, 240, 10);
    }

    private void HideSearch(bool clearText)
    {
        if (clearText && SearchBox.Text.Length > 0)
        {
            _suppressSearch = true;
            SearchBox.Text = "";
            _suppressSearch = false;
        }

        SearchResults.ItemsSource = null;
        SearchEmpty.Visibility = Visibility.Collapsed;
        SearchSummary.Text = "";
        SearchLayer.Visibility = Visibility.Collapsed;
    }

    private void Search_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Down && SearchLayer.Visibility == Visibility.Visible)
        {
            FocusResults();
            e.Handled = true;
            return;
        }

        if (e.Key != Windows.System.VirtualKey.Escape) return;
        if (SearchLayer.Visibility != Visibility.Visible) return;
        HideSearch(clearText: true);
        e.Handled = true;
    }

    /// <summary>↓ 从搜索框钻进结果列表：选中第一项，键盘党可以直接 Enter 打开。</summary>
    private void FocusResults()
    {
        if (SearchResults.ItemsSource is not IReadOnlyList<SettingsHit> { Count: > 0 }) return;
        if (SearchResults.SelectedIndex < 0) SearchResults.SelectedIndex = 0;
        SearchResults.Focus(FocusState.Programmatic);
        if (SearchResults.SelectedItem is { } selected)
        {
            SearchResults.ScrollIntoView(selected);
        }
    }

    private void SearchResults_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Enter:
                if (SearchResults.SelectedItem is SettingsHit hit)
                {
                    OpenHit(hit);
                    e.Handled = true;
                }
                break;

            case Windows.System.VirtualKey.Escape:
                HideSearch(clearText: true);
                SearchBox.Focus(FocusState.Programmatic);
                e.Handled = true;
                break;

            // 已经在第一项上再按 ↑：退回搜索框继续改关键词。
            case Windows.System.VirtualKey.Up when SearchResults.SelectedIndex <= 0:
                SearchBox.Focus(FocusState.Programmatic);
                e.Handled = true;
                break;
        }
    }

    private void Search_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (SearchResults.ItemsSource is not IReadOnlyList<SettingsHit> hits || hits.Count == 0) return;
        OpenHit(SearchResults.SelectedItem as SettingsHit ?? hits[0]);
    }

    private void SearchResults_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SettingsHit hit) OpenHit(hit);
    }

    private void CloseSearch_Click(object sender, RoutedEventArgs e) => HideSearch(clearText: true);

    private async void OpenHit(SettingsHit hit)
    {
        try
        {
            HideSearch(clearText: true);
            _pendingReveal = (hit.Text, hit.Ordinal);

            var item = FindItem(hit.PageId);
            if (item == null) return;

            EnsureGroupExpanded(item);
            if (!ReferenceEquals(Nav.SelectedItem, item)) Nav.SelectedItem = item;
            Navigate(item);

            // 给新页面的布局一帧时间，再把命中的卡片滚进视野。
            await Task.Delay(160);
            RevealPending();
        }
        catch
        {
            // 搜索结果跳转失败不能把设置窗口带走；用户仍可手动点导航项。
        }
    }

    private void RevealPending()
    {
        if (_pendingReveal is not { } pending) return;
        _pendingReveal = null;
        if (ContentFrame.Content is not SettingsPageHost host) return;
        if (host.PageContent is not FrameworkElement root) return;
        SettingsSearchIndex.Reveal(root, pending.Text, pending.Ordinal);
    }
}
