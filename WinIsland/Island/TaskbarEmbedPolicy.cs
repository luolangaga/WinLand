namespace WinIsland.Island;

/// <summary>
/// 真嵌入模式（<c>island.bottomDock = embed</c>）在全屏场景下的纯策略与焦点自愈状态机。
/// 与 Win32 / WinUI 解耦，供回归测试直接覆盖所有双屏 DPI、任务栏遮挡与开始菜单失焦路径。
/// </summary>
internal static class TaskbarEmbedPolicy
{
    /// <summary>最近一次岛上指针交互（按下/滚轮）被视为导致开始菜单 Light-Dismiss 的时间窗口（毫秒）。</summary>
    public const long IslandClickDismissWindowMs = 450;

    /// <summary>
    /// 紧凑小岛（含底部偏移）是否能装进目标任务栏条带。
    /// 优先使用目标任务栏自身的 DPI，避免双屏不同缩放（如 200% ↔ 125%）切换时因岛窗口仍携带旧屏 DPI
    /// 而误判 <c>doesNotFitStrip</c> 造成假性脱离与二次重嵌入。
    /// </summary>
    public static bool StripFitsIsland(
        double restingHeightDip,
        double bottomOffsetDip,
        uint taskbarDpi,
        double fallbackDpiScale,
        double islandScale,
        int stripHeightPx)
    {
        if (stripHeightPx <= 0) return false;
        double dpiScale = taskbarDpi > 0 ? taskbarDpi / 96.0 : fallbackDpiScale;
        if (dpiScale <= 0) dpiScale = 1.0;
        double scale = dpiScale * (islandScale > 0 ? islandScale : 1.0);
        double offset = Math.Max(0, bottomOffsetDip);
        return (restingHeightDip + offset) * scale <= stripHeightPx;
    }

    /// <summary>
    /// 目标任务栏被全屏应用压在 Z 序下方时的嵌入处置策略：
    /// <list type="bullet">
    /// <item><see cref="EmbedOcclusionDecision.None"/>：未开启底部真嵌入，或目标任务栏当前未被全屏窗口压住（常规路径）。</item>
    /// <item><see cref="EmbedOcclusionDecision.StayEmbeddedFrozen"/>：岛已是该任务栏的子窗口，天然随父任务栏藏在全屏画面下方，冻结后台 Z 序提升、UIA 扫描与临时弹窗脱离，实现零 <c>SetParent</c> 惊扰。</item>
    /// <item><see cref="EmbedOcclusionDecision.HideDetachedWithoutEmbedding"/>：岛当前处于脱离态（如悬停展开未收完就按 Win 关菜单）或嵌在另一块屏的任务栏里（鼠标跨屏移入全屏屏），直接收起并隐藏顶层岛窗，绝不向已下沉的任务栏发起 <c>SetParent</c> 把它重新顶醒。</item>
    /// </list>
    /// </summary>
    public static EmbedOcclusionDecision DecideOcclusion(
        bool activeEmbedBottom,
        bool taskbarOccludedByFullscreen,
        bool currentlyEmbedded,
        nint embeddedTaskbar,
        nint targetTaskbar)
    {
        if (!activeEmbedBottom || !taskbarOccludedByFullscreen || targetTaskbar == nint.Zero)
            return EmbedOcclusionDecision.None;

        if (currentlyEmbedded && embeddedTaskbar == targetTaskbar)
            return EmbedOcclusionDecision.StayEmbeddedFrozen;

        return EmbedOcclusionDecision.HideDetachedWithoutEmbedding;
    }
}

internal enum EmbedOcclusionDecision
{
    None,
    StayEmbeddedFrozen,
    HideDetachedWithoutEmbedding,
}

internal enum ShellForegroundKind
{
    /// <summary>前台句柄瞬时为空（窗口切换间隙）。</summary>
    None,
    /// <summary>当前锚定屏上的全屏应用正处于前台。</summary>
    FullscreenOnAnchorDisplay,
    /// <summary>WinIsland 自身窗口（输入会话 / 右键菜单）。</summary>
    IslandOwnWindow,
    /// <summary>系统开始菜单 / 搜索 / 快捷设置等 Shell 浮层。</summary>
    ShellFlyout,
    /// <summary>主/副屏任务栏（<c>Shell_TrayWnd</c> / <c>Shell_SecondaryTrayWnd</c>）。</summary>
    Taskbar,
    /// <summary>其他普通应用窗口（用户主动切走了应用）。</summary>
    OtherWindow,
}

internal enum ShellFocusActionKind
{
    None,
    /// <summary>用户通过键盘（如再次按 Win / Esc）关闭了开始菜单，但系统焦点滞留在任务栏：立即收起岛并把前台交还全屏应用。</summary>
    CollapseAndRestoreFullscreen,
    /// <summary>用户此前点击岛卡片导致开始菜单 Light-Dismiss 到任务栏；现已离开岛与任务栏条带且岛已收起落定，把前台交还全屏应用以自动收起任务栏。</summary>
    RestoreFullscreenAfterIsland,
}

