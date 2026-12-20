using System.Runtime.InteropServices;
using System.Text;
using WinIsland.Core;

namespace WinIsland.Modules.Osd;

/// <summary>一次电源计划读数。</summary>
internal readonly record struct PowerPlanReading(string Name, Guid Scheme);

/// <summary>
/// 当前电源计划监听（<c>powrprof</c> 的 <c>PowerGetActiveScheme</c>）。
///
/// 没有订阅 <c>RegisterPowerSettingNotification</c>：那条路要一个真实 HWND 收 <c>WM_POWERBROADCAST</c>，
/// 而切换计划在桌面上本来就是一秒级的手动操作，两秒一次的注册表级读数足够，
/// 也省得给岛再挂一个隐藏窗口。名称用 <c>PowerReadFriendlyName</c> 读，所以自定义计划也能显示对。
/// 第一拍只取基准、不返回读数 —— 启动时不该平白弹一条"电源计划：平衡"。
/// </summary>
internal sealed class PowerPlanMonitor
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    private readonly IPluginLogger _log;

    private Guid _last;
    private bool _hasSnapshot;
    private bool _unavailableLogged;

    public PowerPlanMonitor(IPluginLogger log) => _log = log;

    /// <summary>最近一次读到的计划（预览 / 状态文案用；可能为 null）。</summary>
    public PowerPlanReading? Current { get; private set; }

    /// <summary>轮询一拍；返回 null 表示没变化（第一拍也只建基准）。</summary>
    public PowerPlanReading? Poll()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr pointer) != 0 || pointer == IntPtr.Zero)
        {
            LogUnavailable();
            return null;
        }

        Guid scheme;
        try
        {
            scheme = Marshal.PtrToStructure<Guid>(pointer);
        }
        finally
        {
            LocalFree(pointer);
        }

        var reading = new PowerPlanReading(ReadName(scheme), scheme);
        Current = reading;

        if (!_hasSnapshot)
        {
            _hasSnapshot = true;
            _last = scheme;
            return null;
        }

        if (scheme == _last) return null;

        _last = scheme;
        return reading;
    }

    private string ReadName(Guid scheme)
    {
        uint size = 0;
        // 第一次只问需要多大：返回 ERROR_MORE_DATA，大小写进 size
        PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, null, ref size);
        if (size == 0) return FallbackName(scheme);

        var buffer = new byte[size];
        if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0)
            return FallbackName(scheme);

        string name = Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(size, (uint)buffer.Length)).TrimEnd('\0').Trim();
        return string.IsNullOrEmpty(name) ? FallbackName(scheme) : name;
    }

    private static string FallbackName(Guid scheme)
    {
        if (scheme == HighPerformance) return "高性能";
        if (scheme == PowerSaver) return "节能";
        if (scheme == Balanced) return "平衡";
        return "电源计划";
    }

    private void LogUnavailable()
    {
        if (_unavailableLogged) return;
        _unavailableLogged = true;
        _log.Warn("电源计划监控不可用：PowerGetActiveScheme 读取失败。");
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupGuid,
        IntPtr powerSettingGuid,
        byte[]? buffer,
        ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
