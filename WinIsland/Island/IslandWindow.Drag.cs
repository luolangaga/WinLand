using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using WinIsland.Core;

namespace WinIsland.Island;

public sealed partial class IslandWindow
{
    #region 拖拽定位（按住 Alt + 左键 / 中键拖动岛体）

    /// <summary>
    /// 拖拽落点（物理像素，虚拟桌面绝对坐标）：岛体左上角在屏幕上的位置。
    /// 以前存的是「相对显示器外框」的坐标 —— 拖到另一块屏以后，同一个值会被解释成另一块屏的相对位置，
    /// 松手瞬间岛就被挪走/拉回（issue #15「位置无法操控」）。现在一律存绝对坐标，另存一份
    /// 「这块落点属于哪块屏」，换屏时不误用。
    /// </summary>
    private const string DragXKey = "island.dragX";
    private const string DragYKey = "island.dragY";
    private const string DragDisplayKey = "island.dragDisplay";

    /// <summary>开始拖拽需要先移动这么多物理像素，避免单击时的微小抖动把岛挪走。</summary>
    private const double DragStartPx = 4;

    /// <summary>
    /// 按下点（屏幕坐标）到**窗口左上角**的偏移。拖动时窗口原点 = 光标 − 这个偏移。
    /// 注意是「到窗口左上角」，不是「到光标自己」：存成光标位置的话，第一次移动会把窗口
    /// 直接摆到「移动了多少像素」这个绝对坐标上（岛瞬间飞到屏幕左上角），随后一路错位。
    /// </summary>
    private Win32.POINT _dragGrab;
    private bool _dragging;
    private bool _dragArmed;
    private Win32.POINT _dragOriginCursor;
    /// <summary>本次拖拽捕获的指针：窗口是 NOACTIVATE + 形状窗，不捕获的话光标一滑出岛体形状就收不到移动。</summary>
    private Pointer? _dragPointer;
    /// <summary>正在收尾（EndDrag/CancelDrag 内部释放捕获）：PointerCaptureLost 不要把它当成用户取消。</summary>
    private bool _endingDrag;
    /// <summary>拖拽期间被推迟的设置刷新：松手后补一次，绝不在拖动中途重排窗口。</summary>
    private bool _deferredRefresh;

    /// <summary>拖拽会话（含「已按下、还没越过起始阈值」）。期间悬停、展开、看门狗落位一律让路。</summary>
    private bool IsDragging => _dragArmed || _dragging;

    /// <summary>
    /// 拖拽/落点用的岛体尺寸（DIP）：取「静止（收起）」尺寸，不用 <c>ActualWidth/ActualHeight</c>
    /// （尺寸动画的中间值）。顶部模式岛体顶边固定、底部模式底边固定，用静止尺寸反推窗口原点，
    /// 松手落盘的位置和用户看到的位置就是同一个。
    /// </summary>
    private Size DragBodySize => RestingIslandSize;

    /// <summary>
    /// 判断这次按下是否要开始拖拽：Alt + 左键，或中键。
    /// 两种都刻意避开「普通左键」—— 左键点击岛体是插件的主操作（播放/暂停、打开聚光卡），
    /// 不能被拖拽抢走。中键原本只用来关消息：按住拖动才算拖拽，单击仍关消息
    /// （调用点在 IslandRoot_PointerReleased）。
    ///
    /// 这里**不改 Handled**：中键单击还要靠 Tapped/松手走原来的路径，标了 handled
    /// 会让「关消息」那一下失效。真正开始拖动时才由 <see cref="ContinueDrag"/> 吃掉事件。
    /// </summary>
    private bool TryBeginDrag(PointerRoutedEventArgs e)
    {
        if (_dropping || _spotlightOccluded || IsDragging) return false;

        var point = e.GetCurrentPoint(IslandRoot);
        // 键盘状态双通道：NOACTIVATE 的岛窗口上 KeyModifiers 偶尔拿不到 Alt（Alt 也会被系统
        // 菜单循环先吃掉），再查一次真实按键状态。
        bool altDown = e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Menu)
                       || Win32.IsKeyDown(Win32.VK_MENU);
        bool middle = point.Properties.IsMiddleButtonPressed;

