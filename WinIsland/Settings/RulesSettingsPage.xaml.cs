using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinIsland.Core;
using WinIsland.Core.Plugins;
using WinIsland.Island;

namespace WinIsland.Settings;

/// <summary>
/// 「岛体规则」设置页：按前台应用 / 全屏 / 最大化 / 媒体播放 / 时间段这些条件，
/// 自动把岛体切成 正常 / 小色条 / 完全隐藏，也可以临时把某个插件钉成小岛常驻。
///
/// 两条编辑路径共用同一份模型（<see cref="IslandRules"/>）：
/// 可视化编辑器负责日常，JSON 源码编辑器负责「编程式」的高自定义（通配符、正则、注释、分享）。
/// </summary>
public sealed partial class RulesSettingsPage : UserControl
{
    private readonly ISettingsStore _settings;
    private readonly PluginHost _plugins;
    private readonly IslandWindow _island;
    private readonly DispatcherQueueTimer _timer;

    private IslandRuleDocument _document = new();
    private Dictionary<string, string> _pluginNames = new();
    private bool _loading = true;
    /// <summary>源码框里有未应用的修改 —— 列表操作不能悄悄把它覆盖掉。</summary>
    private bool _jsonDirty;
    /// <summary>正在由代码写入 <see cref="JsonBox"/>（此时不算用户修改）。</summary>
    private bool _syncingJson;

    public RulesSettingsPage(ISettingsStore settings, PluginHost plugins, IslandWindow island)
    {
        _settings = settings;
        _plugins = plugins;
        _island = island;

        InitializeComponent();

        JsonBox.TextChanged += JsonBox_TextChanged;

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => EvaluateNow();

        Loaded += (_, _) =>
        {
            _timer.Start();
            _ = MediaPresence.Shared.RefreshAsync();
            EvaluateNow();
        };
        Unloaded += (_, _) => _timer.Stop();

        Load();
        _loading = false;
    }

    private void Load()
    {
        RulesToggle.IsOn = _settings.Get(IslandRules.EnabledKey, true);

        var (document, error) = IslandRules.Parse(_settings.Get<string?>(IslandRules.SettingKey, null));
        _document = document;

        RebuildList();
        RefreshJson();
        JsonStatus.Text = error == null
            ? "这里的改动只在你点「应用源码」后生效；解析失败不会动现有规则。"
            : $"现有规则读取失败：{error}";
    }

    private void Save(bool regenerateJson = true)
    {
        _settings.Set(IslandRules.SettingKey, IslandRules.Serialize(_document));
        if (regenerateJson)
        {
            if (_jsonDirty)
            {
                // 用户正在源码框里写东西（或改了还没应用）：列表保存不能把它冲掉。
                JsonStatus.Text = "规则列表已保存；源码框里还有未应用的修改，点「应用源码」会用它覆盖列表。";
            }
            else
            {
                RefreshJson();
            }
        }
        RebuildList();
        EvaluateNow();
    }

