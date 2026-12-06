using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Composition;
using System.Numerics;
using Windows.Foundation;
using WinIsland.Core;
using WinIsland.Island;

namespace WinIsland.Modules.Media;

public sealed partial class MediaSpotlightView : UserControl
{
    private const double LinePitch = 64;
    private readonly LyricsService? _lyrics;
    private readonly AudioLevelMonitor? _levels;
    private readonly IIslandTheme _theme;
    private readonly List<TextBlock> _lines = [];
    private DispatcherQueueTimer? _tick;
    private CancellationTokenSource? _lyricsCts;
    private string? _keyTitle, _keyArtist;
    private IReadOnlyList<LyricLine>? _lyricLines;
    private int _lineIndex = -1;
    private bool _manualLyrics, _waiting, _dragging;
    private readonly ProgressMotion _progressMotion;
    private readonly System.Diagnostics.Stopwatch _timelineClock = new();

    internal MediaSpotlightView(MediaViewModel viewModel, LyricsService? lyrics, AudioLevelMonitor? levels, IIslandTheme theme)
    {
        ViewModel = viewModel; _lyrics = lyrics; _levels = levels; _theme = theme;
        InitializeComponent();
        _progressMotion = new ProgressMotion(ProgressFill, ProgressKnob);
        ElementCompositionPreview.SetIsTranslationEnabled(LyricsStack, true);
        Motion.Visual(LyricsStack).Properties.InsertVector3("Translation", Vector3.Zero);
        LyricsViewport.SizeChanged += (_, e) =>
        {
            LyricsViewport.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            if (!_manualLyrics && _lineIndex >= 0) MoveToLine(_lineIndex, false);
        };
        ProgressArea.SizeChanged += (_, _) => UpdateProgressVisual();
        Loaded += (_, _) =>
        {
            _theme.Changed += OnThemeChanged; ViewModel.PropertyChanged += OnViewModelChanged; OnThemeChanged(); StartTick();
            // 悬停 / 按压反馈：七个按钮同一套幅度与时长。
            foreach (var button in new[] { PrevButton, PlayPauseButton, NextButton, PrevSessionButton, NextSessionButton })
                CardInteraction.Attach(button);
            // 封面投影落在背后那层空宿主上（子视觉画在元素内容之上，直接挂封面会把它盖住）。
            CardInteraction.AddShadow(CoverShadowHost, _theme.IsLight);
            SyncKnobPose();
            // 入场：封面 → 文字 → 歌词 → 播控，四档错峰，总时长压在 500ms 内。
            // 封面与它的投影一起入场（投影挂在同一组的另一个子元素上，分开动会先露出影子）。
            // 封面带缩放：只做位移的大块面几乎看不出在动，缩放才让入场有舞台感。
            CardInteraction.Enter(CoverGroup, 0, 18, .92f);
            CardInteraction.Enter(TitleText, 1, 14);
            CardInteraction.Enter(ArtistText, 1, 14);
            CardInteraction.Enter(AlbumText, 2, 12);
            CardInteraction.Enter(SourceAppText, 2, 12);
            CardInteraction.Enter(TransportRow, 3, 14);
        };
        Unloaded += (_, _) => { _theme.Changed -= OnThemeChanged; ViewModel.PropertyChanged -= OnViewModelChanged; OnHostClosed(); };
    }

