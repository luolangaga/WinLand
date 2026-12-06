using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using WinIsland.Core;
using WinIsland.Island;
using System.Numerics;

namespace WinIsland.Modules.Battery;

public sealed partial class BatteryIslandView : UserControl, IMorphView
{
    private readonly MorphProgress _morph;
    private bool _isExpanded;
    private readonly ProgressMotion _progressMotion;
    private int _shownPercent = -1;

    internal BatteryViewModel ViewModel { get; }

    UIElement IMorphView.View => this;

    internal BatteryIslandView(BatteryViewModel vm)
    {
        ViewModel = vm;
        InitializeComponent();
        _progressMotion = new ProgressMotion(ProgressBar, ProgressKnob);
        _morph = new MorphProgress(ApplyMorph);
        ProgressTrack.SizeChanged += (_, _) => UpdateProgressBar();

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        BatteryRing.SizeChanged += (_, _) => SyncRingSize();

        ElementCompositionPreview.SetIsTranslationEnabled(ChargingLabel, true);
        Motion.Visual(ChargingLabel).Properties.InsertVector3("Translation", new Vector3(8, 0, 0));

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _shownPercent = ViewModel.Percent;
        UpdateProgressArc();
        UpdateProgressBar();
        UpdateArcColor();
        UpdateCenterIcon();
        SyncGlow();
        SyncChargingLabel();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _morph.Complete();
        StopGlow();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        bool percentChanged = ViewModel.Percent != _shownPercent;
        _shownPercent = ViewModel.Percent;
        UpdateProgressArc();
        UpdateProgressBar();
        UpdateArcColor();
        UpdateCenterIcon();
        SyncGlow();
        SyncChargingLabel();
        // 电量真的跳了一格才点一下（首次上屏不算）：幅度小，因为插拔电源时它可能连着变。
        if (percentChanged && IsLoaded && e.PropertyName is nameof(BatteryViewModel.PercentText))
            CardInteraction.Pulse(PercentText, 1.03f);
    }

    private void UpdateProgressArc()
    {
        if (FgRing == null) return;
        FgRing.Value = Math.Clamp(ViewModel.Percent, 0, 100);
    }

    /// <summary>
    /// 原生 ProgressRing 不跟随容器拉伸（默认固定 32×32），而岛体这颗环的外框会在
    /// 26↔48 之间做尺寸 morph —— 展开/收起动画期间 SizeChanged 是逐帧触发的，这里跟着同步。
    /// </summary>
    private void SyncRingSize()
    {
        if (FgRing == null || BatteryRing == null) return;
        double size = BatteryRing.ActualWidth;
        if (size > 0)
        {
            FgRing.Width = size;
            FgRing.Height = size;
        }
    }

    private void UpdateProgressBar()
    {
        if (ProgressBar == null || ProgressTrack == null) return;
        if (ProgressTrack.ActualWidth <= 0) return;
        // 走 ProgressMotion 的内嵌裁剪，而不是对圆角矩形做 X 向缩放 —— 后者会把两端圆头拉成椭圆。
        _progressMotion.Set(Math.Clamp(ViewModel.Percent / 100.0, 0, 1), ProgressTrack.ActualWidth, CardDesign.Normal);
    }

    private void UpdateArcColor()
    {
        if (FgRing == null || ProgressBar == null) return;
        var c = ViewModel.BatteryColor;
        FgRing.Foreground = c;
        ProgressBar.Fill = c;
    }

    private void UpdateCenterIcon()
    {
        if (CenterIcon == null) return;
        CenterIcon.Glyph = ViewModel.BatteryGlyph;
    }

    public void AnimateToExpanded(TimeSpan duration) => SetExpanded(true, duration);
    public void AnimateToCompact(TimeSpan duration) => SetExpanded(false, duration);

    private void SetExpanded(bool expanded, TimeSpan duration)
    {
        _isExpanded = expanded;
        PercentText.Style = (Style)Resources[expanded ? "PercentExpandedStyle" : "PercentCompactStyle"];
        PercentText.FontWeight = expanded ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        SyncChargingLabel();
        _morph.To(expanded ? 1 : 0, duration);
        SyncGlow();
    }

    private void ApplyMorph(double p)
    {
        RootGrid.Padding = new Thickness(10 + 10 * p, 12 * p, 14 + 6 * p, 10 * p);
        MainGrid.ColumnSpacing = 10 + 4 * p;
        BatteryRing.Width = BatteryRing.Height = 26 + 22 * p;
        CenterIcon.FontSize = 10 + 8 * p;
        PercentText.FontSize = 12 + 10 * p;
        PowerText.FontSize = 11 + 2 * p;
        ExpandedPanel.Height = 66 * p;
        ExpandedPanel.Opacity = p;
        GlowLayer.Opacity = ViewModel.IsCharging ? p : 0;
    }

    /// <summary>
    /// 「正在充电」只活在紧凑态：展开后它让位给下面那行状态文字。
    /// 进出是同一段补间的两端（透明度 + 8px 位移），因此反复插拔电源不会跳变。
    /// </summary>
    private void SyncChargingLabel()
    {
        bool show = ViewModel.IsCharging && !_isExpanded;
        var visual = Motion.Visual(ChargingLabel);
        Motion.Scalar(visual, "Opacity", show ? 1 : 0, CardDesign.Fast);
        Motion.Vector(visual, "Translation", new Vector3(show ? 0 : 8, 0, 0), CardDesign.Normal);
    }

    private void SyncGlow() => BackgroundScene.Configure(ViewModel.BackgroundMode,
        ViewModel.BackgroundIntensity, IsLoaded && _isExpanded && ViewModel.IsCharging && ViewModel.GlowEnabled, charging: true, watts: ViewModel.ChargePower);

    private void StopGlow() => BackgroundScene.Configure(ViewModel.BackgroundMode, ViewModel.BackgroundIntensity, false, charging: true);
}
