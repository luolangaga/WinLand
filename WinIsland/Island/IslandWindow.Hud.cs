using Windows.Foundation;
using WinIsland.Core;

namespace WinIsland.Island;

/// <summary>
/// 岛体 HUD（<see cref="IIslandHud"/> 的宿主实现）：一条比紧凑小岛略大的胶囊，
/// 背景浅色填充按进度铺满。HUD 占用的是「临时内容」那一格 —— 与消息、插件自定义内容同级，
/// 优先级、悬停展开、投放面板等规则全都沿用 <see cref="ShowTemporary"/> 那套，不再开新状态。
///
/// 同一插件用同一个 <c>Key</c> 连续调用是原地更新：不换视图、不动尺寸，只把填充从当前值滑到新值，
/// 再把停留计时重置。音量/亮度这种成串变化的场景因此不会每一下都闪一次内容交接。
/// </summary>
public sealed partial class IslandWindow
{
    private HudView? _hudView;
    private string? _hudKey;

    /// <summary>显示 / 更新一条 HUD。只在 UI 线程调用（<c>IslandService</c> 已经编组）。</summary>
    public void ShowHud(string owner, IslandHudContent content)
    {
        if (content == null) return;

        // 展开态不弹 HUD：HUD 是「瞥一眼」用的系统提示，只属于小岛那一格。
        // 展开时岛体本身就是焦点，硬塞进去只会被挂成队列里的一张空荡大卡（一条 250×44 的
        // 胶囊躺在 420 宽的卡片中央），既难看也挤掉了真正该看的活动卡。
        if (_expanded || IsSuppressedByFullscreenEmbeddedTaskbar()) return;

        var size = HudView.Size;
        var duration = ClampHudDuration(content.Duration);

        // 同一个 owner + 同一个 Key，且岛体上挂的就是这条 HUD：原地更新。
        if (_hudView is { } existing
            && _tempContent != null
            && ReferenceEquals(_tempContent, existing.Root)
            && string.Equals(_tempOwner, owner, StringComparison.Ordinal)
            && string.Equals(_hudKey, content.Key, StringComparison.Ordinal))
        {
            existing.Apply(content, animate: true);
            _tempTimer.Interval = duration;
            _tempTimer.Start();
            UpdateVisibility();
            return;
        }

        var view = new HudView(content, _style, _light, HudRadius);
        ShowTemporary(view.Root, size, duration, owner);
        _hudView = view;
        _hudKey = content.Key;
    }

    /// <summary>收起某个插件正在显示的 HUD；它没在显示时什么都不做。</summary>
    public void DismissHud(string owner)
    {
        if (_hudView == null || !string.Equals(_tempOwner, owner, StringComparison.Ordinal)) return;
        DismissTemporary(owner);
    }

    /// <summary>
    /// 展开前把正在显示的 HUD 直接摘掉（不触发 <see cref="TransitionToLiveState"/>，调用方自己就要展开）。
    /// HUD 不参与展开栈：留着它，`OnHoverEnter` 会把它当成临时消息挂进队列首卡，
    /// 变成一张 420 宽、里面只放一条 250×44 胶囊的大白卡。
    /// </summary>
    private void DropHudForExpansion()
    {
        if (_hudView == null || _tempContent == null || !ReferenceEquals(_tempContent, _hudView.Root)) return;
        _tempTimer.Stop();
        _hudView = null;
        _hudKey = null;
        _tempContent = null;
        _tempOwner = null;
        _tempCard = null;
    }

    /// <summary>HUD 高度固定 44：圆角按当前风格与用户圆角比例算，和岛体 morph 完的圆角一致。</summary>
    private double HudRadius => IslandStyle.ResolveRadius(_style, HudView.Height, expanded: false, _radiusScale);

    /// <summary>停留时长的安全夹取：非正数回落到默认 1.6s，上限 10s（别让 HUD 长期占着岛体）。</summary>
    private static TimeSpan ClampHudDuration(TimeSpan duration)
    {
        const double defaultSeconds = 1.6;
        const double maxSeconds = 10;
        if (duration <= TimeSpan.Zero) return TimeSpan.FromSeconds(defaultSeconds);
        return duration > TimeSpan.FromSeconds(maxSeconds) ? TimeSpan.FromSeconds(maxSeconds) : duration;
    }
}