        if (!middle && !(altDown && point.Properties.IsLeftButtonPressed)) return false;

        Win32.GetCursorPos(out var cursor);
        var origin = ScreenOrigin;
        _dragOriginCursor = cursor;
        _dragGrab = new Win32.POINT { X = cursor.X - origin.X, Y = cursor.Y - origin.Y };
        _dragArmed = true;
        _dragging = false;
        _dragPointer = e.Pointer;
        return true;
    }

    /// <summary>指针移动：越过起始阈值后真正开始拖动窗口。</summary>
    private void ContinueDrag(PointerRoutedEventArgs e)
    {
        if (!_dragArmed) return;

        Win32.GetCursorPos(out var cursor);
        int dx = cursor.X - _dragOriginCursor.X;
        int dy = cursor.Y - _dragOriginCursor.Y;
        if (!_dragging)
        {
            if (Math.Abs(dx) < DragStartPx && Math.Abs(dy) < DragStartPx) return;
            BeginDragSession();
        }

        MoveWithCursor(cursor);
        e.Handled = true;
    }

    private void BeginDragSession()
    {
        _dragging = true;

        // 真嵌入态先脱离任务栏：拖拽要把岛摆到任意屏幕位置（含手动落点），子窗口做不到
        if (_embedded) DetachFromTaskbar("drag");

        // 展开态先收起来：拖着一大摞卡片走既难瞄也遮住落点；顺带把 _currentIsland 立刻定到
        // 小岛静止尺寸，后面所有落点计算都用它（拖拽全程不再变）。
        if (_expanded) OnHoverExit();
        _hover = false;
        _hoverGuard.Stop();
        _hoverIntent.Stop();

        // 抓住指针：不捕获的话，窗口移动稍有滞后光标就滑出岛体形状，移动消息直接断掉，
        // 表现就是「拖动延迟极高 / 拖一会就不动了」。
        try
        {
            if (_dragPointer != null) IslandRoot.CapturePointer(_dragPointer);
        }
        catch
        {
            // 捕获失败（指针已失效等）不影响拖动本身：仍按指针移动事件走
        }

        _log.Debug("开始拖拽岛体。");
    }

    /// <summary>按光标位置移动窗口（保持按下时的抓取偏移，窗口不会在指针下跳一下）。</summary>
    private void MoveWithCursor(Win32.POINT cursor)
    {
        var body = DragBodySize;
        double s = Scale;

        // 目标：岛体左上角的屏幕坐标
        int islandLeft = cursor.X - _dragGrab.X + (int)Math.Round(IslandLeftInWindow(s, body.Width));
        int islandTop = cursor.Y - _dragGrab.Y + (int)Math.Round(IslandTopInWindow(_bottomAnchored, s, body.Height));

        // 夹在「光标所在屏」外框内：自动模式下光标跨屏就跟着换屏，指定了显示器就只在那一块里动。
        var display = DragTargetDisplay(cursor);
        var outer = OuterOf(display);
        int islandW = (int)Math.Round(body.Width * s);
        int islandH = (int)Math.Round(body.Height * s);
        islandLeft = Math.Clamp(islandLeft, outer.Left, Math.Max(outer.Left, outer.Right - islandW));
        islandTop = Math.Clamp(islandTop, outer.Top, Math.Max(outer.Top, outer.Bottom - islandH));

        // 窗口原点 = 岛体左上角 − 岛体在画布里的位置。窗口尺寸不动，所以形状（客户区坐标）
        // 也不用跟着改 —— 拖拽期间每帧 SetWindowRgn 只会白白拖慢移动。
        AppWindow.Move(new Windows.Graphics.PointInt32(
            islandLeft - (int)Math.Round(IslandLeftInWindow(s, body.Width)),
            islandTop - (int)Math.Round(IslandTopInWindow(_bottomAnchored, s, body.Height))));
    }

    /// <summary>拖动时岛该被夹在哪块屏：自动模式 = 光标所在屏，指定了显示器 = 那一块。</summary>
    private MonitorInfo DragTargetDisplay(Win32.POINT cursor)
    {
        string? setting = _settings.Get<string?>(DisplayKey, null);
        bool auto = string.IsNullOrWhiteSpace(setting)
                    || string.Equals(setting, DisplayResolver.DisplayAuto, StringComparison.OrdinalIgnoreCase);
        if (auto)
        {
            var at = DisplayResolver.MonitorOf(new Win32.RECT
            {
                Left = cursor.X, Top = cursor.Y, Right = cursor.X + 1, Bottom = cursor.Y + 1,
            });
            if (at is { } monitor) return monitor;
        }

        return ResolveDisplay();
    }

    /// <summary>
    /// 松手：真正拖过才落盘（写 island.dragX / island.dragY / island.dragDisplay），返回是否真的拖动过。
    /// 没移动则保持原样 —— 调用方据此把中键单击仍当成「关消息」。
    /// </summary>
    private bool EndDrag(Win32.POINT cursor)
    {
        if (!_dragArmed) return false;

        _dragArmed = false;
        if (!_dragging)
        {
            ReleaseDragPointer();
            return false;
        }

        // 最后再对一次位：松手点在 PointerReleased 里的坐标可能比最后一次 PointerMoved 更准
        MoveWithCursor(cursor);
        _dragging = false;
        ReleaseDragPointer();

        // 与拖拽全程同一套几何（目标尺寸）反推岛体左上角。用 ActualHeight 的话，
        // 收起动画还没跑完就会按中间值落盘，松手瞬间岛跳一下。
        var body = DragBodySize;
        double s = Scale;
        var origin = ScreenOrigin;
        int islandLeft = origin.X + (int)Math.Round(IslandLeftInWindow(s, body.Width));
        int islandTop = origin.Y + (int)Math.Round(IslandTopInWindow(_bottomAnchored, s, body.Height));
        var display = DragTargetDisplay(cursor);

        WriteDragPlacement(islandLeft, islandTop, display.Key);
        _log.Debug($"岛体已拖到 ({islandLeft}, {islandTop})（{display.Key}），位置已保存。");

        ApplyDeferredRefresh();
        return true;
    }

    /// <summary>
    /// 落盘手动落点。三个键一起写、写完只落一次位：
    /// 逐个写会让设置监听按「半套坐标」重排窗口，岛在松手时连跳两下（issue #15 的抽搐之一）。
    /// </summary>
    private void WriteDragPlacement(int islandLeft, int islandTop, string displayKey)
    {
        _writingDragPlacement = true;
        try
        {
            _settings.Set(DragXKey, (double)islandLeft);
            _settings.Set(DragYKey, (double)islandTop);
            if (!string.IsNullOrEmpty(displayKey)) _settings.Set(DragDisplayKey, displayKey);
            else if (_settings is SettingsService service) service.Remove(DragDisplayKey);
        }
        finally
        {
            _writingDragPlacement = false;
        }

        // 手动落点优先于对齐方式，但窗口尺寸/形状由 ApplyCanvasBounds 统一重算
        ApplyCanvasBounds();
    }

    private bool _writingDragPlacement;

    private void ReleaseDragPointer()
    {
        _endingDrag = true;
        try
        {
            if (_dragPointer != null) IslandRoot.ReleasePointerCapture(_dragPointer);
            _dragPointer = null;
        }
        catch
        {
            // 指针已经失效：没什么可释放的
        }
        finally
        {
            _endingDrag = false;
        }
    }

    /// <summary>取消拖拽（指针捕获丢失、岛被隐藏等）：不落盘。</summary>
    private void CancelDrag()
    {
        if (_endingDrag) return;      // 我们自己收尾释放的捕获，不是用户取消
        _dragArmed = false;
        _dragging = false;
        _dragPointer = null;
        ApplyDeferredRefresh();
    }

    /// <summary>
    /// 拖拽期间到达的设置刷新先记账，松手后再补一次 —— 中途重排窗口会和光标抢位置，
    /// 表现就是岛在拖动中上下抽。
    /// </summary>
    internal void DeferRefreshWhileDragging() => _deferredRefresh = true;

    private void ApplyDeferredRefresh()
    {
        if (!_deferredRefresh || IsDragging) return;
        _deferredRefresh = false;
        RefreshFromSettings();
    }

    /// <summary>
    /// 读取拖拽落点并把窗口摆过去。返回 false = 没有手动落点（或落点不在当前显示/已在屏幕外），
    /// 调用方回退到按对齐方式自动落位。
    /// </summary>
    private bool TryDragPlacement(int w, int h, MonitorInfo display,
        Win32.RECT strip, double s, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (_settings.Get<double?>(DragXKey, null) is not { } savedX) return false;
        if (_settings.Get<double?>(DragYKey, null) is not { } savedY) return false;

        // 落点属于另一块屏（岛被拖到副屏、之后鼠标又回到这块）：不套用，交回自动落位。
        // 以前这里按「当前屏的外框 + 保存的相对偏移」换算，跨屏时必然算到屏幕外再被拒。
        string? savedDisplay = _settings.Get<string?>(DragDisplayKey, null);
        if (!string.IsNullOrEmpty(savedDisplay)
            && !string.Equals(savedDisplay, display.Key, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var body = DragBodySize;
        int islandLeft = (int)Math.Round(savedX);
        int islandTop = (int)Math.Round(savedY);
        int islandW = (int)Math.Round(body.Width * s);
        int islandH = (int)Math.Round(body.Height * s);

        // 显示器换了分辨率/排列以后旧落点可能已经在屏幕外：视为无效，回到自动落位
        var outer = OuterOf(display);
        if (islandLeft + islandW <= outer.Left + 8 || islandLeft >= outer.Right - 8) return false;
        if (islandTop + islandH <= outer.Top + 8 || islandTop >= outer.Bottom - 8) return false;

        x = islandLeft - (int)Math.Round(IslandLeftInWindow(s, body.Width));
        y = islandTop - (int)Math.Round(IslandTopInWindow(_bottomAnchored, s, body.Height));

        // 拖拽落点无视自动对齐；但底部模式下仍然不能跑到任务栏之外
        if (_bottomAnchored && y + h < strip.Top) y = strip.Top;
        _ = w;
        return true;
    }

    /// <summary>
    /// 清掉手动落点（设置页「恢复自动对齐」，或切换位置/对齐/偏移/显示器时调用），
    /// 之后岛体回到按 <c>island.horizontal</c> 与偏移自动落位。
    /// </summary>
    private void ClearDragPlacement()
    {
        // SettingsService 有 Remove，但 ISettingsStore 没有；这里持有的是具体类型，直接删键更干净
        if (_settings is SettingsService service)
        {
            service.Remove(DragXKey);
            service.Remove(DragYKey);
            service.Remove(DragDisplayKey);
            return;
        }

        _settings.Set<double?>(DragXKey, null);
        _settings.Set<double?>(DragYKey, null);
        _settings.Set<string?>(DragDisplayKey, null);
    }

    /// <summary>当前是否有手动落点（设置页据此显示「恢复自动对齐」）。</summary>
    internal bool HasManualPlacement => _settings.Get<double?>(DragXKey, null) is not null;

    // ---- 回归测试入口（只给 --reliability-tests 用，生产路径不读） ----

    /// <summary>按一次「拖到这里松手」落盘，走的是与真实拖拽完全相同的写键 + 落位路径。</summary>
    internal void SetDragPlacementForTest(int islandLeft, int islandTop, string displayKey)
        => WriteDragPlacement(islandLeft, islandTop, displayKey);

    #endregion
}
