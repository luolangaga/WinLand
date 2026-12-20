using System.Diagnostics;
using System.Runtime.InteropServices;
using WinIsland.Core;

namespace WinIsland.Modules.Osd;

/// <summary>谁在占用麦克风：<c>InUse</c> 为假时其余字段无意义。</summary>
internal readonly record struct MicSnapshot(bool InUse, string? AppName, int ProcessId);

/// <summary>
/// 麦克风占用监听：枚举**默认录音设备**上的 Core Audio 会话，只看状态为 Active 的那些。
///
/// 为什么走会话而不是「隐私开关」：<c>AppCapabilityAccess</c> 那套要包标识，
/// 而录音端点的会话枚举在 unpackaged 进程里就能用，而且直接给出进程 id，
/// 想点卡片跳回占用它的应用时不用再猜。
///
/// 三个不能省的判定：
/// 1. **系统提示音不算**（<c>IsSystemSoundsSession</c>），否则放个提示音就报"有人在用麦克风"。
/// 2. 会话状态必须是 Active —— Inactive/Expired 是"曾经用过"，不代表此刻在采。
/// 3. 多个应用同时占用时保留上一次报的那个（只要它还活着），否则枚举顺序一变，
///    岛上的应用名就会在两三个进程之间来回跳。
/// </summary>
internal sealed class MicrophoneMonitor : IDisposable
{
    private const int ECapture = 1;      // EDataFlow.eCapture
    private const int ERoleConsole = 0;  // ERole.eConsole
    private const int ClsctxAll = 0x17;
    private const int AudioSessionStateActive = 1;
    private const int DeviceRecheckPolls = 12;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private readonly IPluginLogger _log;
    private readonly Dictionary<int, string> _names = new();

    private IMMDeviceEnumerator? _enumerator;
    private IAudioSessionManager2? _manager;
    private string? _deviceId;
    private int _polls;
    private bool _hasSnapshot;
    private bool _baselineOnly;
    private bool _lastInUse;
    private string? _lastApp;
    private int _lastPid;
    private bool _unavailableLogged;

    public MicrophoneMonitor(IPluginLogger log) => _log = log;

    public bool InUse => _lastInUse;
    public string? AppName => _lastApp;
    public int ProcessId => _lastPid;

    /// <summary>轮询一拍；返回 true 表示「是否有人用 / 是谁在用」变了。</summary>
    public bool Poll()
    {
        if (Read() is not { } current) return false;

        if (_baselineOnly)
        {
            // 刚拿到（或换过）设备：这一拍只建基准，不当作变化——
            // 否则每次启动岛都会平白弹一条"麦克风已释放"。
            _baselineOnly = false;
            _lastInUse = current.InUse;
            _lastApp = current.AppName;
            _lastPid = current.ProcessId;
            _hasSnapshot = true;
            return false;
        }

        if (_hasSnapshot && current.InUse == _lastInUse && current.ProcessId == _lastPid)
        {
            return false;
        }

        _lastInUse = current.InUse;
        _lastApp = current.AppName;
        _lastPid = current.ProcessId;
        _hasSnapshot = true;
        return true;
    }

    public void Dispose()
    {
        ReleaseCom(_manager);
        _manager = null;
        ReleaseCom(_enumerator);
        _enumerator = null;
        _deviceId = null;
        _hasSnapshot = false;
    }

    private MicSnapshot? Read()
    {
        if (!EnsureManager()) return null;

        IntPtr pointer = IntPtr.Zero;
        if (_manager!.GetSessionEnumerator(out pointer) != 0 || pointer == IntPtr.Zero) return null;

        IAudioSessionEnumerator? sessions = null;
        var active = new List<MicSnapshot>();

        try
        {
            sessions = Marshal.GetObjectForIUnknown(pointer) as IAudioSessionEnumerator;
            if (sessions == null || sessions.GetCount(out int count) != 0) return null;

            for (int i = 0; i < count; i++)
            {
                IntPtr session = IntPtr.Zero;
                if (sessions.GetSession(i, out session) != 0 || session == IntPtr.Zero) continue;

                object? raw = null;
                try
                {
                    raw = Marshal.GetObjectForIUnknown(session);
                    if (raw is not IAudioSessionControl2 control) continue;

                    if (control.GetState(out int state) != 0 || state != AudioSessionStateActive) continue;
                    if (control.IsSystemSoundsSession() == 0) continue;
                    if (control.GetProcessId(out uint pid) != 0) continue;
                    if (pid == 0 || pid == 4 || (int)pid == Environment.ProcessId) continue;

                    active.Add(new MicSnapshot(true, ResolveName((int)pid), (int)pid));
                }
                catch (Exception ex)
                {
                    _log.Debug($"读取麦克风会话失败：{ex.Message}");
                }
                finally
                {
                    ReleaseCom(raw);
                    Marshal.Release(session);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"枚举麦克风会话失败：{ex.Message}");
            return null;
        }
        finally
        {
            ReleaseCom(sessions);
            Marshal.Release(pointer);
        }

        if (active.Count == 0) return new MicSnapshot(false, null, 0);

        // 上一次报的那个还活着就继续报它：多应用同时占用时名字不会来回跳
        if (_lastPid != 0)
        {
            foreach (var item in active)
            {
                if (item.ProcessId == _lastPid) return item;
            }
        }

        return active[0];
    }

    private bool EnsureManager()
    {
        if (_enumerator == null && !CreateEnumerator()) return false;

        if (_manager != null && ++_polls % DeviceRecheckPolls != 0) return true;

        RefreshEndpoint();
        return _manager != null;
    }

    private bool CreateEnumerator()
    {
        try
        {
            var clsid = ClsidMMDeviceEnumerator;
            var iid = IidMMDeviceEnumerator;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxAll, ref iid, out IntPtr pointer);
            if (hr != 0 || pointer == IntPtr.Zero)
            {
                LogUnavailable($"CoCreateInstance(MMDeviceEnumerator) 失败 hr=0x{hr:X8}");
                return false;
            }

            IMMDeviceEnumerator? enumerator = null;
            try
            {
                enumerator = Marshal.GetObjectForIUnknown(pointer) as IMMDeviceEnumerator;
            }
            finally
            {
                Marshal.Release(pointer);
            }

            if (enumerator == null)
            {
                LogUnavailable("MMDeviceEnumerator QI 失败");
                return false;
            }

            _enumerator = enumerator;
            return true;
        }
        catch (Exception ex)
        {
            LogUnavailable($"创建音频设备枚举器失败：{ex.Message}");
            return false;
        }
    }

