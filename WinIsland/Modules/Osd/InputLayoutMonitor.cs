using System.Runtime.InteropServices;

namespace WinIsland.Modules.Osd;

/// <summary>一次输入法读数：<c>true</c> = 中文（本地语言）模式，<c>false</c> = 英文模式。</summary>
internal readonly record struct InputModeReading(bool Chinese);

/// <summary>
/// 输入法中 / 英状态监听。
///
/// 两条读法，优先第一条：
/// 1. **打字窗口的 IME 转换模式**（<c>ImmGetConversionStatus</c> 的 <c>IME_CMODE_NATIVE</c>）——
///    微软拼音、搜狗这类按 Shift 切中英时键盘布局（HKL）根本不变，只有转换模式变；
///    只看 HKL 会漏掉最常见的切换方式。
/// 2. IME 读不到时（游戏、没有输入法的窗口）退回键盘布局的语言 id。
///
/// 只报告「同一个前台窗口内的状态翻转」：从中文输入的应用切到纯英文应用不算切换，
/// 否则每切一次窗口岛都会弹一条，比不提示还烦。
/// 日文 / 韩文布局不在本功能范围内，直接返回空读数（它们的 NATIVE 语义不同，
/// 套用「中文」会把话说错）。
/// </summary>
internal sealed class InputLayoutMonitor
{
    private const int ImeCmodeNative = 0x0001;

    /// <summary>中文（简体 / 繁体 / 新加坡 / 香港 / 澳门）的 LangID。</summary>
    private static readonly int[] ChineseLangIds = { 0x0804, 0x0404, 0x0C04, 0x1004, 0x1404 };

    private const int LangJapanese = 0x0411;
    private const int LangKorean = 0x0412;

    private readonly uint _ownProcessId = (uint)Environment.ProcessId;

    private IntPtr _lastWindow;
    private uint _lastThread;
    private bool? _last;

    /// <summary>轮询一拍；返回 null 表示没变化（或当前窗口不该弹提示）。</summary>
    public InputModeReading? Poll()
    {
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero) return null;

        uint thread = GetWindowThreadProcessId(window, out uint processId);
        if (thread == 0) return null;

        if (processId == _ownProcessId)
        {
            // 岛自己（设置窗口 / 输入会话）不是"用户正在打字的地方"：静默换基准
            Remember(window, thread, null);
            return null;
        }

        bool? chinese = ReadMode(window, thread);
        if (chinese is null)
        {
            // 不是中英文场景：别把上一次的基准留到下一个窗口去比
            Remember(IntPtr.Zero, 0, null);
            return null;
        }

        if (window != _lastWindow || thread != _lastThread)
        {
            // 换了一个前台窗口：只更新基准，不为"从别的应用切过来"弹提示
            Remember(window, thread, chinese);
            return null;
        }

        if (_last == chinese) return null;

        _last = chinese;
        return new InputModeReading(chinese.Value);
    }

    private void Remember(IntPtr window, uint thread, bool? mode)
    {
        _lastWindow = window;
        _lastThread = thread;
        _last = mode;
    }

    private static bool? ReadMode(IntPtr window, uint thread)
    {
        IntPtr layout = GetKeyboardLayout(thread);
        int lang = (int)((long)layout & 0xFFFF);

        if (lang == LangJapanese || lang == LangKorean) return null;

        bool chineseLayout = Array.IndexOf(ChineseLangIds, lang) >= 0;

        // 中文布局才有"中 / 英"这回事：转换模式比 HKL 准（Shift 切换不改 HKL）
        if (chineseLayout && TryReadImeState(window, thread, out bool native)) return native;

        return chineseLayout;
    }

    /// <summary>读指定线程里焦点窗口的 IME 转换模式；读不到（无 IME / 跨进程失败）返回 false。</summary>
    private static bool TryReadImeState(IntPtr window, uint thread, out bool native)
    {
        native = false;

        var info = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
        IntPtr focus = GetGUIThreadInfo(thread, ref info) && info.hwndFocus != IntPtr.Zero
            ? info.hwndFocus
            : window;

        IntPtr context = ImmGetContext(focus);
        if (context == IntPtr.Zero) return false;

        try
        {
            if (!ImmGetConversionStatus(context, out int conversion, out _)) return false;
            native = (conversion & ImeCmodeNative) != 0;
            return true;
        }
        finally
        {
            ImmReleaseContext(focus, context);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public Rect rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo info);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetConversionStatus(IntPtr himc, out int conversion, out int sentence);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr himc);
}