    public MediaViewModel ViewModel { get; }
    private Brush LyricBrush => new SolidColorBrush(_theme.IsLight
        ? Windows.UI.Color.FromArgb(255, 28, 28, 30) : Microsoft.UI.Colors.White);
    private void OnThemeChanged() { foreach (var line in _lines) line.Foreground = LyricBrush; }
    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaViewModel.HasProgress)) ConfigureLyricsMode();
        if (e.PropertyName == nameof(MediaViewModel.LyricsEnabled)) { _keyTitle = null; _keyArtist = null; }
        // 播放/暂停图标换了：轻微点一下，变化被看见但不被强调。
        if (e.PropertyName == nameof(MediaViewModel.PlayPauseGlyph)) CardInteraction.Pulse(PlayPauseIcon);
    }

    public void OnHostClosed()
    {
        _tick?.Stop(); _timelineClock.Stop(); CancelLyrics(); _keyTitle = null; _keyArtist = null;
        StopWaiting();
        Motion.Visual(LyricsStack).StopAnimation("Translation");
        foreach (var line in _lines) { Motion.Visual(line).StopAnimation("Scale"); Motion.Visual(line).StopAnimation("Opacity"); }
        BackgroundScene.Configure(ViewModel.BackgroundMode, ViewModel.BackgroundIntensity, false);
    }

    private void StartTick()
    {
        if (_tick == null)
        {
            _tick = DispatcherQueue.CreateTimer(); _tick.Interval = TimeSpan.FromMilliseconds(33);
            _tick.Tick += (_, _) => OnTick();
        }
        _timelineClock.Restart(); ViewModel.RefreshTimeline?.Invoke(); _tick.Start(); OnTick();
    }
    private void OnTick()
    {
        if (ViewModel.IsPlaying && _timelineClock.ElapsedMilliseconds >= 250)
        { ViewModel.RefreshTimeline?.Invoke(); _timelineClock.Restart(); }
        UpdateProgressVisual(); UpdateLyrics();
        BackgroundScene.Configure(ViewModel.BackgroundMode, ViewModel.BackgroundIntensity, ViewModel.IsPlaying && ViewModel.GlowEnabled);
        #if DEBUG
        if (_previewAudio is { } sample) BackgroundScene.SetAudio(sample.X, sample.Y, sample.Z);
        else
#endif
            BackgroundScene.SetAudio(_levels?.Bass ?? 0, _levels?.Mid ?? 0, _levels?.Treble ?? 0);
    }

    private async void UpdateLyrics()
    {
        if (!ViewModel.LyricsEnabled)
        {
            if (_lyricLines != null) ResetLyrics();
            ShowFallback("歌词已关闭"); return;
        }
        // 每拍都拼一遍 key 是白分配：只在曲目真的换了的时候比一次。
        if (!string.Equals(ViewModel.Title, _keyTitle, StringComparison.Ordinal)
            || !string.Equals(ViewModel.Artist, _keyArtist, StringComparison.Ordinal))
        {
            _keyTitle = ViewModel.Title; _keyArtist = ViewModel.Artist;
            string key = $"{_keyTitle}\u0001{_keyArtist}";
            ResetLyrics();
            if (string.IsNullOrWhiteSpace(ViewModel.Title)) { ShowFallback("暂无播放内容"); return; }
            if (_lyrics == null) { ShowFallback("这应该不是歌曲。"); return; }
            ShowFallback("正在寻找歌词", true);
            _lyricsCts = new CancellationTokenSource(); var token = _lyricsCts.Token;
            try
            {
                var lines = await _lyrics.FetchAsync(ViewModel.Title, ViewModel.Artist, ViewModel.Duration, token);
                if (token.IsCancellationRequested || key != $"{_keyTitle}\u0001{_keyArtist}" || !IsLoaded) return;
                if (lines is { Count: > 0 }) BuildLyrics(lines); else ShowFallback("这应该不是歌曲。");
            }
            catch (OperationCanceledException) { return; }
            catch { if (!token.IsCancellationRequested && key == $"{_keyTitle}\u0001{_keyArtist}" && IsLoaded) ShowFallback("这应该不是歌曲。"); }
        }
        if (_lyricLines is not { Count: > 0 }) return;
        if (_manualLyrics) return;
        int index = FindLine(_lyricLines, ViewModel.Position);
        if (index < 0) { ShowFallback("前奏", true); return; }
        ShowLyrics();
        if (index != _lineIndex) MoveToLine(index);
    }

    /// <summary>时间轴有序，二分即可；长歌词（几百行）下线性扫描每拍都是白跑。</summary>
    private static int FindLine(IReadOnlyList<LyricLine> lines, TimeSpan position)
    {
        int low = 0, high = lines.Count - 1, index = -1;
        while (low <= high)
        {
            int mid = (low + high) >> 1;
            if (lines[mid].Time <= position) { index = mid; low = mid + 1; }
            else high = mid - 1;
        }
        return index;
    }
    private void BuildLyrics(IReadOnlyList<LyricLine> lines)
    {
        _lyricLines = lines; _lineIndex = -1;
        _lines.Clear(); LyricsStack.Children.Clear();
        foreach (var line in lines)
        {
            var block = new TextBlock { Text = line.Text, Height = LinePitch, FontSize = 21,
                FontFamily = new FontFamily("Segoe UI Variable Display"), FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                Foreground = LyricBrush, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            _lines.Add(block); LyricsStack.Children.Add(block);
        }
        ConfigureLyricsMode();
        if (!_manualLyrics)
        {
            var index = FindLine(lines, ViewModel.Position);
            if (index < 0) ShowFallback("前奏", true); else { ShowLyrics(); MoveToLine(index, false); }
        }
    }

    private void ConfigureLyricsMode()
    {
        bool manual = !ViewModel.HasProgress || _lyricLines?.All(l => l.Time < TimeSpan.Zero) == true;
        bool changed = manual != _manualLyrics;
        _manualLyrics = manual;
        LyricsHint.Text = !ViewModel.HasProgress ? "此媒体不支持播放进度，歌词可自由滚动。" : "此歌词没有时间轴，可自由滚动。";
        LyricsHint.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        LyricsScroller.VerticalScrollMode = manual ? ScrollMode.Enabled : ScrollMode.Disabled;
        LyricsScroller.VerticalScrollBarVisibility = manual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        LyricsScroller.IsTabStop = manual;
        if (_lyricLines == null) return;
        if (changed) { LyricsScroller.ChangeView(null, 0, null, true); _lineIndex = -1; }
        if (manual)
        {
            var pose = Motion.Visual(LyricsStack); pose.StopAnimation("Translation"); pose.Properties.InsertVector3("Translation", Vector3.Zero);
            foreach (var line in _lines)
            {
                var visual = Motion.Visual(line); visual.StopAnimation("Opacity"); visual.StopAnimation("Scale");
                visual.Opacity = 1; visual.Scale = Vector3.One; line.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            }
            ShowLyrics();
        }
    }

    private void MoveToLine(int index, bool animate = true)
    {
        int previous = _lineIndex; _lineIndex = index;
        int count = _lines.Count;
        // 只动"新旧两处各自周围 4 行"这一小窗：过去是遍历全部歌词行，每行都取 visual、
        // 每行都写 FontWeight（写字体权重会触发文本重新测量与重排）。长歌词下一次换行
        // 就是上百次重排 —— 这是聚光卡卡顿的第二大来源。现在窗口外的行本来就已经是全透明，
        // 不需要再碰。
        int from = Math.Max(0, (previous < 0 ? index : Math.Min(previous, index)) - 4);
        int to = Math.Min(count - 1, (previous < 0 ? index : Math.Max(previous, index)) + 4);
        for (int i = from; i <= to; i++)
        {
            int distance = Math.Abs(i - index);
            var visual = Motion.Visual(_lines[i]);
            float opacity = distance switch { 0 => 1, 1 => .48f, 2 => .22f, 3 => .08f, _ => 0 };
            float scale = distance == 0 ? 1.035f : .96f;
            // 字体权重只在"真的换人"时写：只影响离开和进入的那两行。
            var weight = distance == 0 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            if (_lines[i].FontWeight != weight) _lines[i].FontWeight = weight;
            if (animate && previous >= 0)
            { Motion.Scalar(visual, "Opacity", opacity, 440); Motion.Vector(visual, "Scale", new Vector3(scale, scale, 1), 540); }
            else { visual.StopAnimation("Opacity"); visual.StopAnimation("Scale"); visual.Opacity = opacity; visual.Scale = new Vector3(scale, scale, 1); }
        }
        float target = (float)((LyricsViewport.ActualHeight - LinePitch) / 2 - index * LinePitch);
        var stack = Motion.Visual(LyricsStack);
        if (animate && previous >= 0 && Motion.Enabled)
        {
            using var scroll = stack.Compositor.CreateVector3KeyFrameAnimation();
            scroll.Duration = TimeSpan.FromMilliseconds(680);
            scroll.InsertExpressionKeyFrame(0, "this.StartingValue");
            scroll.InsertKeyFrame(1, new Vector3(0, target, 0), stack.Compositor.CreateCubicBezierEasingFunction(new Vector2(.16f, 1), new Vector2(.3f, 1)));
            stack.StartAnimation("Translation", scroll);
        }
        else { stack.StopAnimation("Translation"); stack.Properties.InsertVector3("Translation", new Vector3(0, target, 0)); }
    }
    private void ResetLyrics()
    {
        CancelLyrics(); _lyricLines = null; _lineIndex = -1; _lines.Clear(); LyricsStack.Children.Clear();
        var pose = Motion.Visual(LyricsStack); pose.StopAnimation("Translation"); pose.Properties.InsertVector3("Translation", Vector3.Zero);
        ConfigureLyricsMode();
    }
    private void CancelLyrics() { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); _lyricsCts = null; }
    private void ShowLyrics() { StopWaiting(); LyricsViewport.Visibility = Visibility.Visible; LyricsFallback.Visibility = Visibility.Collapsed; }
    private void ShowFallback(string message, bool waiting = false)
    {
        LyricsStatus.Text = message; LyricsFallback.Visibility = Visibility.Visible; LyricsViewport.Visibility = Visibility.Collapsed;
        WaitingDots.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        if (waiting && !_waiting) StartWaiting(); else if (!waiting) StopWaiting();
    }
    private void StartWaiting()
    {
        _waiting = true;
        var dots = new[] { WaitDot0, WaitDot1, WaitDot2 };
        for (int i = 0; i < dots.Length; i++)
        {
            var visual = Motion.Visual(dots[i]);
            if (!Motion.Enabled) { visual.Opacity = .6f; continue; }
            using var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
            pulse.Duration = TimeSpan.FromMilliseconds(1200); pulse.DelayTime = TimeSpan.FromMilliseconds(i * 160);
            pulse.IterationBehavior = AnimationIterationBehavior.Forever;
            pulse.InsertKeyFrame(0, .18f); pulse.InsertKeyFrame(.4f, 1, Motion.Ease(visual.Compositor)); pulse.InsertKeyFrame(1, .18f, Motion.Ease(visual.Compositor));
            visual.StartAnimation("Opacity", pulse);
        }
    }
    private void StopWaiting()
    {
        if (!_waiting) return;
        _waiting = false;
        foreach (var dot in new[] { WaitDot0, WaitDot1, WaitDot2 }) { Motion.Visual(dot).StopAnimation("Opacity"); Motion.Visual(dot).Opacity = .6f; }
    }
