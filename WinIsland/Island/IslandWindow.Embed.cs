using System.Diagnostics;
using System.Runtime.InteropServices;
using WinIsland.Core;

namespace WinIsland.Island;

/// <summary>
/// 「真嵌入」模式（island.bottomDock = embed）：静止小岛态把岛窗口 SetParent 进任务栏，
/// 成为 Shell_TrayWnd / Shell_SecondaryTrayWnd 的亲儿子 —— 机制抄自 airtaxi/Deskband11Lib（MIT）。
///
/// 与旧的「置顶覆盖窗 + UIA 空闲段落位」（overlay，默认）的本质区别：
///  · 岛随任务栏自动隐藏/显现（子窗口天然跟随父窗口），不再靠 120ms 轮询追；
///  · 不再需要置顶自愈 —— 开始菜单/搜索浮层盖住任务栏时岛正确地待在它们下面；
///  · 岛是任务栏的一部分，explorer 重启时子窗口会被一起销毁（见 OnEmbedWindowLost 的自愈）。
///
/// 状态机只有一条规矩：**只有「静止的紧凑小岛」才嵌入**。展开、临时消息/HUD、文件投放、
/// 手动拖拽、聚光卡遮挡、输入会话、触控展开 —— 任何一种需要超出任务栏条带的状态，都先
/// 脱离任务栏变回置顶覆盖窗（屏幕位置不变），状态结束后由看门狗重新嵌入。
/// 展开动画因此一个像素都不受影响（AGENTS.md 的几何不变式全部保留）。
///
/// 嵌入期间窗口移动一律走 <see cref="MoveWindowPhysical"/>：子窗口的 SetWindowPos 坐标是
/// **父窗口客户区坐标**，不是屏幕坐标 —— 这是实测踩过的坑（直接传屏幕坐标会把窗口甩到屏幕外）。
/// </summary>
public sealed partial class IslandWindow
{
    private const string BottomDockKey = "island.bottomDock";
    private const string DockEmbed = "embed";

    /// <summary>当前是否真的嵌在任务栏里（是它的子窗口）。</summary>
    internal bool IsEmbedded => _embedded;

    private bool _embedded;
    private nint _embedTaskbar;
    private bool _embedLostHandled;
    private Windows.Graphics.RectInt32 _embedTarget;
    private long _nextEmbedRepair;
    /// <summary>底部真嵌入下，当前目标屏的任务栏正被全屏窗口压在下方。</summary>
    private bool _embedTaskbarOccluded;
    /// <summary>目标任务栏被全屏窗口压在下方、且岛尚未作为其子窗口嵌入时，临时隐藏脱离态岛窗以避免顶醒任务栏或遮挡全屏画面。</summary>
    private bool _embedOccludedHidden;
    private readonly FullscreenShellFocusTracker _shellFocusTracker = new();
    private long _lastIslandPointerAt;
    private nint _lastObservedForegroundHwnd;
    private long _embedRejectWarnedAt;
    private int _embedRejectWarnedError;

    /// <summary>当前是否处于「底部真嵌入（无手动落点、且未被规则/全屏策略显式隐藏或缩为色条）」生效态。</summary>
    private bool ActiveBottomEmbedMode
        => EmbedSettingOn && _bottomAnchored && !HasManualPlacement && !OverlaySuppressed;

    /// <summary>
    /// 底部真嵌入下，目标屏任务栏正被全屏应用压在 Z 序下方：此时岛应当随任务栏一起静默藏在全屏画面后，
    /// 不响应悬停展开，也不因后台临时消息/HUD 脱离任务栏跳到全屏画面上方。
    /// </summary>
    private bool IsSuppressedByFullscreenEmbeddedTaskbar()
    {
        if (!ActiveBottomEmbedMode) return false;
        if (_embedTaskbarOccluded || _embedOccludedHidden) return true;

        var outer = OuterOf(ResolveDisplay());
        return Win32.GetTaskbarStripFor(outer) is { Visible: true } s
               && s.Docked.Bottom >= outer.Bottom - Win32.SliverPx
               && Win32.IsTaskbarOccludedByFullscreen(outer, s.Handle);
    }

    private void RecordIslandPointerInteraction()
    {
        _lastIslandPointerAt = Environment.TickCount64;
        _shellFocusTracker.NotifyIslandInteraction();
    }

    private void CollapseExpandedForFullscreenHide()
    {
        _hoverIntent.Stop();
        _hoverGuard.Stop();
        _hover = false;
        ClearTouchExpand();
        if (_input.IsActive) _input.End();
        if (_expanded) OnHoverExit();
    }