internal readonly record struct ShellFocusAction(ShellFocusActionKind Kind, nint TargetFullscreenHwnd)
{
    public static ShellFocusAction None => new(ShellFocusActionKind.None, nint.Zero);
}

internal readonly record struct ShellFocusObservation(
    nint ForegroundHwnd,
    ShellForegroundKind Kind,
    int DisplayLeft,
    int DisplayTop,
    int DisplayRight,
    int DisplayBottom,
    bool TrackedFullscreenStillValid,
    long NowTick,
    long LastIslandPointerTick,
    bool MouseButtonDown,
    bool CursorOverIsland,
    bool CursorOnTaskbarStrip,
    bool IslandSettledForRestore);

/// <summary>
/// 跟踪「全屏应用 → 按 Win 唤出开始菜单/任务栏 →（可选）与岛交互 → 关闭开始菜单或移回全屏画面」期间的前台焦点链。
/// 只在全屏窗口仍保持全屏可见、且用户未主动点击外部任务栏或切换到其他应用时才把卡在任务栏上的前台交还给原全屏窗口。
/// </summary>
internal sealed class FullscreenShellFocusTracker
{
    private nint _trackedFullscreen;
    private (int Left, int Top, int Right, int Bottom) _trackedDisplay;
    private bool _wasShellFlyout;
    private bool _islandDisrupted;

    public nint TrackedFullscreenHwnd => _trackedFullscreen;
    public (int Left, int Top, int Right, int Bottom) TrackedDisplay => _trackedDisplay;
    public bool HasTrackedFullscreen => _trackedFullscreen != nint.Zero;
    public bool IsIslandDisrupted => _islandDisrupted;

    public void Reset()
    {
        _trackedFullscreen = nint.Zero;
        _trackedDisplay = default;
        _wasShellFlyout = false;
        _islandDisrupted = false;
    }

    /// <summary>岛上发生实际交互（点击卡片/翻页按钮/滚动条/滚轮/输入会话）时登记。</summary>
    public void NotifyIslandInteraction()
    {
        if (_trackedFullscreen != nint.Zero)
            _islandDisrupted = true;
    }

    public ShellFocusAction Observe(in ShellFocusObservation obs)
    {
        if (obs.Kind == ShellForegroundKind.FullscreenOnAnchorDisplay && obs.ForegroundHwnd != nint.Zero)
        {
            _trackedFullscreen = obs.ForegroundHwnd;
            _trackedDisplay = (obs.DisplayLeft, obs.DisplayTop, obs.DisplayRight, obs.DisplayBottom);
            _wasShellFlyout = false;
            _islandDisrupted = false;
            return ShellFocusAction.None;
        }

        if (_trackedFullscreen == nint.Zero || !obs.TrackedFullscreenStillValid)
        {
            Reset();
            return ShellFocusAction.None;
        }

        switch (obs.Kind)
        {
            case ShellForegroundKind.None:
                return ShellFocusAction.None;

            case ShellForegroundKind.IslandOwnWindow:
                _islandDisrupted = true;
                _wasShellFlyout = false;
                return ShellFocusAction.None;

            case ShellForegroundKind.ShellFlyout:
                _wasShellFlyout = true;
                return ShellFocusAction.None;

            case ShellForegroundKind.OtherWindow:
                Reset();
                return ShellFocusAction.None;

            case ShellForegroundKind.Taskbar:
            {
                bool recentIslandClick = obs.LastIslandPointerTick > 0
                                         && obs.NowTick - obs.LastIslandPointerTick <= TaskbarEmbedPolicy.IslandClickDismissWindowMs;

                // 用户在岛外用鼠标点击任务栏/托盘图标：尊重用户对任务栏的操作，不再自动抢回全屏应用
                if (obs.MouseButtonDown && !obs.CursorOverIsland && !recentIslandClick)
                {
                    Reset();
                    return ShellFocusAction.None;
                }

                if (_wasShellFlyout)
                {
                    _wasShellFlyout = false;

                    // 因点击/滚动岛上控件触发开始菜单 Light-Dismiss：保持任务栏与岛在场，等用户交互完再恢复
                    if (recentIslandClick || (obs.MouseButtonDown && obs.CursorOverIsland))
                    {
                        _islandDisrupted = true;
                        return ShellFocusAction.None;
                    }

                    // 没有鼠标点击（按了第二次 Win 或 Esc 关闭开始菜单），但系统焦点落到了任务栏而非原全屏窗口
                    var target = _trackedFullscreen;
                    _islandDisrupted = false;
                    return new ShellFocusAction(ShellFocusActionKind.CollapseAndRestoreFullscreen, target);
                }

                if (_islandDisrupted
                    && obs.IslandSettledForRestore
                    && !obs.MouseButtonDown
                    && !obs.CursorOverIsland
                    && !obs.CursorOnTaskbarStrip)
                {
                    var target = _trackedFullscreen;
                    _islandDisrupted = false;
                    return new ShellFocusAction(ShellFocusActionKind.RestoreFullscreenAfterIsland, target);
                }

                return ShellFocusAction.None;
            }

            default:
                return ShellFocusAction.None;
        }
    }
}
