using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;
using WinIsland.Core;

namespace WinIsland.Island;

public sealed partial class IslandWindow
{
    private const double IndicatorHitWidth = 18;
    private const double IndicatorGap = 4;
    private const int IndicatorAutoHideMs = 1500;
    private const int IndicatorFadeInMs = 140;
    private const int IndicatorFadeOutMs = 220;

    private QueuePageMode CurrentPageMode
        => QueueLayoutPolicy.ParsePageMode(_settings.Get(QueueLayoutPolicy.PageModeKey, QueueLayoutPolicy.PageModeSingle));

    private QueueIndicatorMode CurrentIndicatorMode
        => QueueLayoutPolicy.ParseIndicatorMode(_settings.Get(QueueLayoutPolicy.IndicatorModeKey, QueueLayoutPolicy.IndicatorModeNone));

    // ---- 平滑滚动视口与动画状态 ----
    private Grid? _queueScrollViewport;
    private Canvas? _queueScrollCanvas;
    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? _queueViewportClipGeo;
    private double _scrollCardHeight;
    private double _scrollViewportHeight;
    private double _scrollContentHeight;
    private double _scrollMaxOffset;
    private double _scrollCurrentOffset;
    private double _scrollTargetOffset;
    /// <summary>展开期间跨 SetLive 重建保留的逻辑滚动距离（距主岛最近端为 0；-1 表示尚未滚动，从 _tailOwner 推导）。</summary>
    private double _scrollSavedLogicalOffset = -1;
    private bool _scrollAnimating;
    private long _scrollLastTick;

    // ---- 指示灯 / 滚动条元素与显隐状态 ----
    private DispatcherQueueTimer? _indicatorHideTimer;
    private Storyboard? _indicatorFade;
    private int _indicatorFadeVersion;
    private double _indicatorTargetOpacity = -1;
    private bool _indicatorHovered;
    private long _indicatorRevealUntil;

    private StackPanel? _dotStack;
    private Canvas? _scrollbarCanvas;
    private Border? _scrollbarTrack;
    private Border? _scrollbarThumb;
    private bool _scrollbarDragging;
    private uint _scrollbarDragPointerId;
    private double _scrollbarGrabOffsetInThumb;

    private bool ResetQueueOnOpen
        => _settings.Get(QueueLayoutPolicy.ResetOnOpenKey, false);

    /// <summary>
    /// 重置翻页/滚动位置到宿主优先级最高的一屏（无论顶部或底部模式，优先级最高的卡片/整页始终紧贴主岛胶囊）。
    /// </summary>
    private void ResetQueuePagingState(bool clearPersisted)
    {
        _tailOwner = null;
        _tailIndex = -1;
        _pageIndex = 0;
        _scrollSavedLogicalOffset = -1;
        if (clearPersisted && !string.IsNullOrEmpty(_settings.Get<string?>(QueueTailKey, null)))
        {
            _settings.Set(QueueTailKey, "");
        }
    }

    private double CurrentLogicalScrollOffset
        => _bottomAnchored
            ? Math.Clamp(_scrollMaxOffset - _scrollCurrentOffset, 0, _scrollMaxOffset)
            : Math.Clamp(_scrollCurrentOffset, 0, _scrollMaxOffset);

    private double LogicalToPhysicalScrollOffset(double logicalOffset)
        => _bottomAnchored
            ? Math.Clamp(_scrollMaxOffset - logicalOffset, 0, _scrollMaxOffset)
            : Math.Clamp(logicalOffset, 0, _scrollMaxOffset);

    /// <summary>构建平滑滚动模式下的队列视口与全部卡片。</summary>
    private void BuildSmoothScrollQueue(
        IReadOnlyList<(string Owner, IslandLiveContent Content)> queue,
        int visible,
        double cardWidth,
        double cardHeight,
        bool pager)
    {
        int q = queue.Count;
        double viewportHeight = QueueLayoutPolicy.ViewportHeight(q, visible, cardHeight, QueueCardGap);
        double contentHeight = QueueLayoutPolicy.ScrollContentHeight(q, cardHeight, QueueCardGap);
        double maxOffset = QueueLayoutPolicy.MaxScrollOffset(q, visible, cardHeight, QueueCardGap);

        _scrollCardHeight = cardHeight;
        _scrollViewportHeight = viewportHeight;
        _scrollContentHeight = contentHeight;
        _scrollMaxOffset = maxOffset;

        var owners = queue.Select(item => item.Owner).ToArray();
        double logicalOffset = QueueLayoutPolicy.ResolveLogicalScrollOffset(
            owners, _tailOwner, _scrollSavedLogicalOffset, visible, cardHeight, QueueCardGap);
        _scrollSavedLogicalOffset = logicalOffset;
        _scrollCurrentOffset = _scrollTargetOffset = LogicalToPhysicalScrollOffset(logicalOffset);

        int rows = 1 + (pager ? 1 : 0);
        QueuePanel.RowSpacing = QueueCardGap;
        QueuePanel.RowDefinitions.Clear();
        for (int r = 0; r < rows; r++)
        {
            QueuePanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        var canvas = new Canvas
        {
            Width = cardWidth,
            Height = viewportHeight,
        };
        var viewport = new Grid
        {
            Width = cardWidth,
            Height = viewportHeight,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            // UIElement.Clip 负责裁剪 XAML 命中测试（Composition 的 Visual.Clip 只裁渲染不裁命中，
            // 否则滚出视口边界的队列卡片会盖在主岛或翻页按钮上拦截点击）。
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, cardWidth, viewportHeight) },
        };
        viewport.Children.Add(canvas);