    /// <summary>
    /// 跟踪全屏应用期间按 Win 打开开始菜单/唤出任务栏的前台焦点链，在开始菜单关闭后焦点意外卡在任务栏、
    /// 或用户点击岛卡片触发开始菜单 Light-Dismiss 并结束交互移回全屏画面时，自动将前台交还全屏窗口。
    /// </summary>
    private void TrackFullscreenShellFocus(Win32.RECT outer, Win32.TaskbarStrip? strip)
    {
        if (OverlaySuppressed)
        {
            _shellFocusTracker.Reset();
            return;
        }

        var fg = Win32.GetForegroundWindowHandle();
        ShellForegroundKind kind;
        if (fg == nint.Zero)
        {
            kind = ShellForegroundKind.None;
        }
        else if (Win32.IsFullscreenWindowOnDisplay(fg, outer, allowNotificationState: true))
        {
            kind = ShellForegroundKind.FullscreenOnAnchorDisplay;
        }
        else if (fg == _hwnd || (_spotlightOccluded && Win32.IsOwnProcessWindow(fg)))
        {
            kind = ShellForegroundKind.IslandOwnWindow;
        }
        else if (Win32.IsShellFlyoutWindow(fg))
        {
            kind = ShellForegroundKind.ShellFlyout;
        }
        else if (Win32.IsTaskbarWindow(fg))
        {
            kind = ShellForegroundKind.Taskbar;
        }
        else
        {
            kind = ShellForegroundKind.OtherWindow;
        }

        bool trackedValid = false;
        if (_shellFocusTracker.HasTrackedFullscreen)
        {
            var td = _shellFocusTracker.TrackedDisplay;
            var trackedDisplay = new Win32.RECT { Left = td.Left, Top = td.Top, Right = td.Right, Bottom = td.Bottom };
            trackedValid = Win32.IsFullscreenWindowOnDisplay(
                _shellFocusTracker.TrackedFullscreenHwnd,
                trackedDisplay,
                allowNotificationState: fg == _shellFocusTracker.TrackedFullscreenHwnd);
        }

        Win32.GetCursorPos(out var cursor);
        bool onTaskbarStrip = strip is { Visible: true } s
                              && cursor.X >= s.Docked.Left && cursor.X <= s.Docked.Right
                              && cursor.Y >= s.Docked.Top && cursor.Y <= s.Docked.Bottom;
        bool mouseDown = Win32.IsKeyDown(Win32.VK_LBUTTON)
                         || Win32.IsKeyDown(Win32.VK_RBUTTON)
                         || Win32.IsKeyDown(Win32.VK_MBUTTON);
        bool islandBusy = _expanded || _hover || _touchExpand || _input.IsActive || _dropping || _spotlightOccluded;
        bool embedReady = !ActiveBottomEmbedMode || _embedded || !TaskbarStripFitsIsland(outer, strip);
        bool settledForRestore = !islandBusy && !_sizing && !_sliding && embedReady;

        var action = _shellFocusTracker.Observe(new ShellFocusObservation(
            ForegroundHwnd: fg,
            Kind: kind,
            DisplayLeft: outer.Left,
            DisplayTop: outer.Top,
            DisplayRight: outer.Right,
            DisplayBottom: outer.Bottom,
            TrackedFullscreenStillValid: trackedValid,
            NowTick: Environment.TickCount64,
            LastIslandPointerTick: _lastIslandPointerAt,
            MouseButtonDown: mouseDown,
            CursorOverIsland: IsCursorOverIsland(),
            CursorOnTaskbarStrip: onTaskbarStrip,
            IslandSettledForRestore: settledForRestore));

        switch (action.Kind)
        {
            case ShellFocusActionKind.CollapseAndRestoreFullscreen:
                CollapseExpandedForFullscreenHide();
                if (Win32.TryRestoreForegroundWindow(action.TargetFullscreenHwnd))
                {
                    _log.Debug($"开始菜单关闭后焦点滞留任务栏，已恢复全屏窗口前台（hwnd=0x{action.TargetFullscreenHwnd:X}）。");
                }
                break;

            case ShellFocusActionKind.RestoreFullscreenAfterIsland:
                if (Win32.TryRestoreForegroundWindow(action.TargetFullscreenHwnd))
                {
                    _log.Debug($"岛交互结束后焦点滞留任务栏，已恢复全屏窗口前台（hwnd=0x{action.TargetFullscreenHwnd:X}）。");
                }
                break;
        }
    }

