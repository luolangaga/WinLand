using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WinIsland.Core;

/// <summary>
/// 自带「排开任务栏图标」能力：把一个原生 helper DLL（WinIslandSlot.dll）注入
/// explorer.exe，经 XAML Diagnostics 给任务栏框架加水平边距、给背景矩形补负边距，
/// 从而在任务栏里留出岛体专属插槽（图标让位、背景保持满宽）。不依赖 Windhawk。
/// 机制参考 TranslucentTB/ExplorerTAP 的注入向量与 TAI 的布局思路。
/// </summary>
public sealed class TaskbarSlotService : IDisposable
{
    private const int WH_CALLWNDPROC = 4;

    private readonly SettingsService _settings;
    private readonly Action<string>? _log;
    private Timer? _timer;
    private int _lastExplorerPid;
    private volatile bool _injecting;
    private string _lastConfig = "";
    private bool _disposed;

    public TaskbarSlotService(SettingsService settings, Action<string>? log = null)
    {
        _settings = settings;
        _log = log;
    }

    public bool Enabled => _settings.Get("island.taskbarSlot", false);

    public void Start()
    {
        WriteConfig();
        _settings.Changed += OnSettingChanged;
        _timer = new Timer(_ => Tick(), null, 800, 2000);
    }

    private void OnSettingChanged(string key)
    {
        if (key.StartsWith("island.taskbarSlot", StringComparison.Ordinal))
        {
            WriteConfig();
        }
    }

    private string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinIsland", "taskbar-slot.ini");

    private void WriteConfig()
    {
        int width = Math.Clamp(_settings.Get("island.taskbarSlotWidth", 190), 0, 800);
        string side = _settings.Get("island.taskbarSlotSide", "left") == "right" ? "right" : "left";
        string text = $"enabled={(Enabled ? 1 : 0)}\nwidth={width}\nside={side}\n";
        if (text == _lastConfig) return;
        _lastConfig = text;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, text);
        }
        catch (Exception e) { _log?.Invoke($"写插槽配置失败：{e.Message}"); }
    }

    private void Tick()
    {
        if (_disposed || !Enabled) return;
        IntPtr hwnd = FindWindowW("Shell_TrayWnd", null);
        if (hwnd == IntPtr.Zero) return;
        uint tid = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return;
        // explorer 重启（pid 变化）后重新注入；首次 likewise。
        if (pid != _lastExplorerPid && !_injecting)
        {
            _lastExplorerPid = (int)pid;
            Inject(hwnd, tid);
        }
    }

    private void Inject(IntPtr hwnd, uint tid)
    {
        _injecting = true;
        _ = Task.Run(() =>
        {
            try
            {
                string dll = Path.Combine(AppContext.BaseDirectory, "WinIslandSlot.dll");
                if (!File.Exists(dll)) { _log?.Invoke("缺少 WinIslandSlot.dll，无法排开任务栏"); return; }
                IntPtr mod = LoadLibraryW(dll);
                if (mod == IntPtr.Zero) return;
                IntPtr fn = GetProcAddress(mod, "WinIslandHookProc");
                if (fn == IntPtr.Zero) { FreeLibrary(mod); return; }
                IntPtr hook = SetWindowsHookExW(WH_CALLWNDPROC, fn, mod, tid);
                if (hook == IntPtr.Zero) { FreeLibrary(mod); return; }
                SendNotifyMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(1500);
                UnhookWindowsHookEx(hook);
                FreeLibrary(mod);
                _log?.Invoke("已注入任务栏插槽 helper（explorer  pid 见日志）");
            }
            catch (Exception e) { _log?.Invoke($"注入插槽 helper 失败：{e.Message}"); }
            finally { _injecting = false; }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        _settings.Changed -= OnSettingChanged;
        // 退出时还原任务栏（helper 的刷新定时器读到 enabled=0 会清掉边距）。
        try { File.WriteAllText(ConfigPath, "enabled=0\nwidth=0\nside=left\n"); } catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string cls, string? title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr mod, string name);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr mod);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookExW(int idHook, IntPtr fn, IntPtr mod, uint tid);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool SendNotifyMessageW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
}