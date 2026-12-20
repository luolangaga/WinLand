using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using WinIsland.Core;

namespace WinIsland.Island;

/// <summary>
/// 岛体 HUD（音量 / 亮度 / 任意插件进度）的视图：一条比紧凑小岛略大一点的胶囊，
/// 背景里那层浅色填充按 <see cref="IslandHudContent.Value"/> 从左向右铺满，带组合级补间。
///
/// 填充用 <c>Visual.Scale</c> 横向缩放而不是改 Width：Scale 是渲染属性，不触发布局，
/// 连续更新时合成器会从"当前值"续着走（<see cref="Motion.Vector"/> 的 StartingValue），
/// 不会每 120ms 从头重播一条补间。
/// </summary>
internal sealed class HudView
{
    public const double Width = 250;
    public const double Height = 44;
    public const double FillMs = 180;

    public static readonly Size Size = new(Width, Height);

    private const double IconSize = 14;
    private const double LabelSize = 12.5;
    private const double ValueSize = 13;
    private const double ValueWidth = 44;

    private readonly Grid _root;
    private readonly Rectangle _fill;
    private readonly FontIcon _icon;
    private readonly TextBlock _label;
    private readonly TextBlock _value;
    private readonly bool _light;

    private Color? _accent;

    public HudView(IslandHudContent content, IslandStyleKind style, bool light, double radius)
    {
        _light = light;
        _accent = content.AccentColor;

        _fill = new Rectangle
        {
            Fill = IslandStyle.CreateHudFill(content.AccentColor, light),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            // 填充自己就是圆角矩形：横向缩放时左右端始终是圆的，不会在角落露出方块边。
            RadiusX = radius,
            RadiusY = radius,
        };

        _icon = new FontIcon
        {
            FontSize = IconSize,
            Foreground = IslandStyle.CreateMessageTitleBrush(light),
            VerticalAlignment = VerticalAlignment.Center,
        };

        _label = new TextBlock
        {
            FontSize = LabelSize,
            Foreground = IslandStyle.CreateMessageTextBrush(light),
            VerticalAlignment = VerticalAlignment.Center,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _value = new TextBlock
        {
            FontSize = ValueSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = IslandStyle.CreateMessageTitleBrush(light),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
            MinWidth = ValueWidth,
            MaxLines = 1,
        };

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _icon, _label },
        };

        var row = new Grid
        {
            Padding = new Thickness(12, 0, 14, 0),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(_value, 2);
        row.Children.Add(left);
        row.Children.Add(_value);

        _root = new Grid
        {
            Width = Width,
            Height = Height,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _root.Children.Add(_fill);
        _root.Children.Add(row);

        Apply(content, animate: false);
    }

    public UIElement Root => _root;

    /// <summary>最近一次渲染的内容（换主题时宿主按它重建一份）。</summary>
    public IslandHudContent Source { get; private set; } = new();

    public void Apply(IslandHudContent content, bool animate)
    {
        Source = content;

        _icon.Glyph = string.IsNullOrWhiteSpace(content.Glyph) ? "\uE9D9" : content.Glyph;
        _label.Text = content.Label ?? string.Empty;
        _label.Visibility = string.IsNullOrEmpty(content.Label) ? Visibility.Collapsed : Visibility.Visible;

        double value = Math.Clamp(content.Value, 0d, 1d);
        _value.Text = content.ValueText ?? $"{Math.Round(value * 100):0}%";

        if (content.AccentColor != _accent)
        {
            _accent = content.AccentColor;
            _fill.Fill = IslandStyle.CreateHudFill(_accent, _light);
        }

        SetFill(value, animate);
    }

    private void SetFill(double value, bool animate)
    {
        var visual = Motion.Visual(_fill);
        if (!animate || !Motion.Enabled)
        {
            visual.StopAnimation("Scale");
            visual.Scale = new Vector3((float)value, 1f, 1f);
            return;
        }

        Motion.Vector(visual, "Scale", new Vector3((float)value, 1f, 1f), FillMs);
    }
}