    /// <summary>
    /// 评估底部真嵌入下的目标任务栏是否正被全屏应用压在下方：
    /// 已嵌入该任务栏时冻结后台操作（随任务栏天然隐匿）；尚未嵌入该任务栏时收起并隐藏顶层岛窗，避免 <c>SetParent</c> 惊醒任务栏。
    /// </summary>
    private bool UpdateEmbedTaskbarOcclusion(Win32.RECT outer, Win32.TaskbarStrip? strip)
    {
        bool activeEmbed = ActiveBottomEmbedMode;
        var taskbar = strip is { Visible: true } s && s.Docked.Bottom >= outer.Bottom - Win32.SliverPx
            ? s.Handle
            : nint.Zero;
        bool occluded = activeEmbed && taskbar != nint.Zero && Win32.IsTaskbarOccludedByFullscreen(outer, taskbar);
        _embedTaskbarOccluded = occluded;

        var decision = TaskbarEmbedPolicy.DecideOcclusion(activeEmbed, occluded, _embedded, _embedTaskbar, taskbar);
        switch (decision)
        {
            case EmbedOcclusionDecision.None:
                if (_embedOccludedHidden)
                {
                    _embedOccludedHidden = false;
                    GrowCanvasIfNeeded();
                    ApplyCanvasBounds();
                    UpdateVisibility();
                }
                return false;

            case EmbedOcclusionDecision.StayEmbeddedFrozen:
                if (_embedOccludedHidden)
                {
                    _embedOccludedHidden = false;
                    UpdateVisibility();
                }
                return true;

            case EmbedOcclusionDecision.HideDetachedWithoutEmbedding:
                if (!_dropping && !_spotlightOccluded)
                {
                    if (_embedded) DetachFromTaskbar("targetTaskbarOccluded");
                    if (!_embedOccludedHidden)
                    {
                        _embedOccludedHidden = true;
                        UpdateVisibility();
                    }
                    else if (_shown)
                    {
                        UpdateVisibility();
                    }
                }
                return true;

            default:
                return false;
        }
    }

    private void RepairEmbeddedBounds()
    {
        if (!_embedded || _sizing || _embedTarget.Width <= 0 || Environment.TickCount64 < _nextEmbedRepair) return;
        if (!Win32.TryGetWindowRect(_hwnd, out var actual)) return;
        var target = _embedTarget;
        if (!TaskbarRecovery.Drifted(actual.Left - target.X, actual.Top - target.Y,
            actual.Right - actual.Left - target.Width, actual.Bottom - actual.Top - target.Height)) return;

        _nextEmbedRepair = Environment.TickCount64 + 1000;
        ApplyCanvasBounds();
    }

    private const uint SWP_NOZORDER_LOCAL = 0x0004;
    private const uint SWP_NOACTIVATE_LOCAL = 0x0010;

    /// <summary>设置里是否要求真嵌入（"reserve" 是早期实验留下的同义值，一并认）。</summary>
    private bool EmbedSettingOn
    {
        get
        {
            var v = _settings.Get(BottomDockKey, "overlay");
            return v == DockEmbed || v == "reserve";
        }
    }

    /// <summary>
    /// 此刻是否应当处于嵌入态。全部条件 AND：
    /// 设置开启 + 底部锚定 + 岛可见 + 静止紧凑态（无展开/消息/投放/拖拽/聚光/输入/触控）
    /// + 没有手动落点 + 任务栏真的在屏幕上。
    ///
    /// **尺寸动画不再是脱离条件**：岛体的尺寸 morph 只动 XAML（画布提前预留好、
    /// 不动 HWND），嵌在任务栏里照样能播。把它算进脱离条件时，任何一次插件内容刷新（宽度/高度微调）
    /// 都会让岛从任务栏里弹出来、120ms 后再塞回去 —— 屏幕上就是「岛时不时跳出来一下」。
    /// </summary>
    private bool EmbedWanted(bool fits) =>
        EmbedSettingOn && _bottomAnchored && _shown &&
        !_expanded && !_dropping && _tempContent == null &&
        !IsDragging && !HasManualPlacement && !_spotlightOccluded &&
        !_touchExpand && !_input.IsActive &&
        !_taskbarHidden && fits;

    /// <summary>紧凑小岛（连同底部偏移）是否整块装得进任务栏条带 —— 装不进就只能回覆盖窗，否则被父窗口裁掉一截。</summary>
    private bool TaskbarStripFitsIsland(Win32.RECT outer, Win32.TaskbarStrip? strip)
    {
        // 条带必须真的贴在屏幕底边（任务栏被挪到顶部/侧边时不能按底部模式嵌）
        if (strip is not { Visible: true } s || s.Docked.Bottom < outer.Bottom - Win32.SliverPx) return false;
        uint trayDpi = s.Handle != nint.Zero ? Win32.GetDpiForWindow(s.Handle) : 0;
        double offset = Math.Max(0, _settings.Get("island.bottomOffset", 2.0));
        return TaskbarEmbedPolicy.StripFitsIsland(
            RestingIslandSize.Height,
            offset,
            trayDpi,
            DpiScale,
            _islandScale,
            s.Docked.Bottom - s.Docked.Top);
    }