#if DEBUG
    private Vector3? _previewAudio;
    internal void PreviewAudio(float bass, float mid, float treble) => _previewAudio = new Vector3(bass, mid, treble);
    internal void PreviewLyrics(IReadOnlyList<LyricLine>? lines)
    {
        _keyTitle = ViewModel.Title; _keyArtist = ViewModel.Artist;
        ResetLyrics();
        if (lines is { Count: > 0 }) BuildLyrics(lines); else ShowFallback("这应该不是歌曲。");
    }
#endif

    // ---- 进度与拖动 ----

    private bool _hovering;

    /// <summary>拇指只在指针压上来时放大：平时安静，悬停/拖动时才长成明确的抓手。</summary>
    private void SyncKnobPose()
    {
        var visual = Motion.Visual(ProgressKnob);
        if (ProgressKnob.ActualWidth > 0)
            visual.CenterPoint = new Vector3((float)(ProgressKnob.ActualWidth / 2), (float)(ProgressKnob.ActualHeight / 2), 0);
        float scale = _dragging ? 1.28f : _hovering ? 1.16f : 1f;
        Motion.Vector(visual, "Scale", new Vector3(scale, scale, 1), CardDesign.Micro);
    }

    private void UpdateProgressVisual()
    {
        if (_dragging) return;

        double width = ProgressArea.ActualWidth;
        if (width <= 0) return;

        // 播放中进度是连续推进的：直接落值，不再每拍重启一条 100ms 补间。
        _progressMotion.SetDirect(ViewModel.Progress, width);
        ProgressKnob.Visibility = ViewModel.HasProgress ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyRatio(double ratio, double width) =>
        _progressMotion.Set(ratio, width, _dragging ? 1 : 100);


    private void ProgressArea_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.HasProgress) return;

        _dragging = true;
        ProgressArea.CapturePointer(e.Pointer);
        UpdateDrag(ProgressArea.ActualWidth > 0 ? e.GetCurrentPoint(ProgressArea).Position.X : 0);
        SyncKnobPose();
        e.Handled = true;
    }

    private void ProgressArea_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;

        UpdateDrag(e.GetCurrentPoint(ProgressArea).Position.X);
        e.Handled = true;
    }

    private void ProgressArea_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;

        double ratio = UpdateDrag(e.GetCurrentPoint(ProgressArea).Position.X);
        _dragging = false;
        ProgressArea.ReleasePointerCapture(e.Pointer);

        var target = TimeSpan.FromTicks((long)(ViewModel.Duration.Ticks * ratio));
        ViewModel.SeekTo?.Invoke(target);
        PositionText.Text = MediaViewModel.FormatTime(target);
        SyncKnobPose();
        e.Handled = true;
    }

    private void ProgressArea_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        PositionText.Text = ViewModel.PositionText;
        SyncKnobPose();
    }

    private void ProgressArea_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _hovering = true;
        SyncKnobPose();
    }

    private void ProgressArea_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hovering = false;
        SyncKnobPose();
    }

    private double UpdateDrag(double x)
    {
        double width = ProgressArea.ActualWidth;
        if (width <= 0) return 0;

        double ratio = Math.Clamp(x / width, 0, 1);
        ApplyRatio(ratio, width);
        PositionText.Text = MediaViewModel.FormatTime(TimeSpan.FromTicks((long)(ViewModel.Duration.Ticks * ratio)));
        ProgressKnob.Visibility = Visibility.Visible;
        return ratio;
    }

    // ---- 播控 ----

    private void Previous_Click(object sender, RoutedEventArgs e) => ViewModel.SkipPrevious?.Invoke();

    private void PlayPause_Click(object sender, RoutedEventArgs e) => ViewModel.TogglePlayPause?.Invoke();

    private void Next_Click(object sender, RoutedEventArgs e) => ViewModel.SkipNext?.Invoke();

    private void PrevSession_Click(object sender, RoutedEventArgs e) => ViewModel.SwitchToPrevSession?.Invoke();

    private void NextSession_Click(object sender, RoutedEventArgs e) => ViewModel.SwitchToNextSession?.Invoke();
}