        // 圆角几何裁剪挂在内层 canvas 的 Visual 上，避免与外层 viewport 的 UIElement.Clip 抢同一个 Visual.Clip。
        var visual = ElementCompositionPreview.GetElementVisual(canvas);
        var clipGeo = visual.Compositor.CreateRoundedRectangleGeometry();
        UpdateScrollViewportClipRadius(clipGeo, cardWidth, viewportHeight, cardHeight);
        visual.Clip = visual.Compositor.CreateGeometricClip(clipGeo);

        _queueScrollCanvas = canvas;
        _queueScrollViewport = viewport;
        _queueViewportClipGeo = clipGeo;

        int viewportRow = _bottomAnchored && pager ? 1 : 0;
        Grid.SetRow(viewport, viewportRow);
        QueuePanel.Children.Add(viewport);

        double pitch = cardHeight + QueueCardGap;
        var mountedViews = new HashSet<UIElement>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < q; i++)
        {
            var item = queue[i];
            var candidateView = PeekQueueCardView(item.Content);
            bool duplicateView = candidateView != null && !mountedViews.Add(candidateView);
            var contentForCard = duplicateView
                ? item.Content with { MorphView = null, ExpandedContent = null, CompactContent = null }
                : item.Content;

            var surface = CreateQueueCard(item.Owner, contentForCard, cardWidth, cardHeight);
            double baseY = (_bottomAnchored ? (q - 1 - i) : i) * pitch;
            double top = baseY - _scrollCurrentOffset;
            Canvas.SetLeft(surface.Border, 0);
            Canvas.SetTop(surface.Border, top);
            surface.Border.IsHitTestVisible = top + cardHeight > 0.5 && top < viewportHeight - 0.5;
            canvas.Children.Add(surface.Border);
            _queueSurfaces.Add(surface);
            AnimateMorphView(surface.Owner ?? "(未知)", surface.MorphView, expand: true,
                duration: TimeSpan.FromMilliseconds(1));
        }

        if (pager)
        {
            _pager = BuildQueuePager();
            Grid.SetRow(_pager.Border, _bottomAnchored ? 0 : 1);
            QueuePanel.Children.Add(_pager.Border);
        }
    }

    private void UpdateScrollViewportClipRadius(
        Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? clipGeo,
        double width,
        double height,
        double cardHeight)
    {
        if (clipGeo == null) return;
        clipGeo.Size = new Vector2((float)width, (float)height);
        float radius = (float)IslandStyle.ResolveQueueRadius(_style, cardHeight, _radiusScale);
        float clamped = Math.Min(radius, (float)Math.Min(width, height) / 2f);
        clipGeo.CornerRadius = new Vector2(clamped);
    }

    private void StopSmoothScroll()
    {
        if (!_scrollAnimating) return;
        CompositionTarget.Rendering -= OnSmoothScrollFrame;
        _scrollAnimating = false;
    }

    private void TeardownSmoothScrollViewport()
    {
        StopSmoothScroll();
        _queueScrollCanvas?.Children.Clear();
        _queueScrollCanvas = null;
        _queueScrollViewport = null;
        _queueViewportClipGeo = null;
    }

    /// <summary>收起展开队列时重置跨刷新的临时滚动与悬停态；若开启「自动重置翻页结果」则同步清空翻页记录。</summary>
    private void ResetExpandedQueueTransientState()
    {
        StopSmoothScroll();
        _scrollSavedLogicalOffset = -1;
        if (ResetQueueOnOpen)
        {
            ResetQueuePagingState(clearPersisted: true);
        }
        _indicatorHovered = false;
        _indicatorRevealUntil = 0;
        _scrollbarDragging = false;
        _indicatorHideTimer?.Stop();
        StopIndicatorFade();
        QueueIndicatorHost.Visibility = Visibility.Collapsed;
        QueueIndicatorHost.Opacity = 0;
        _indicatorTargetOpacity = 0;
    }

    /// <summary>滚轮平滑滚动队列（delta &gt; 0 向上滚，delta &lt; 0 向下滚）。</summary>
    private void ScrollQueueByWheel(int wheelDelta)
    {
        if (_queueScrollViewport == null || _scrollMaxOffset <= 0)
        {
            PulseQueueIndicator();
            return;
        }

        double pitch = _scrollCardHeight + QueueCardGap;
        double stepPerNotch = Math.Clamp(pitch * 0.65, 72, 148);
        double deltaOffset = (-wheelDelta / 120.0) * stepPerNotch;
        ScrollQueueToOffset(Math.Clamp(_scrollTargetOffset + deltaOffset, 0, _scrollMaxOffset), animate: Motion.Enabled);
        PulseQueueIndicator();
    }

    /// <summary>在平滑滚动模式下点击翻页按钮：沿生长远端推进一张卡片距离，到底后平滑回卷到起点。</summary>
    private void StepSmoothScrollPager()
    {
        if (_queueScrollViewport == null || _scrollMaxOffset <= 0) return;

        double pitch = _scrollCardHeight + QueueCardGap;
        double next;
        if (_bottomAnchored)
        {
            // 底部模式远端在上方（offset = 0），起点在下方（offset = _scrollMaxOffset）
            next = _scrollTargetOffset <= 4 ? _scrollMaxOffset : Math.Max(0, _scrollTargetOffset - pitch);
        }
        else
        {
            // 顶部模式起点在上方（offset = 0），远端在下方（offset = _scrollMaxOffset）
            next = _scrollTargetOffset >= _scrollMaxOffset - 4 ? 0 : Math.Min(_scrollMaxOffset, _scrollTargetOffset + pitch);
        }

        ScrollQueueToOffset(next, animate: Motion.Enabled);
        PulseQueueIndicator();
    }

    private void ScrollQueueToOffset(double targetOffset, bool animate)
    {
        _scrollTargetOffset = Math.Clamp(targetOffset, 0, _scrollMaxOffset);
        _scrollSavedLogicalOffset = _bottomAnchored
            ? Math.Clamp(_scrollMaxOffset - _scrollTargetOffset, 0, _scrollMaxOffset)
            : _scrollTargetOffset;
        PersistScrollOwnerFromLogicalOffset(_scrollSavedLogicalOffset);

        if (!animate || Math.Abs(_scrollTargetOffset - _scrollCurrentOffset) < 0.5)
        {
            StopSmoothScroll();
            _scrollCurrentOffset = _scrollTargetOffset;
            ApplySmoothScrollPositions();
            UpdateScrollbarThumbPosition();
            UpdateHitRegion();
            return;
        }

        if (!_scrollAnimating)
        {
            _scrollLastTick = Stopwatch.GetTimestamp();
            _scrollAnimating = true;
            CompositionTarget.Rendering += OnSmoothScrollFrame;
        }
    }

    private void OnSmoothScrollFrame(object? sender, object e)
    {
        if (!_scrollAnimating || _queueScrollCanvas == null)
        {
            StopSmoothScroll();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp(Stopwatch.GetElapsedTime(_scrollLastTick, now).TotalSeconds, 0.001, 0.05);
        _scrollLastTick = now;

        double diff = _scrollTargetOffset - _scrollCurrentOffset;
        if (Math.Abs(diff) < 0.45)
        {
            _scrollCurrentOffset = _scrollTargetOffset;
            StopSmoothScroll();
        }
        else
        {
            double factor = 1.0 - Math.Exp(-dt * 20.0);
            _scrollCurrentOffset += diff * factor;
        }

        ApplySmoothScrollPositions();
        UpdateScrollbarThumbPosition();
        UpdateHitRegion();
    }

    private void ApplySmoothScrollPositions()
    {
        if (_queueScrollCanvas == null || _queueSurfaces.Count == 0) return;
        int q = _queueSurfaces.Count;
        double pitch = _scrollCardHeight + QueueCardGap;
        for (int i = 0; i < q; i++)
        {
            double baseY = (_bottomAnchored ? (q - 1 - i) : i) * pitch;
            double top = baseY - _scrollCurrentOffset;
            var border = _queueSurfaces[i].Border;
            Canvas.SetTop(border, top);
            bool inViewport = top + _scrollCardHeight > 0.5 && top < _scrollViewportHeight - 0.5;
            if (border.IsHitTestVisible != inViewport) border.IsHitTestVisible = inViewport;
        }
    }

    private void PersistScrollOwnerFromLogicalOffset(double logicalOffset)
    {
        var queue = QueueSource();
        int visible = EffectiveQueueVisibleCards(queue);
        if (queue.Count <= visible || _scrollCardHeight <= 0) return;

        double pitch = _scrollCardHeight + QueueCardGap;
        int stepsAway = (int)Math.Round(logicalOffset / Math.Max(1, pitch));
        if (stepsAway <= 0)
        {
            _tailOwner = null;
            _tailIndex = -1;
            _pageIndex = 0;
            if (!ResetQueueOnOpen) _settings.Set(QueueTailKey, "");
            return;
        }

        int targetIndex = Math.Clamp(visible - 1 + stepsAway, visible - 1, queue.Count - 1);
        _tailIndex = targetIndex;
        _pageIndex = targetIndex / Math.Max(1, visible);
        _tailOwner = queue[targetIndex].Owner;
        if (!ResetQueueOnOpen) _settings.Set(QueueTailKey, _tailOwner);
    }

    // ---- 指示灯与滚动条渲染 / 显隐 / 交互 ----

    private void RebuildQueueIndicator()
    {
        var indicatorMode = CurrentIndicatorMode;
        var queue = QueueSource();
        int visible = EffectiveQueueVisibleCards(queue);
        bool active = _expanded && !_dropping && !_spotlightOccluded
                      && indicatorMode != QueueIndicatorMode.None
                      && queue.Count > visible;

        if (!active)
        {
            _indicatorHideTimer?.Stop();
            StopIndicatorFade();
            QueueIndicatorHost.Children.Clear();
            _dotStack = null;
            _scrollbarCanvas = null;
            _scrollbarTrack = null;
            _scrollbarThumb = null;
            QueueIndicatorHost.Visibility = Visibility.Collapsed;
            QueueIndicatorHost.Opacity = 0;
            _indicatorTargetOpacity = 0;
            return;
        }

        double cardHeight = QueueCardHeight(queue, visible);
        double trackHeight = QueueLayoutPolicy.ViewportHeight(queue.Count, visible, cardHeight, QueueCardGap);
        QueueIndicatorHost.Width = IndicatorHitWidth;
        QueueIndicatorHost.Height = trackHeight;
        QueueIndicatorHost.Visibility = Visibility.Visible;

        if (CurrentPageMode == QueuePageMode.Scroll)
        {
            BuildScrollbarIndicator(trackHeight);
        }
        else
        {
            var owners = queue.Select(item => item.Owner).ToArray();
            var (dotCount, activeStep) = QueueLayoutPolicy.ResolveIndicatorDots(
                owners, CurrentPageMode, _tailOwner, _tailIndex, _pageIndex, visible);
            BuildDotIndicator(dotCount, activeStep, trackHeight);
        }

        SyncQueueIndicatorVisibility(animate: false);
    }

    private void BuildDotIndicator(int dotCount, int activeStep, double availableHeight)
    {
        QueueIndicatorHost.Children.Clear();
        _scrollbarCanvas = null;
        _scrollbarTrack = null;
        _scrollbarThumb = null;

        if (dotCount <= 1)
        {
            _dotStack = null;
            return;
        }

        double dotSize = 6.0;
        double activeSize = 7.5;
        double gap = 7.0;
        double usable = Math.Max(24, availableHeight - 8);
        int maxDots = Math.Max(3, (int)Math.Floor((usable + 3) / 6.5));
        int shownDots = Math.Min(dotCount, maxDots);
        int startStep = 0;
        if (shownDots < dotCount)
        {
            startStep = Math.Clamp(activeStep - shownDots / 2, 0, dotCount - shownDots);
        }

        double naturalSpan = shownDots * activeSize + (shownDots - 1) * gap;
        if (naturalSpan > usable && naturalSpan > 0)
        {
            double ratio = usable / naturalSpan;
            dotSize = Math.Max(3.5, dotSize * ratio);
            activeSize = Math.Max(4.5, activeSize * ratio);
            gap = Math.Max(2.5, gap * ratio);
        }

        // 半透明配色 + 细微反差描边：无论桌面壁纸偏白还是偏暗都能清晰辨认，贴合图 2 对话指示灯质感
        var activeFill = new SolidColorBrush(_light
            ? Color.FromArgb(208, 22, 22, 26)
            : Color.FromArgb(214, 255, 255, 255));
        var inactiveFill = new SolidColorBrush(_light
            ? Color.FromArgb(84, 28, 28, 32)
            : Color.FromArgb(92, 255, 255, 255));
        var rimBrush = new SolidColorBrush(_light
            ? Color.FromArgb(72, 255, 255, 255)
            : Color.FromArgb(56, 0, 0, 0));

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 0,
        };

        for (int row = 0; row < shownDots; row++)
        {
            int step = _bottomAnchored
                ? (startStep + shownDots - 1 - row)
                : (startStep + row);
            bool isActive = step == activeStep;
            double size = isActive ? activeSize : dotSize;

            var dot = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size / 2.0),
                Background = isActive ? activeFill : inactiveFill,
                BorderBrush = rimBrush,
                BorderThickness = new Thickness(0.75),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var hitCell = new Grid
            {
                Width = IndicatorHitWidth,
                Height = activeSize + gap,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Tag = step,
            };
            hitCell.Children.Add(dot);
            ToolTipService.SetToolTip(hitCell, $"第 {step + 1} / {dotCount} 页");
            AutomationProperties.SetName(hitCell, $"跳转到第 {step + 1} 页");
            hitCell.Tapped += DotHitCell_Tapped;
            stack.Children.Add(hitCell);
        }

        _dotStack = stack;
        QueueIndicatorHost.Children.Add(stack);
    }

    private void DotHitCell_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: int targetStep }) return;
        e.Handled = true;
        JumpQueueToIndicatorStep(targetStep);
    }

    private void JumpQueueToIndicatorStep(int targetStep)
    {
        if (_dropping || !_expanded) return;
        var queue = QueueSource();
        int visible = EffectiveQueueVisibleCards(queue);
        if (queue.Count <= visible) return;

        var mode = CurrentPageMode;
        var owners = queue.Select(item => item.Owner).ToArray();
        var (_, currentStep) = QueueLayoutPolicy.ResolveIndicatorDots(
            owners, mode, _tailOwner, _tailIndex, _pageIndex, visible);
        int delta = targetStep - currentStep;
        if (delta == 0)
        {
            PulseQueueIndicator();
            return;
        }

        PageQueue(delta);
    }

    private void BuildScrollbarIndicator(double trackHeight)
    {
        QueueIndicatorHost.Children.Clear();
        _dotStack = null;

        double barWidth = (_indicatorHovered || _scrollbarDragging) ? 6.0 : 4.0;
        double barLeft = (IndicatorHitWidth - barWidth) / 2.0;

        var trackFill = new SolidColorBrush(_light
            ? Color.FromArgb(34, 24, 24, 28)
            : Color.FromArgb(40, 255, 255, 255));
        var trackRim = new SolidColorBrush(_light
            ? Color.FromArgb(42, 255, 255, 255)
            : Color.FromArgb(42, 0, 0, 0));

        byte thumbAlpha = (byte)((_indicatorHovered || _scrollbarDragging) ? 198 : 140);
        var thumbFill = new SolidColorBrush(_light
            ? Color.FromArgb(thumbAlpha, 22, 22, 26)
            : Color.FromArgb(thumbAlpha, 255, 255, 255));
        var thumbRim = new SolidColorBrush(_light
            ? Color.FromArgb(64, 255, 255, 255)
            : Color.FromArgb(56, 0, 0, 0));

        var canvas = new Canvas
        {
            Width = IndicatorHitWidth,
            Height = trackHeight,
        };

        var track = new Border
        {
            Width = barWidth,
            Height = Math.Max(4, trackHeight),
            CornerRadius = new CornerRadius(barWidth / 2.0),
            Background = trackFill,
            BorderBrush = trackRim,
            BorderThickness = new Thickness(0.5),
        };
        Canvas.SetLeft(track, barLeft);
        Canvas.SetTop(track, 0);

        var (thumbTop, thumbHeight) = QueueLayoutPolicy.ScrollbarThumb(
            trackHeight, _scrollViewportHeight, _scrollContentHeight, _scrollCurrentOffset, _scrollMaxOffset);
        var thumb = new Border
        {
            Width = barWidth,
            Height = thumbHeight,
            CornerRadius = new CornerRadius(barWidth / 2.0),
            Background = thumbFill,
            BorderBrush = thumbRim,
            BorderThickness = new Thickness(0.75),
        };
        Canvas.SetLeft(thumb, barLeft);
        Canvas.SetTop(thumb, thumbTop);

        canvas.Children.Add(track);
        canvas.Children.Add(thumb);

        _scrollbarCanvas = canvas;
        _scrollbarTrack = track;
        _scrollbarThumb = thumb;
        QueueIndicatorHost.Children.Add(canvas);
    }

    private void UpdateScrollbarThumbPosition()
    {
        if (_scrollbarCanvas == null || _scrollbarThumb == null || _scrollbarTrack == null) return;
        double trackHeight = Math.Max(4, QueueIndicatorHost.Height);
        _scrollbarCanvas.Height = trackHeight;
        _scrollbarTrack.Height = trackHeight;
        var (thumbTop, thumbHeight) = QueueLayoutPolicy.ScrollbarThumb(
            trackHeight, _scrollViewportHeight, _scrollContentHeight, _scrollCurrentOffset, _scrollMaxOffset);
        _scrollbarThumb.Height = thumbHeight;
        Canvas.SetTop(_scrollbarThumb, thumbTop);
    }

    private void RefreshScrollbarVisualState()
    {
        if (CurrentPageMode != QueuePageMode.Scroll || _scrollbarCanvas == null) return;
        BuildScrollbarIndicator(Math.Max(4, QueueIndicatorHost.Height));
    }

    private void MarkIndicatorRevealed()
    {
        if (CurrentIndicatorMode != QueueIndicatorMode.None)
        {
            _indicatorRevealUntil = Environment.TickCount64 + IndicatorAutoHideMs;
        }
    }

    /// <summary>触发翻页或滚动时唤出指示器，并在自动隐藏模式下维持 1.5 秒。</summary>
    private void PulseQueueIndicator()
    {
        var mode = CurrentIndicatorMode;
        if (mode == QueueIndicatorMode.None || QueueIndicatorHost.Visibility != Visibility.Visible) return;

        _indicatorRevealUntil = Environment.TickCount64 + IndicatorAutoHideMs;
        if (mode == QueueIndicatorMode.Auto)
        {
            EnsureIndicatorHideTimer();
            _indicatorHideTimer!.Stop();
            _indicatorHideTimer.Interval = TimeSpan.FromMilliseconds(IndicatorAutoHideMs);
            _indicatorHideTimer.Start();
        }

        SyncQueueIndicatorVisibility(animate: true);
    }

    private void EnsureIndicatorHideTimer()
    {
        if (_indicatorHideTimer != null) return;
        _indicatorHideTimer = DispatcherQueue.CreateTimer();
        _indicatorHideTimer.IsRepeating = false;
        _indicatorHideTimer.Tick += (_, _) =>
        {
            _indicatorRevealUntil = 0;
            if (!_indicatorHovered && !_scrollbarDragging)
            {
                SyncQueueIndicatorVisibility(animate: true);
            }
        };
    }

    private void SyncQueueIndicatorVisibility(bool animate)
    {
        var mode = CurrentIndicatorMode;
        if (mode == QueueIndicatorMode.None || QueueIndicatorHost.Visibility != Visibility.Visible)
        {
            _indicatorHideTimer?.Stop();
            FadeQueueIndicatorOpacity(0, animate: false, IndicatorFadeOutMs);
            return;
        }

        if (mode == QueueIndicatorMode.Always)
        {
            _indicatorHideTimer?.Stop();
            double target = (_indicatorHovered || _scrollbarDragging) ? 1.0 : 0.86;
            FadeQueueIndicatorOpacity(target, animate, IndicatorFadeInMs);
            return;
        }

        // Auto-hide mode: hidden by default, shown while hovered/dragging or within 1.5s of scroll/page action.
        long remaining = _indicatorRevealUntil - Environment.TickCount64;
        bool wantVisible = _indicatorHovered || _scrollbarDragging || remaining > 0;
        if (wantVisible)
        {
            if (!_indicatorHovered && !_scrollbarDragging && remaining > 0)
            {
                EnsureIndicatorHideTimer();
                _indicatorHideTimer!.Stop();
                _indicatorHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, remaining));
                _indicatorHideTimer.Start();
            }
            FadeQueueIndicatorOpacity(1.0, animate, IndicatorFadeInMs);
        }
        else
        {
            FadeQueueIndicatorOpacity(0.0, animate, IndicatorFadeOutMs);
        }
    }

    private void FadeQueueIndicatorOpacity(double to, bool animate, int durationMs)
    {
        if (!animate || !Motion.Enabled)
        {
            StopIndicatorFade();
            _indicatorTargetOpacity = to;
            QueueIndicatorHost.Opacity = to;
            return;
        }

        if (Math.Abs(_indicatorTargetOpacity - to) < 0.005 && (_indicatorFade != null || Math.Abs(QueueIndicatorHost.Opacity - to) < 0.005))
        {
            return;
        }

        double from = QueueIndicatorHost.Opacity;
        StopIndicatorFade();
        QueueIndicatorHost.Opacity = from;
        _indicatorTargetOpacity = to;

        if (Math.Abs(from - to) < 0.005)
        {
            QueueIndicatorHost.Opacity = to;
            return;
        }

        int version = ++_indicatorFadeVersion;
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(Motion.Duration(durationMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(anim, QueueIndicatorHost);
        Storyboard.SetTargetProperty(anim, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Completed += (_, _) =>
        {
            if (version != _indicatorFadeVersion) return;
            _indicatorFade = null;
            QueueIndicatorHost.Opacity = to;
        };
        _indicatorFade = sb;
        sb.Begin();
    }

    private void StopIndicatorFade()
    {
        _indicatorFadeVersion++;
        _indicatorFade?.Stop();
        _indicatorFade = null;
    }

    /// <summary>同步队列旁页面指示器位置（默认优先右侧，右侧窗口画布或屏幕空间不足时兜底移至左侧）并返回其物理像素命中矩形。</summary>
    private ShapeRect? UpdateQueueIndicatorShape(double scale)
    {
        if (QueueIndicatorHost.Visibility != Visibility.Visible
            || QueuePanel.Visibility != Visibility.Visible
            || !_expanded || _dropping || _spotlightOccluded)
        {
            return null;
        }

        Rect? stackCards = null;
        Rect? rootCards = null;

        if (_queueScrollViewport is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } vp)
        {
            stackCards = vp.TransformToVisual(IslandStack).TransformBounds(new Rect(0, 0, vp.ActualWidth, vp.ActualHeight));
            rootCards = vp.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, vp.ActualWidth, vp.ActualHeight));
        }
        else if (_activeSlotSurfaces.Count > 0)
        {
            double sLeft = double.MaxValue, sTop = double.MaxValue, sRight = double.MinValue, sBottom = double.MinValue;
            double rLeft = double.MaxValue, rTop = double.MaxValue, rRight = double.MinValue, rBottom = double.MinValue;
            int loaded = 0;
            foreach (var surface in _activeSlotSurfaces)
            {
                var card = surface.Border;
                if (!card.IsLoaded || card.ActualWidth <= 0 || card.ActualHeight <= 0) continue;
                var sb = card.TransformToVisual(IslandStack).TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
                var rb = card.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
                sLeft = Math.Min(sLeft, sb.Left); sTop = Math.Min(sTop, sb.Top);
                sRight = Math.Max(sRight, sb.Right); sBottom = Math.Max(sBottom, sb.Bottom);
                rLeft = Math.Min(rLeft, rb.Left); rTop = Math.Min(rTop, rb.Top);
                rRight = Math.Max(rRight, rb.Right); rBottom = Math.Max(rBottom, rb.Bottom);
                loaded++;
            }
            if (loaded > 0)
            {
                stackCards = new Rect(sLeft, sTop, sRight - sLeft, sBottom - sTop);
                rootCards = new Rect(rLeft, rTop, rRight - rLeft, rBottom - rTop);
            }
        }

        if (stackCards is not { Height: > 0 } sc || rootCards is not { Height: > 0 } rc)
            return null;

        double dpi = DpiScale;
        double clientLeftPx = rc.Left * dpi;
        double clientRightPx = rc.Right * dpi;
        var origin = ScreenOrigin;
        var displayOuter = _displayOuter.Width > 0 ? _displayOuter : ToRectInt32(OuterOf(ResolveDisplay()));
        int slackPx = Math.Max(2, (int)Math.Ceiling(ShapeSlackDip * scale));
        double neededPx = (IndicatorHitWidth + IndicatorGap) * scale + slackPx;

        bool placeRight = QueueLayoutPolicy.PlaceIndicatorRight(
            clientLeftPx,
            clientRightPx,
            _windowPhysW,
            origin.X + clientLeftPx,
            origin.X + clientRightPx,
            displayOuter.X,
            displayOuter.X + displayOuter.Width,
            neededPx);

        double hostLeft = placeRight
            ? sc.Right + IndicatorGap
            : sc.X - IndicatorGap - IndicatorHitWidth;

        Canvas.SetLeft(QueueIndicatorHost, hostLeft);
        Canvas.SetTop(QueueIndicatorHost, sc.Y);
        if (Math.Abs(QueueIndicatorHost.Height - sc.Height) > 0.5)
        {
            QueueIndicatorHost.Width = IndicatorHitWidth;
            QueueIndicatorHost.Height = sc.Height;
            UpdateScrollbarThumbPosition();
        }

        // Fluent 窗口尺寸 morph 期间系统材质未按轮廓遮罩，待 40ms ClipSettled 后再把透明悬停带并入命中区，避免闪出材质方块。
        if (_materialApplied && _backdrop?.GeometryMoving == true)
            return null;

        double rootX = placeRight
            ? rc.Right + IndicatorGap * _islandScale
            : rc.X - (IndicatorGap + IndicatorHitWidth) * _islandScale;
        double rootW = IndicatorHitWidth * _islandScale;

        return new ShapeRect(
            (int)Math.Round(rootX * dpi),
            (int)Math.Round(rc.Y * dpi),
            (int)Math.Round((rootX + rootW) * dpi),
            (int)Math.Round(rc.Bottom * dpi),
            (int)Math.Round(Math.Min(IndicatorHitWidth / 2.0, 8) * scale));
    }

    // ---- 指示器指针与滚轮交互 ----

    private void QueueIndicatorHost_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_dropping || IsDragging || IsTouchPointer(e)) return;
        _hover = true;
        _hoverGuard.Start();
        _indicatorHovered = true;
        _indicatorHideTimer?.Stop();
        RefreshScrollbarVisualState();
        SyncQueueIndicatorVisibility(animate: true);
    }

    private void QueueIndicatorHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (IsTouchPointer(e)) return;
        _indicatorHovered = false;
        RefreshScrollbarVisualState();
        if (!_scrollbarDragging)
        {
            SyncQueueIndicatorVisibility(animate: true);
        }
    }

    private void QueueIndicatorHost_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var queue = QueueSource();
        if (_dropping || !_expanded || queue.Count <= EffectiveQueueVisibleCards(queue)) return;
        int delta = e.GetCurrentPoint(QueueIndicatorHost).Properties.MouseWheelDelta;
        if (delta == 0) return;

        if (CurrentPageMode == QueuePageMode.Scroll)
        {
            ScrollQueueByWheel(delta);
        }
        else
        {
            PageQueue(delta < 0 ? 1 : -1);
        }
        e.Handled = true;
    }

    private void QueueIndicatorHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (CurrentPageMode != QueuePageMode.Scroll || _scrollbarCanvas == null || _scrollbarThumb == null || _scrollMaxOffset <= 0)
            return;

        var pt = e.GetCurrentPoint(QueueIndicatorHost);
        if (!pt.Properties.IsLeftButtonPressed) return;

        double trackHeight = Math.Max(1, QueueIndicatorHost.Height);
        var (thumbTop, thumbHeight) = QueueLayoutPolicy.ScrollbarThumb(
            trackHeight, _scrollViewportHeight, _scrollContentHeight, _scrollCurrentOffset, _scrollMaxOffset);

        double y = pt.Position.Y;
        if (y >= thumbTop && y <= thumbTop + thumbHeight)
        {
            _scrollbarGrabOffsetInThumb = y - thumbTop;
        }
        else
        {
            _scrollbarGrabOffsetInThumb = thumbHeight / 2.0;
            ApplyScrollbarDragY(y, trackHeight, thumbHeight);
        }

        _scrollbarDragging = true;
        _scrollbarDragPointerId = e.Pointer.PointerId;
        QueueIndicatorHost.CapturePointer(e.Pointer);
        _indicatorHideTimer?.Stop();
        RefreshScrollbarVisualState();
        SyncQueueIndicatorVisibility(animate: true);
        e.Handled = true;
    }

    private void QueueIndicatorHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrollbarDragging || e.Pointer.PointerId != _scrollbarDragPointerId || _scrollbarThumb == null)
            return;

        double trackHeight = Math.Max(1, QueueIndicatorHost.Height);
        double y = e.GetCurrentPoint(QueueIndicatorHost).Position.Y;
        ApplyScrollbarDragY(y, trackHeight, _scrollbarThumb.Height);
        e.Handled = true;
    }

    private void ApplyScrollbarDragY(double pointerY, double trackHeight, double thumbHeight)
    {
        double travel = Math.Max(1, trackHeight - thumbHeight);
        double ratio = Math.Clamp((pointerY - _scrollbarGrabOffsetInThumb) / travel, 0, 1);
        ScrollQueueToOffset(ratio * _scrollMaxOffset, animate: false);
    }

    private void QueueIndicatorHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrollbarDragging || e.Pointer.PointerId != _scrollbarDragPointerId) return;
        EndScrollbarDrag(e.Pointer);
        e.Handled = true;
    }

    private void QueueIndicatorHost_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrollbarDragging) return;
        EndScrollbarDrag(null);
    }

    private void EndScrollbarDrag(Pointer? pointer)
    {
        _scrollbarDragging = false;
        if (pointer != null) QueueIndicatorHost.ReleasePointerCapture(pointer);
        RefreshScrollbarVisualState();
        if (!_indicatorHovered && CurrentIndicatorMode == QueueIndicatorMode.Auto)
        {
            PulseQueueIndicator();
        }
        else
        {
            SyncQueueIndicatorVisibility(animate: true);
        }
    }
}