    /// <summary>当前没在嵌入态时，是哪些条件挡着 —— 只用于日志，排查「岛怎么又跑出来了」。</summary>
    private string EmbedBlockers(bool fits)
    {
        var list = new List<string>(6);
        if (!EmbedSettingOn) list.Add("bottomDock≠embed");
        if (!_bottomAnchored) list.Add("position≠bottom");
        if (!_shown) list.Add("hidden");
        if (_expanded) list.Add("expanded");
        if (_dropping) list.Add("dropping");
        if (_tempContent != null) list.Add("temporary");
        if (IsDragging) list.Add("dragging");
        if (HasManualPlacement) list.Add("manualPlacement");
        if (_spotlightOccluded) list.Add("spotlight");
        if (_touchExpand) list.Add("touchExpand");
        if (_input.IsActive) list.Add("inputSession");
        if (_taskbarHidden) list.Add("taskbarHidden");
        if (!fits) list.Add("doesNotFitStrip");
        return list.Count == 0 ? "none" : string.Join(",", list);
    }

    /// <summary>
    /// 嵌入/脱离的唯一裁决入口。看门狗每拍调用（兜底），各状态切换点同步调用（抢在动画前）。
    /// 幂等：已经在目标态时只做 Z 序自愈，不动窗口。
    /// </summary>
    private void SyncEmbedding(Win32.RECT outer, Win32.TaskbarStrip? strip, bool taskbarOccluded = false)
    {
        // 嵌入期间窗口被外部销毁（explorer 重启会连带销毁子窗口）：自愈
        if (_embedded && !Win32.IsWindow(_hwnd))
        {
            OnEmbedWindowLost();
            return;
        }

        // 任务栏正被全屏窗口压在下方：已嵌入时静默冻结、未嵌入时已由 UpdateEmbedTaskbarOcclusion 收起隐藏，绝不触碰 SetParent / 子窗口 Z 序
        if (taskbarOccluded) return;

        bool fits = TaskbarStripFitsIsland(outer, strip);
        bool want = EmbedWanted(fits);
        var taskbar = strip?.Handle ?? nint.Zero;

        if (_embedded)
        {
            if (!want || taskbar == nint.Zero || taskbar != _embedTaskbar || Win32.GetParent(_hwnd) != _embedTaskbar)
            {
                // 状态变了 / 锚定屏换了任务栏：先脱离回覆盖窗，重新落位（下一拍再嵌新的）
                string reason = !want ? EmbedBlockers(fits) : "taskbarChanged";
                DetachFromTaskbar(reason);
                ApplyCanvasBounds();
                return;
            }

            Win32.EnsureChildAboveTaskbarContent(_hwnd, _embedTaskbar);
            return;
        }

        // Let an outgoing message or expanded card finish shrinking before the
        // parent starts clipping it. Never detach an already embedded compact morph.
        if (!want || _sizing || _sliding) return;

        if (taskbar == nint.Zero) return;

        // DPI 必须与任务栏一致（跨屏搬动后 DWM 传播有延迟，不一致时等下一拍）
        if (Win32.GetDpiForWindow(_hwnd) != Win32.GetDpiForWindow(taskbar)) return;

        EmbedInto(taskbar);
    }

    /// <summary>嵌入：预先切 WS_CHILD / 关闭 Presenter 置顶 → SetParent 进任务栏 → 按客户区坐标重新落位 → 压到 XAML 桥之上。</summary>
    private void EmbedInto(nint taskbar)
    {
        // 先关闭 WinUI Presenter 的顶层置顶断言并切为子窗口样式，避免 SetParent 被拒或后台写回 WS_EX_TOPMOST
        _presenter.IsAlwaysOnTop = false;
        Win32.SetChildMode(_hwnd, true);
        Win32.PrepareEmbeddedChildBeforeSetParent(_hwnd, noActivate: !_input.IsActive);
        if (Win32.SetParent(_hwnd, taskbar) == nint.Zero && Marshal.GetLastWin32Error() is int err and not 0)
        {
            Win32.SetChildMode(_hwnd, false);
            _presenter.IsAlwaysOnTop = true;
            Win32.MakeIslandStyle(_hwnd, noActivate: !_input.IsActive);
            long now = Environment.TickCount64;
            if (err != _embedRejectWarnedError || now - _embedRejectWarnedAt >= 5000)
            {
                _embedRejectWarnedError = err;
                _embedRejectWarnedAt = now;
                _log.Warn($"嵌入任务栏失败：SetParent 被拒绝（Win32 错误 {err}），保持覆盖窗模式。");
            }
            return;
        }

        _embedRejectWarnedError = 0;
        _embedded = true;
        _embedTaskbar = taskbar;
        Win32.MakeEmbeddedChildStyle(_hwnd, noActivate: !_input.IsActive);
        ApplyCanvasBounds();
        Win32.EnsureChildAboveTaskbarContent(_hwnd, taskbar);
        UpdateHitRegion(force: true);
        _log.Info($"已嵌入任务栏（hwnd=0x{taskbar:X}）：岛现在是任务栏的子窗口。");
    }

