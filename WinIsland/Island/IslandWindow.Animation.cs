using System.Diagnostics;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace WinIsland.Island;

public sealed partial class IslandWindow
{
    private double _radiusTarget = 17;
    private bool _sizing;
    private long _sizeStart;
    private double _sizeMilliseconds, _fromRadius;
    private Size _fromSize;
    private BackEase? _bounce;
    private Size _currentTotalSize = IdleBaseSize;

    private void StopSizeMotion()
    {
        if (!_sizing) return;
        CompositionTarget.Rendering -= RenderSize;
        _sizing = false;
    }

    private void ApplyCornerRadius(double height, bool expanded)
    {
        _radiusHeight = height;
        _radiusExpanded = expanded;
        _radiusTarget = IslandStyle.ResolveRadius(_style, height, expanded, _radiusScale);
        if (!_sizing) _mainSurface.SetRadius(_radiusTarget);
    }

    /// <summary>
    /// 临时内容（消息 / 插件自定义内容）的圆角档位：高过一条胶囊就按卡片算 ——
    /// 两行正文的高卡若还用 height/2，两端会圆成跑道形，不像卡片。
    /// </summary>
    private void ApplyTemporaryRadius(double height)
        => ApplyCornerRadius(height, expanded: height > IslandStyle.MessageCardHeight);

    private void AnimateIslandSize(Size islandTarget, TimeSpan duration, bool isTemporary = false)
    {
        var totalTarget = isTemporary ? islandTarget : ComputeTotalSize(_expanded);
        EnsureCanvas();
        _currentTotalSize = totalTarget;
        // Compare logical targets before reading ActualWidth: DPI rounding can
        // leave the arranged dimensions fractionally different at rest.
        if (islandTarget == _currentIsland)
        {
            if (!_sizing)
            {
                UpdateHitRegion();
                return;
            }
            if (duration.TotalMilliseconds > 1) return;
        }

        // Rapid reversals start at the last arranged frame.
        StopSizeMotion();
        _fromSize = IslandRoot.ActualWidth > 0 && IslandRoot.ActualHeight > 0
            ? new Size(IslandRoot.ActualWidth, IslandRoot.ActualHeight) : _currentIsland;
        _fromRadius = IslandRoot.CornerRadius.TopLeft;
        _currentIsland = islandTarget;
        if (_fromSize == islandTarget || duration.TotalMilliseconds <= 1)
        {
            IslandRoot.Width = islandTarget.Width;
            IslandRoot.Height = islandTarget.Height;
            UpdateHitRegion();
            return;
        }

        _bounce = _style != IslandStyleKind.Fluent && _settings.Get(BounceKey, true)
            && islandTarget.Height >= _fromSize.Height && islandTarget.Width >= _fromSize.Width
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = isTemporary ? 0.06 : 0.10 }
            : null;
        _sizeMilliseconds = duration.TotalMilliseconds;
        _sizeStart = Stopwatch.GetTimestamp();
        _sizing = true;
        CompositionTarget.Rendering += RenderSize;
    }

    // Keep layout and the native input contour on the same frame.
    private void RenderSize(object? sender, object args)
    {
        if (!_sizing) return;
        double t = Stopwatch.GetElapsedTime(_sizeStart).TotalMilliseconds / _sizeMilliseconds;
        if (t >= 1)
        {
            StopSizeMotion();
            IslandRoot.Width = _currentIsland.Width;
            IslandRoot.Height = _currentIsland.Height;
            _mainSurface.SetRadius(_radiusTarget);
            UpdateHitRegion();
            return;
        }

        double p = _bounce?.Ease(t) ?? MotionCurve.Ease(t);
        double width = _fromSize.Width + (_currentIsland.Width - _fromSize.Width) * p;
        double height = _fromSize.Height + (_currentIsland.Height - _fromSize.Height) * p;
        IslandRoot.Width = width;
        IslandRoot.Height = height;
        _mainSurface.SetRadius(Math.Clamp(_fromRadius + (_radiusTarget - _fromRadius) * p,
            0, Math.Min(width, height) / 2));
    }
}