    private void JsonBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingJson) return;
        _jsonDirty = true;
        JsonStatus.Text = "源码有未应用的修改 —— 点「应用源码」后才会生效。";
    }

    private void RulesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Set(IslandRules.EnabledKey, RulesToggle.IsOn);
        EvaluateNow();
    }

    // ---- 规则列表 ----

    private void RebuildList()
    {
        _pluginNames = _plugins.Plugins
            .GroupBy(p => p.Id)
            .ToDictionary(g => g.Key, g => g.First().Name);

        RuleList.Children.Clear();
        int count = _document.Rules.Count;
        int enabled = _document.Rules.Count(r => r.Enabled);
        RuleCountText.Text = count == 0 ? "还没有规则" : $"共 {count} 条 · {enabled} 条启用";
        EmptyHint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < count; i++) RuleList.Children.Add(BuildRuleRow(_document.Rules[i], i));
    }

    private UIElement BuildRuleRow(IslandRule rule, int index)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            IsChecked = rule.Enabled,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(check, rule.Enabled ? "停用这条规则" : "启用这条规则");
        AutomationProperties.SetAutomationId(check, $"Rule.{rule.Id}.Enabled");
        AutomationProperties.SetName(check, $"启用规则 {rule.Name}");
        check.Checked += (_, _) => SetRuleEnabled(rule, true);
        check.Unchecked += (_, _) => SetRuleEnabled(rule, false);

        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = rule.Enabled ? 1.0 : 0.55,
        };
        text.Children.Add(new TextBlock
        {
            Text = rule.Name,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = IslandRules.Describe(rule, PluginName),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(IconButton("\uE70E", "上移", () => MoveRule(rule, -1), index > 0));
        actions.Children.Add(IconButton("\uE70D", "下移", () => MoveRule(rule, 1), index < _document.Rules.Count - 1));
        actions.Children.Add(IconButton("\uE70F", "编辑", () => _ = EditRuleAsync(rule)));
        actions.Children.Add(IconButton("\uE8C8", "复制一条", () => DuplicateRule(rule)));
        actions.Children.Add(IconButton("\uE74D", "删除", () => _ = DeleteRuleAsync(rule)));

        Grid.SetColumn(text, 1);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(check);
        grid.Children.Add(text);
        grid.Children.Add(actions);

        return new Border
        {
            Child = grid,
            Padding = new Thickness(2, 6, 2, 8),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
    }

    private static Button IconButton(string glyph, string tooltip, Action action, bool enabled = true)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            IsEnabled = enabled,
        };
        ToolTipService.SetToolTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => action();
        return button;
    }

    private void SetRuleEnabled(IslandRule rule, bool enabled)
    {
        if (rule.Enabled == enabled) return;
        rule.Enabled = enabled;
        // Save() 会重建列表，也就是把正在派发 Checked/Unchecked 的这个 CheckBox 从树上摘掉；
        // 排到下一轮再重建，避免在事件处理中途销毁事件源。
        if (!DispatcherQueue.TryEnqueue(() => Save())) Save();
    }

    private void MoveRule(IslandRule rule, int delta)
    {
        int index = _document.Rules.IndexOf(rule);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= _document.Rules.Count) return;
        (_document.Rules[index], _document.Rules[target]) = (_document.Rules[target], _document.Rules[index]);
        Save();
    }

    private void DuplicateRule(IslandRule rule)
    {
        int index = _document.Rules.IndexOf(rule);
        var copy = rule.Clone();
        copy.Name = string.IsNullOrWhiteSpace(rule.Name) ? "规则副本" : rule.Name + " 副本";
        _document.Rules.Insert(index < 0 ? 0 : index + 1, copy);
        Save();
    }

    private async Task DeleteRuleAsync(IslandRule rule)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除规则",
            Content = $"确定删除「{rule.Name}」？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _document.Rules.Remove(rule);
        Save();
    }

    // ---- 新建 / 编辑 ----

    private async void AddRule_Click(object sender, RoutedEventArgs e) => await EditRuleAsync(null);

    private async Task EditRuleAsync(IslandRule? source)
    {
        bool isNew = source == null;
        var draft = source == null
            ? new IslandRule
            {
                Id = IslandRules.NewId(),
                Name = "新规则",
                Then = new RuleThen { Mode = RuleDisplayMode.Strip },
            }
            : CopyRule(source);

        var nameBox = new TextBox
        {
            Header = "名称",
            Text = draft.Name,
            PlaceholderText = "例如：剪映全屏时收成小色条",
        };

        var processNames = RunningProcessNames();
        var processBox = new AutoSuggestBox
        {
            Header = "前台应用",
            Text = draft.When.Process ?? "",
            PlaceholderText = "clash.exe；支持 * 通配、; 分隔多个、! 排除",
            ItemsSource = processNames,
        };
        processBox.TextChanged += (_, args) =>
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            string query = processBox.Text.Trim();
            processBox.ItemsSource = string.IsNullOrEmpty(query)
                ? processNames
                : processNames.Where(n => n.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(40).ToList();
        };

        var titleBox = new TextBox
        {
            Header = "窗口标题",
            Text = draft.When.Title ?? "",
            PlaceholderText = "包含这段文字即可；/正则/ 写法；! 开头表示「不包含」",
        };

        var fullscreen = TriState("全屏", draft.When.Fullscreen, "是全屏", "不是全屏");
        var maximized = TriState("最大化", draft.When.Maximized, "已最大化", "未最大化");
        var media = TriState("媒体", draft.When.MediaPlaying, "正在播放", "没有播放");
        var content = TriState("岛内内容", draft.When.HasContent, "有内容", "没有内容");

        // 四个条件排成一行：对话框只有 520 宽，两行会把「满足条件时」的三张卡挤到滚动区外面
        var triGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int i = 0; i < 4; i++)
            triGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        triGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddToGrid(triGrid, fullscreen, 0, 0);
        AddToGrid(triGrid, maximized, 0, 1);
        AddToGrid(triGrid, media, 0, 2);
        AddToGrid(triGrid, content, 0, 3);

        var timeBox = new TextBox
        {
            Header = "时间段（本地时间）",
            Text = draft.When.Time ?? "",
            PlaceholderText = "例如 22:00-07:00；多个用逗号分隔；留空不限",
        };

        var modeGrid = new Grid();
        ChoiceCard? normalCard = null, stripCard = null, hideCard = null;

        RuleDisplayMode selectedMode = draft.Then.Mode;
        void SelectMode(RuleDisplayMode mode)
        {
            selectedMode = mode;
            if (normalCard != null) normalCard.IsSelected = mode == RuleDisplayMode.Normal;
            if (stripCard != null) stripCard.IsSelected = mode == RuleDisplayMode.Strip;
            if (hideCard != null) hideCard.IsSelected = mode == RuleDisplayMode.Hide;
        }

        normalCard = ChoiceCard.Build("rule.mode.normal", null, "正常显示", "照常置顶，不避让", () => SelectMode(RuleDisplayMode.Normal));
        stripCard = ChoiceCard.Build("rule.mode.strip", null, "显示小色条", "藏起岛体，边缘留一条色条", () => SelectMode(RuleDisplayMode.Strip));
        hideCard = ChoiceCard.Build("rule.mode.hide", null, "完全隐藏", "岛体与色条都不显示", () => SelectMode(RuleDisplayMode.Hide));
        ChoiceCard.FillRow(modeGrid, normalCard, stripCard, hideCard);
        SelectMode(draft.Then.Mode);

        var pluginCombo = new ComboBox
        {
            Header = "规则生效时临时常驻（可选）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var pluginIds = new List<string?> { null };
        pluginCombo.Items.Add("不改变（按优先级）");
        foreach (var plugin in _plugins.Plugins.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            pluginCombo.Items.Add($"{plugin.Name}（{plugin.Id}）");
            pluginIds.Add(plugin.Id);
        }
        if (!string.IsNullOrWhiteSpace(draft.Then.PinPlugin) && !pluginIds.Contains(draft.Then.PinPlugin))
        {
            pluginCombo.Items.Add($"{draft.Then.PinPlugin}（已不在插件列表里）");
            pluginIds.Add(draft.Then.PinPlugin);
        }
        pluginCombo.SelectedIndex = Math.Max(0, pluginIds.IndexOf(draft.Then.PinPlugin));

        var errorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        var body = new StackPanel { Spacing = 12, Width = 520 };
        body.Children.Add(nameBox);
        body.Children.Add(processBox);
        body.Children.Add(titleBox);
        body.Children.Add(triGrid);
        body.Children.Add(timeBox);
        body.Children.Add(new TextBlock
        {
            Text = "满足条件时",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 6, 0, 0),
        });
        body.Children.Add(modeGrid);
        body.Children.Add(pluginCombo);
        body.Children.Add(new TextBlock
        {
            Text = "没填的条件表示「不限制」；填了多项就要同时满足。正则写法：标题填 /片头|预告/ 这样。",
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = isNew ? "新建规则" : "编辑规则",
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 560,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
        };

        IslandRule? result = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var candidate = new IslandRule
            {
                Id = draft.Id,
                Name = string.IsNullOrWhiteSpace(nameBox.Text) ? "未命名规则" : nameBox.Text.Trim(),
                Enabled = draft.Enabled,
                When = new RuleWhen
                {
                    Process = EmptyToNull(processBox.Text),
                    Title = EmptyToNull(titleBox.Text),
                    Class = draft.When.Class,      // 窗口类名只在源码里编辑，这里原样保留
                    Fullscreen = ReadTriState(fullscreen),
                    Maximized = ReadTriState(maximized),
                    MediaPlaying = ReadTriState(media),
                    HasContent = ReadTriState(content),
                    Time = EmptyToNull(timeBox.Text),
                },
                Then = new RuleThen
                {
                    Mode = selectedMode,
                    PinPlugin = pluginCombo.SelectedIndex > 0 ? pluginIds[pluginCombo.SelectedIndex] : null,
                },
            };

            // 复用解析器做校验与规范化（坏正则/坏时间段在这里被拦住，不会写进设置）
            var (checkedDocument, error) = IslandRules.Parse(IslandRules.Serialize(new[] { candidate }));
            if (error != null)
            {
                errorText.Text = error;
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            result = checkedDocument.Rules[0];
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || result == null) return;

        if (source == null)
        {
            _document.Rules.Insert(0, result);
        }
        else
        {
            int index = _document.Rules.IndexOf(source);
            if (index >= 0) _document.Rules[index] = result;
            else _document.Rules.Insert(0, result);
        }

        Save();
    }

    private static IslandRule CopyRule(IslandRule rule) => new()
    {
        Id = rule.Id,
        Name = rule.Name,
        Enabled = rule.Enabled,
        When = rule.When.Clone(),
        Then = rule.Then.Clone(),
    };

    private static ComboBox TriState(string header, bool? value, string yes, string no)
    {
        var box = new ComboBox
        {
            Header = header,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = value is null ? 0 : value.Value ? 1 : 2,
        };
        box.Items.Add("不限");
        box.Items.Add(yes);
        box.Items.Add(no);
        return box;
    }

    private static bool? ReadTriState(ComboBox box) => box.SelectedIndex switch
    {
        1 => true,
        2 => false,
        _ => null,
    };

    private static void AddToGrid(Grid grid, FrameworkElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static string? EmptyToNull(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static List<string> RunningProcessNames()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.MainWindowHandle == nint.Zero) continue;
                names.Add(process.ProcessName + ".exe");
            }
            catch
            {
                // 受保护/已退出的进程读不到信息，跳过
            }
            finally
            {
                process.Dispose();
            }
        }
        return names.ToList();
    }

    // ---- 示例 ----

    private void AddPresetFullscreenStrip_Click(object sender, RoutedEventArgs e)
        => AddPreset("全屏时收成小色条", new RuleWhen { Fullscreen = true }, RuleDisplayMode.Strip);

    private void AddPresetFullscreenHide_Click(object sender, RoutedEventArgs e)
        => AddPreset("全屏时完全隐藏", new RuleWhen { Fullscreen = true }, RuleDisplayMode.Hide);

    private void AddPresetBrowserMaximized_Click(object sender, RoutedEventArgs e)
        => AddPreset(
            "浏览器最大化时收成小色条",
            new RuleWhen
            {
                Process = "chrome.exe; msedge.exe; firefox.exe; brave.exe; opera.exe; 360se.exe; 360chrome.exe",
                Maximized = true,
                Fullscreen = false, // 全屏视频不算「最大化」，别把全屏避让顶掉
            },
            RuleDisplayMode.Strip);

    private void AddPresetIdle_Click(object sender, RoutedEventArgs e)
        => AddPreset("没有内容时收成小色条", new RuleWhen { HasContent = false, Fullscreen = false }, RuleDisplayMode.Strip);

    private void AddPresetMediaPin_Click(object sender, RoutedEventArgs e)
        => AddPreset("放音乐时让音乐常驻", new RuleWhen { MediaPlaying = true, Fullscreen = false }, RuleDisplayMode.Normal, "media");

    private void AddPreset(string name, RuleWhen when, RuleDisplayMode mode, string? pinPlugin = null)
    {
        _document.Rules.Insert(0, new IslandRule
        {
            Id = IslandRules.NewId(),
            Name = name,
            When = when,
            Then = new RuleThen { Mode = mode, PinPlugin = pinPlugin },
        });
        Save();
        JsonStatus.Text = $"已添加示例「{name}」，放在列表顶部；需要的话用行尾的上移/下移调整顺序。";
    }

    // ---- JSON 源码 ----

    private void RefreshJson()
    {
        _syncingJson = true;
        JsonBox.Text = IslandRules.Serialize(_document);
        _syncingJson = false;
        _jsonDirty = false;
    }

    private void ApplyJson_Click(object sender, RoutedEventArgs e)
    {
        var (document, error) = IslandRules.Parse(JsonBox.Text);
        if (error != null)
        {
            JsonStatus.Text = "✗ " + error;
            return;
        }

        _document = document;
        _settings.Set(IslandRules.SettingKey, IslandRules.Serialize(_document));
        RebuildList();
        RefreshJson();
        JsonStatus.Text = _document.Rules.Count == 0
            ? "已应用：当前没有规则。"
            : $"已应用 {_document.Rules.Count} 条规则。";
        EvaluateNow();
    }

    private void RegenerateJson_Click(object sender, RoutedEventArgs e)
    {
        RefreshJson();
        JsonStatus.Text = "已按当前规则列表重新生成源码。";
    }

    private void FormatJson_Click(object sender, RoutedEventArgs e)
    {
        var (document, error) = IslandRules.Parse(JsonBox.Text);
        if (error != null)
        {
            JsonStatus.Text = "✗ " + error;
            return;
        }

        JsonBox.Text = IslandRules.Serialize(document);
        JsonStatus.Text = "已格式化；点「应用源码」后生效。";
    }

    // ---- 实时状态 ----

    private void EvaluateNow()
    {
        if (_loading) return;

        var display = DisplayResolver.Resolve(
            _settings.Get(DisplayResolver.SettingKey, DisplayResolver.DisplayAuto),
            new Win32.RECT());
        var area = new Win32.RECT
        {
            Left = display.X,
            Top = display.Y,
            Right = display.Right,
            Bottom = display.Bottom,
        };

        bool fullscreen = Win32.IsFullscreenForeground(area);
        var app = Win32.GetForegroundApp();
        MediaPresence.Shared.Tick();
        bool playing = MediaPresence.Shared.IsPlaying;
        bool hasContent = _island.LiveContentPresent;

        string foreground = app == null
            ? "本程序 / 桌面"
            : $"{app.Value.Name}「{Truncate(app.Value.Title, 36)}」";
        NowContextText.Text =
            $"前台：{foreground} · 全屏：{(fullscreen ? "是" : "否")} · 最大化：{(app?.Maximized == true ? "是" : "否")}"
            + $" · 媒体：{(playing ? "播放中" : "未播放")}{(MediaPresence.Shared.Available ? "" : "（不可用）")}"
            + $" · 岛内：{(hasContent ? "有内容" : "空")}";

        bool rulesEnabled = RulesToggle.IsOn;
        var context = new RuleContext(
            app?.Name, app?.Path, app?.Title, app?.ClassName,
            fullscreen, app?.Maximized ?? false, playing, hasContent, DateTime.Now);
        var matched = rulesEnabled ? IslandRules.Match(_document.Rules, context) : null;
        var baseMode = IslandRules.BaseMode(
            fullscreen,
            _settings.Get("island.fullscreen", "strip"),
            _settings.Get("island.idleEdgeHide", false),
            hasContent);

        if (!rulesEnabled)
        {
            NowResultText.Text = $"规则已关闭 → {IslandRules.DescribeMode(baseMode)}";
            NowDetailText.Text = "打开上面的开关，规则才会参与判断。";
        }
        else if (matched != null)
        {
            NowResultText.Text = $"命中「{matched.Name}」→ {IslandRules.DescribeThen(matched.Then, PluginName)}";
            NowDetailText.Text = IslandRules.DescribeWhen(matched.When);
        }
        else
        {
            NowResultText.Text = $"没有规则命中 → 按通用设置：{IslandRules.DescribeMode(baseMode)}";
            NowDetailText.Text = "通用设置在「通用 → 全屏与缩放 / 空闲时贴边隐藏」。";
        }
    }

    private string PluginName(string id)
        => _pluginNames.TryGetValue(id, out var name) ? name : id;

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}