    private void RefreshEndpoint()
    {
        if (_enumerator == null) return;

        int hr = _enumerator.GetDefaultAudioEndpoint(ECapture, ERoleConsole, out IntPtr pointer);
        if (hr != 0 || pointer == IntPtr.Zero)
        {
            DropManager();
            return;
        }

        IMMDevice? device = null;
        string? id = null;
        try
        {
            device = Marshal.GetObjectForIUnknown(pointer) as IMMDevice;
        }
        finally
        {
            Marshal.Release(pointer);
        }

        if (device == null)
        {
            DropManager();
            return;
        }

        try
        {
            if (device.GetId(out IntPtr idPointer) == 0 && idPointer != IntPtr.Zero)
            {
                try
                {
                    id = Marshal.PtrToStringUni(idPointer);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(idPointer);
                }
            }
        }
        catch
        {
            // 拿不到 id 就当还是同一个设备
        }

        if (_manager != null)
        {
            bool same = id == null || (_deviceId != null && string.Equals(id, _deviceId, StringComparison.Ordinal));
            if (same)
            {
                ReleaseCom(device);
                return;
            }
        }

        var iid = IidAudioSessionManager2;
        int hrActivate = device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out IntPtr managerPointer);
        ReleaseCom(device);
        if (hrActivate != 0 || managerPointer == IntPtr.Zero) return;

        IAudioSessionManager2? manager = null;
        try
        {
            manager = Marshal.GetObjectForIUnknown(managerPointer) as IAudioSessionManager2;
        }
        finally
        {
            Marshal.Release(managerPointer);
        }

        if (manager == null) return;

        ReleaseCom(_manager);
        _manager = manager;
        _deviceId = id;

        // 换了录音设备：新设备上的会话跟老设备没关系，下一拍只建基准
        _names.Clear();
        _baselineOnly = true;
    }

    private void DropManager()
    {
        ReleaseCom(_manager);
        _manager = null;
        _deviceId = null;
        _baselineOnly = true;
    }

    /// <summary>进程 id → 展示名。缓存住，别每秒都开一次进程句柄。</summary>
    private string ResolveName(int pid)
    {
        if (_names.TryGetValue(pid, out var cached)) return cached;

        string name;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;

            // UWP 应用的音频会话常常挂在 ApplicationFrameHost 上：退回窗口标题，
            // 至少能显示"录音机"而不是一个谁也不认识的宿主进程名。
            if (string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                string title = process.MainWindowTitle;
                if (!string.IsNullOrWhiteSpace(title)) name = title.Trim();
            }
        }
        catch
        {
            name = "未知应用";
        }

        if (string.IsNullOrWhiteSpace(name)) name = "未知应用";
        if (name.Length > 24) name = name[..24];

        _names[pid] = name;
        return name;
    }

    private void LogUnavailable(string message)
    {
        if (_unavailableLogged) return;
        _unavailableLogged = true;
        _log.Warn($"麦克风占用监控不可用：{message}");
    }

    private static void ReleaseCom(object? value)
    {
        if (value is null) return;
        try
        {
            if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        catch
        {
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int clsctx, ref Guid iid, out IntPtr ppv);
}

#region Core Audio 会话 interop（全部 PreserveSig + 按 vtable 顺序声明）

/// <summary>
/// <c>IAudioSessionManager2</c>：前两个方法是基接口 <c>IAudioSessionManager</c> 的，
/// vtable 顺序不能省略，否则 <c>GetSessionEnumerator</c> 会打到一个不存在的位置上。
/// </summary>
[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);
    [PreserveSig] int GetSessionEnumerator(out IntPtr sessionEnum);
    [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int RegisterDuckNotification(IntPtr sessionId, IntPtr duckNotification);
    [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int sessionCount);
    [PreserveSig] int GetSession(int sessionIndex, out IntPtr sessionControl);
}

[ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out IntPtr name);
    [PreserveSig] int SetDisplayName(IntPtr value, IntPtr eventContext);
    [PreserveSig] int GetIconPath(out IntPtr path);
    [PreserveSig] int SetIconPath(IntPtr value, IntPtr eventContext);
    [PreserveSig] int GetGroupingParam(out Guid groupingParam);
    [PreserveSig] int SetGroupingParam(ref Guid grouping, IntPtr eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    [PreserveSig] int GetSessionIdentifier(out IntPtr retVal);
    [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr retVal);
    [PreserveSig] int GetProcessId(out uint retVal);
    [PreserveSig] int IsSystemSoundsSession();
    [PreserveSig] int SetDuckingPreference(int optOut);
}

#endregion
