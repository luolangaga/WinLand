using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using WinIsland.Core;
using WinIsland.Island;

namespace WinIsland.Settings;

/// <summary>
/// 带示意图的单选卡片：位置 / 水平对齐 / 外观 / 材质 / 自启共用。
/// 下拉框看不出"选了它会发生什么"，卡片直接把结果画出来——位置是一块迷你屏幕，
/// 外观与材质用 <see cref="IslandStyle"/> 的真实画刷画岛体预览，选中项用强调色描边。
/// 根元素是 Button（<c>ChoiceCardStyle</c> 自定义模板），点击、键盘与无障碍天然可用。
/// </summary>
internal sealed class ChoiceCard
{
    private static Color Accent => (ThemeBrush("AccentFillColorDefaultBrush", Color.FromArgb(255, 0, 120, 212)) as SolidColorBrush)?.Color ?? Color.FromArgb(255, 0, 120, 212);
    private static Color AccentSoft => Color.FromArgb(20, Accent.R, Accent.G, Accent.B);

    private readonly Button _root;
    private bool _selected;

    private ChoiceCard(string automationId, FrameworkElement? diagram, string title, string? caption)
    {
        var content = new StackPanel { Spacing = 8 };

        if (diagram != null)
        {
            diagram.HorizontalAlignment = HorizontalAlignment.Center;
            content.Children.Add(new Viewbox { Child = diagram, Height = 64, Stretch = Stretch.Uniform });
        }

        content.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = ThemeBrush("TextFillColorPrimaryBrush", Color.FromArgb(255, 255, 255, 255)),
        });

        if (!string.IsNullOrEmpty(caption))
        {
            content.Children.Add(new TextBlock
            {
                Text = caption,
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush", Color.FromArgb(255, 144, 144, 149)),
            });
        }

        _root = new Button
        {
            Style = (Style)Application.Current.Resources["ChoiceCardStyle"],
            Content = content,
            // 无示意图的卡片只有标题 + 说明：说明在窄对话框里会折成两行，92 会被裁掉最后一行
            MinHeight = diagram == null ? 104 : 140,
        };
        AutomationProperties.SetAutomationId(_root, automationId);
        AutomationProperties.SetName(_root, title);
        _root.ActualThemeChanged += (_, _) => UpdateSelectionVisual();
        UpdateSelectionVisual();
    }

    public Button Root => _root;

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            UpdateSelectionVisual();
        }
    }

    public bool IsEnabled
    {
        get => _root.IsEnabled;
        set => _root.IsEnabled = value;
    }

    /// <summary>创建卡片；用户点击（或键盘 Enter/Space、UIA Invoke）时触发 <paramref name="onSelect"/>。</summary>
    public static ChoiceCard Build(
        string automationId,
        FrameworkElement? diagram,
        string title,
        string? caption,
        Action onSelect)
    {
        var card = new ChoiceCard(automationId, diagram, title, caption);
        card._root.Click += (_, _) => onSelect();
        return card;
    }

    /// <summary>把一组卡片等宽铺进一行（星号列 + 10px 间距），同一行里尺寸完全一致。</summary>
    public static void FillRow(Grid row, params ChoiceCard[] cards)
    {
        row.Children.Clear();
        row.ColumnDefinitions.Clear();
        row.RowDefinitions.Clear();
        row.ColumnSpacing = 10;
        row.RowSpacing = 10;
        for (int i = 0; i < cards.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(cards[i].Root, i);
            row.Children.Add(cards[i].Root);
        }
    }

    /// <summary>
    /// 把一组卡片铺进「每行至多 <paramref name="perRow"/> 张」的网格。显示器卡片用这个：
    /// 屏的数量随机器变（1 到 4+），一行塞 5 张星号列会把标题压成三条字。
    /// </summary>
    public static void FillGrid(Grid grid, int perRow, params ChoiceCard[] cards)
    {
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnSpacing = 10;
        grid.RowSpacing = 10;

        perRow = Math.Max(1, perRow);
        int rows = (cards.Length + perRow - 1) / perRow;

        for (int c = 0; c < perRow; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < rows; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < cards.Length; i++)
        {
            Grid.SetRow(cards[i].Root, i / perRow);
            Grid.SetColumn(cards[i].Root, i % perRow);
            grid.Children.Add(cards[i].Root);
        }
    }

    private void UpdateSelectionVisual()
    {
        AutomationProperties.SetHelpText(_root, _selected ? "已选中" : "选择此选项");
        _root.Background = _selected
            ? new SolidColorBrush(AccentSoft)
            : ThemeBrush("CardBackgroundFillColorDefaultBrush", Color.FromArgb(13, 255, 255, 255));
        _root.BorderBrush = _selected
            ? new SolidColorBrush(Accent)
            : ThemeBrush("CardStrokeColorDefaultBrush", Color.FromArgb(26, 255, 255, 255));
    }

    // ---- 示意图 ----

    /// <summary>
    /// 迷你屏幕示意图：<paramref name="bottom"/> 为 true 时岛嵌进底部任务栏（屏幕模型里那条浅色条），
    /// false 时贴在屏幕顶部；<paramref name="horizontal"/> 0 居中 / 1 靠左 / 2 靠右。
    /// </summary>
    public static FrameworkElement ScreenDiagram(bool bottom, int horizontal)
    {
        var screen = new Border
        {
            Width = 120,
            Height = 76,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(255, 30, 30, 36)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            BorderThickness = new Thickness(1),
        };

        var inner = new Grid();
        screen.Child = inner;

        inner.Children.Add(new Border
        {
            Height = 18,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(Color.FromArgb(54, 255, 255, 255)),
            CornerRadius = new CornerRadius(0, 0, 5, 5),
        });

        inner.Children.Add(new Border
        {
            Width = 44,
            Height = 13,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Accent),
            HorizontalAlignment = horizontal switch
            {
                1 => HorizontalAlignment.Left,
                2 => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Center,
            },
            VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top,
            Margin = new Thickness(
                horizontal == 1 ? 10 : 0,
                bottom ? 0 : 8,
                horizontal == 2 ? 10 : 0,
                bottom ? 3 : 0),
        });

        return screen;
    }

    /// <summary>
    /// 多显示器示意图：画一块或两块屏。<paramref name="selectedIndex"/> 标出当前这张卡代表哪块屏
    /// （0 = 左/主、1 = 右/副；-1 = 没有选中态），<paramref name="primaryIndex"/> 标主屏（粗描边）。
    /// 用于「岛锚定到哪块屏」的卡片 —— 单显示器机器上只画一块，不该看到假的第二块屏。
    /// </summary>
    public static FrameworkElement DisplayDiagram(int count, int selectedIndex, int primaryIndex)
    {
        var frame = new Grid { Width = 120, Height = 76 };
        count = Math.Clamp(count, 1, 2);

        var host = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        for (int i = 0; i < count; i++)
        {
            bool isPrimary = i == primaryIndex;
            bool isSelected = i == selectedIndex;

            host.Children.Add(new Border
            {
                Width = count == 2 ? 54 : 76,
                Height = count == 2 ? 40 : 54,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(isSelected
                    ? AccentSoft
                    : isPrimary
                        ? Color.FromArgb(255, 34, 34, 40)
                        : Color.FromArgb(255, 26, 26, 31)),
                BorderBrush = new SolidColorBrush(isSelected ? Accent : Color.FromArgb(56, 255, 255, 255)),
                BorderThickness = new Thickness(isPrimary || isSelected ? 2 : 1),
                Child = new Border
                {
                    Width = count == 2 ? 18 : 26,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = new SolidColorBrush(isSelected ? Accent : Color.FromArgb(70, 255, 255, 255)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 6, 0, 0),
                },
            });
        }

        frame.Children.Add(host);
        return frame;
    }

    /// <summary>「自动跟随鼠标」卡的示意图：一块屏 + 一个指针图标，点明"这是跟随光标"。</summary>
    public static FrameworkElement AutoDisplayDiagram()
    {
        var frame = new Grid { Width = 120, Height = 76 };
        frame.Children.Add(new Border
        {
            Width = 82,
            Height = 56,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromArgb(255, 30, 30, 36)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Border
            {
                Width = 30,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Background = new SolidColorBrush(Accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 7, 0, 0),
            },
        });

        // 指针：一个实心三角 + 尾部，摆在屏的右下侧，表示"光标在哪块屏、岛就去哪块"
        var cursor = new FontIcon
        {
            Glyph = "\uE8B0", // Segoe Fluent Icons: Mouse
            FontSize = 20,
            Foreground = new SolidColorBrush(Accent),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 4),
        };
        frame.Children.Add(cursor);
        return frame;
    }

    /// <summary>外观风格预览：Apple 黑胶囊 / Fluent 小圆角 + 描边，画刷直接取自 <see cref="IslandStyle"/>。</summary>
    public static FrameworkElement StylePreview(IslandStyleKind style)
        => PreviewFrame(
            style,
            materialApplied: style == IslandStyleKind.Fluent,
            FlatWallpaper(),
            SystemTheme.IsLight);

    /// <summary>材质预览：Acrylic 高透（彩色壁纸从底下透出来）/ Mica 偏不透明（低饱和壁纸色）。</summary>
    public static FrameworkElement MaterialPreview(IslandMaterialKind material)
        => PreviewFrame(
            IslandStyleKind.Fluent,
            materialApplied: material == IslandMaterialKind.Acrylic,
            Wallpaper(vivid: material == IslandMaterialKind.Acrylic),
            SystemTheme.IsLight);

    /// <summary>风格预览的底：一整块中性色，注意力留给岛体本身（跟着主题明暗，否则浅色下白胶囊看不见）。</summary>
    private static Brush FlatWallpaper()
        => new SolidColorBrush(SystemTheme.IsLight
            ? Color.FromArgb(255, 244, 244, 246)
            : Color.FromArgb(255, 20, 20, 24));

    /// <summary>
    /// 材质预览的底：深色主题配深色壁纸、浅色主题配浅色壁纸 —— 材质演示的本来就是"墙纸透过来多少"，
    /// 壁纸和岛体主题对不上就看不出在演示什么。
    /// </summary>
    private static Brush Wallpaper(bool vivid)
    {
        bool light = SystemTheme.IsLight;
        var stops = vivid
            ? light
                ? new[] { Color.FromArgb(255, 127, 178, 240), Color.FromArgb(255, 199, 155, 232), Color.FromArgb(255, 127, 216, 203) }
                : new[] { Color.FromArgb(255, 47, 111, 224), Color.FromArgb(255, 176, 79, 216), Color.FromArgb(255, 47, 156, 143) }
            : light
                ? new[] { Color.FromArgb(255, 214, 220, 231), Color.FromArgb(255, 228, 219, 236) }
                : new[] { Color.FromArgb(255, 58, 66, 84), Color.FromArgb(255, 78, 62, 92) };

        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        for (int i = 0; i < stops.Length; i++)
        {
            brush.GradientStops.Add(new GradientStop
            {
                Offset = stops.Length == 1 ? 0 : i / (double)(stops.Length - 1),
                Color = stops[i],
            });
        }

        return brush;
    }

    private static FrameworkElement PreviewFrame(IslandStyleKind style, bool materialApplied, Brush wallpaper, bool light)
    {
        var frame = new Grid { Width = 120, Height = 76 };
        frame.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = wallpaper,
            BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            BorderThickness = new Thickness(1),
        });

        const double height = 30;
        var stroke = IslandStyle.CreateStroke(style, light);
        var pill = new Border
        {
            Width = 96,
            Height = height,
            CornerRadius = new CornerRadius(IslandStyle.ResolveRadius(style, height, expanded: false)),
            Background = IslandStyle.CreateSurfaceFill(style, materialApplied, light),
            BorderBrush = stroke,
            BorderThickness = stroke == null ? new Thickness(0) : new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var content = new Grid();
        content.Children.Add(new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Accent),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        });
        content.Children.Add(new Border
        {
            Width = 42,
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = new SolidColorBrush(IslandStyle.IsLightChrome(style, light) ? Color.FromArgb(170, 28, 28, 30) : Color.FromArgb(170, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(30, 0, 0, 0),
        });
        pill.Child = content;

        frame.Children.Add(pill);
        return frame;
    }

    private static Brush ThemeBrush(string key, Color fallback)
        => Application.Current.Resources[key] as Brush ?? new SolidColorBrush(fallback);
}