    /// <summary>
    /// 脱离：变回置顶覆盖窗，**屏幕位置一像素不动**（展开/投放/消息动画从原处继续）。
    /// 顺序与嵌入相反：先摘子窗口标记，再 SetParent(null)，再写回 WS_POPUP 样式。
    /// </summary>
    private void DetachFromTaskbar(string reason = "unspecified")
    {
        if (!_embedded) return;

        Win32.TryGetWindowRect(_hwnd, out var screen);
        Win32.SetChildMode(_hwnd, false);
        Win32.SetParent(_hwnd, nint.Zero);
        _embedded = false;
        _embedTaskbar = nint.Zero;
        _presenter.IsAlwaysOnTop = true;

        Win32.MakeIslandStyle(_hwnd, noActivate: !_input.IsActive);
        // 子窗口期间 AppWindow 的位置缓存已失效，用 Win32 直接按屏幕坐标摆回去
        Win32.SetWindowPos(_hwnd, new nint(-1), screen.Left, screen.Top,
            Math.Max(1, screen.Right - screen.Left), Math.Max(1, screen.Bottom - screen.Top),
            SWP_NOACTIVATE_LOCAL);
        Win32.RemoveDwmBorder(_hwnd);
        Win32.ClearClientTransparent(_hwnd);
        UpdateHitRegion(force: true);
        _log.Info($"已脱离任务栏（{reason}），暂时变回置顶覆盖窗。");
    }

    /// <summary>
    /// 窗口移动的统一出口：嵌入态换算成任务栏客户区坐标走 SetWindowPos，
    /// 覆盖态照旧走 AppWindow.MoveAndResize。所有会移动岛窗口的路径都必须经过这里。
    /// </summary>
    private void MoveWindowPhysical(int x, int y, int w, int h)
    {
        if (_embedded)
        {
            _embedTarget = new(x, y, w, h);
            var point = new Win32.POINT { X = x, Y = y };
            if (!Win32.ScreenToClient(_embedTaskbar, ref point)) return;
            Win32.SetWindowPos(_hwnd, nint.Zero, point.X, point.Y, w, h,
                SWP_NOZORDER_LOCAL | SWP_NOACTIVATE_LOCAL);
            Win32.RemoveDwmBorder(_hwnd);
            return;
        }

        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
    }

    /// <summary>
    /// 窗口左上角的屏幕坐标（物理像素）。嵌入态 AppWindow.Position 是失效的顶层缓存，
    /// 一律以 GetWindowRect 为准 —— 几何计算（命中、聚光卡飞入起点、拖拽抓取）都读这里。
    /// </summary>
    private (int X, int Y) ScreenOrigin
    {
        get
        {
            if (Win32.TryGetWindowRect(_hwnd, out var r)) return (r.Left, r.Top);
            var p = AppWindow.Position;
            return (p.X, p.Y);
        }
    }

    /// <summary>
    /// explorer 重启：任务栏窗口被销毁时，嵌在里面的岛窗口被连带销毁（Win32 父子关系）。
    /// 岛窗口无法在原 Window 对象上重建 HWND，所以整进程自愈：拉起一个新实例（--restart
    /// 会等旧实例退出后抢闸门），然后本实例正常退出（设置照常 flush）。
    /// </summary>
    private void OnEmbedWindowLost()
    {
        if (_embedLostHandled) return;
        _embedLostHandled = true;
        _embedded = false;
        _log.Error("explorer 重启：嵌入的岛窗口随任务栏一起被销毁，正在重启 WinIsland 重建岛体。");

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--restart",
                    UseShellExecute = false,
                });
            }
        }
        catch (Exception ex)
        {
            _log.Error($"重启 WinIsland 失败：{ex.Message}");
        }

        _host?.RequestExit();
    }
}