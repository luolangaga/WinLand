using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinIsland.Core;
using WinIsland.Island;

namespace WinIsland.Modules.Osd;

/// <summary>
/// 麦克风占用的常驻卡视图。紧凑 26 号图标 + 应用名 + 计时；展开按同一套 morph 放大，
/// 底部补一行"点击回到应用"（点卡片由宿主转给 <c>OnTap</c>，这里只负责长相）。
/// </summary>
public sealed partial class MicrophoneIslandView : UserControl, IMorphView
{
    private readonly MorphProgress _morph;

    internal MicrophoneIslandView()
    {
        InitializeComponent();
        _morph = new MorphProgress(ApplyMorph);

        Loaded += (_, _) => ApplyMorph(_morph.Value);
        Unloaded += (_, _) => _morph.Complete();
    }

    UIElement IMorphView.View => this;

    /// <summary>更新卡片内容；时长每秒刷一次，应用名只在变了的时候换（顺带换提示里的名字）。</summary>
    internal void Apply(string app, TimeSpan duration)
    {
        if (!string.Equals(AppText.Text, app, StringComparison.Ordinal))
        {
            AppText.Text = app;
            HintText.Text = $"点击卡片回到 {app}";
        }

        DurationText.Text = Format(duration);
    }

    public void AnimateToExpanded(TimeSpan duration) => SetExpanded(true, duration);

    public void AnimateToCompact(TimeSpan duration) => SetExpanded(false, duration);

    private void SetExpanded(bool expanded, TimeSpan duration)
    {
        AppText.FontWeight = expanded ? FontWeights.SemiBold : FontWeights.Normal;
        _morph.To(expanded ? 1 : 0, duration);
    }

    private void ApplyMorph(double p)
    {
        RootGrid.Padding = new Thickness(10 + 4 * p, 12 * p, 14 + 6 * p, 10 * p);
        MainGrid.ColumnSpacing = 10 + 4 * p;

        MicChip.Width = MicChip.Height = 26 + 18 * p;
        ChipBackground.CornerRadius = new CornerRadius(8 + 5 * p);
        MicIcon.FontSize = 13 + 8 * p;

        AppText.FontSize = 12 + 4 * p;
        StateText.FontSize = 10.5 + 1.5 * p;
        DurationText.FontSize = 12 + 6 * p;

        // 紧凑态留给状态那行只有一百来像素，"正在使用麦克风"会被切成"正在使用…"，
        // 展开后再补全 —— 短句在窄卡上更像一句人话。
        StateText.Text = p >= 0.5 ? "正在使用麦克风" : "正在录音";

        HintText.Height = 20 * p;
        HintText.Opacity = p;
    }

    private static string Format(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes:00}:{duration.Seconds:00}";
    }
}
