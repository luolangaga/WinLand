using System.Runtime.InteropServices;
using WinIsland.Core;

namespace WinIsland.Modules.Osd;

/// <summary>一次音量读数：电平 0..1 与静音状态。</summary>
internal readonly record struct VolumeReading(double Level, bool Muted);

/// <summary>
/// 默认播放设备的音量 / 静音监听（Core Audio 的 <c>IAudioEndpointVolume</c>）。
///
/// 没有用 <c>RegisterControlChangeNotify</c>：回调来自 COM 自己的线程，还要跨公寓编组；
/// 岛本身已经有一个 120ms 的看门狗，这里搭同一档的 DispatcherQueueTimer 轮询，
/// 一次读取只有两个轻量 COM 调用，逻辑和生命周期都简单得多。
///
/// 默认设备会变（插耳机 / 切输出）：每 <see cref="EndpointRecheckTicks"/> 拍比对一次设备 id，
/// 变了就重新 Activate，新设备的第一拍只取基准、不弹提示。
/// </summary>
internal sealed class AudioEndpointMonitor : IDisposable
{
    private const int EROpenRender = 0;      // eRender
    private const int ERoleConsole = 0;      // eConsole
    private const int ClsctxAll = 0x17;
    private const int EndpointRecheckTicks = 12; // 120ms × 12 ≈ 1.5s

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private readonly IPluginLogger _log;

    private IMMDeviceEnumerator? _enumerator;
    private IAudioEndpointVolume? _volume;
    private string? _deviceId;
    private float _lastLevel = -1;
    private bool _lastMuted;
    private bool _hasSnapshot;
    private int _ticks;
    private bool _unavailableLogged;

    public AudioEndpointMonitor(IPluginLogger log) => _log = log;

    public bool Available => _volume != null;

    public void Start()
    {
        if (_enumerator == null && !CreateEnumerator()) return;

        RefreshEndpoint(force: true);
        if (_volume == null) LogUnavailable("没有可用的默认播放设备");
    }

    /// <summary>轮询一拍。返回 null 表示没变化（或暂时读不到）；只在电平/静音真的变了时返回读数。</summary>
    public VolumeReading? Poll()
    {
        if (_enumerator == null && !CreateEnumerator()) return null;

        if (_volume == null || ++_ticks % EndpointRecheckTicks == 0)
        {
            RefreshEndpoint(force: _volume == null);
        }

        if (_volume == null) return null;

        int hrLevel = _volume.GetMasterVolumeLevelScalar(out float level);
        int hrMute = _volume.GetMute(out int muted);
        if (hrLevel != 0 || hrMute != 0)
        {
            LogUnavailable($"读取音量失败 hr=0x{hrLevel:X8} / 0x{hrMute:X8}");
            DropEndpoint();
            return null;
        }

        bool isMuted = muted != 0;
        float current = Math.Clamp(level, 0f, 1f);

        if (!_hasSnapshot)
        {
            _lastLevel = current;
            _lastMuted = isMuted;
            _hasSnapshot = true;
            return null;
        }

        if (Math.Abs(current - _lastLevel) < 0.004f && isMuted == _lastMuted) return null;

        _lastLevel = current;
        _lastMuted = isMuted;
        return new VolumeReading(current, isMuted);
    }

    public void Dispose()
    {
        DropEndpoint();
        ReleaseCom(_enumerator);
        _enumerator = null;
    }

    private bool CreateEnumerator()
    {
        try
        {
            var clsid = ClsidMMDeviceEnumerator;
            var iid = IidMMDeviceEnumerator;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxAll, ref iid, out IntPtr pEnum);
            if (hr != 0 || pEnum == IntPtr.Zero)
            {
                LogUnavailable($"CoCreateInstance(MMDeviceEnumerator) 失败 hr=0x{hr:X8}");
                return false;
            }

            IMMDeviceEnumerator? enumerator = null;
            try
            {
                enumerator = Marshal.GetObjectForIUnknown(pEnum) as IMMDeviceEnumerator;
            }
            finally
            {
                Marshal.Release(pEnum);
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

    private void RefreshEndpoint(bool force)
    {
        if (_enumerator == null) return;

        int hr = _enumerator.GetDefaultAudioEndpoint(EROpenRender, ERoleConsole, out IntPtr pDevice);
        if (hr != 0 || pDevice == IntPtr.Zero)
        {
            DropEndpoint();
            return;
        }

        IMMDevice? device = null;
        string? id = null;
        try
        {
            device = Marshal.GetObjectForIUnknown(pDevice) as IMMDevice;
        }
        finally
        {
            Marshal.Release(pDevice);
        }

        if (device == null)
        {
            DropEndpoint();
            return;
        }

        try
        {
            if (device.GetId(out IntPtr pId) == 0 && pId != IntPtr.Zero)
            {
                try
                {
                    id = Marshal.PtrToStringUni(pId);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pId);
                }
            }
        }
        catch
        {
            // 拿不到 id 就当"还是同一个设备"，不为一次查询失败反复重建
        }

        if (!force && _volume != null)
        {
            bool sameDevice = id == null
                || (_deviceId != null && string.Equals(id, _deviceId, StringComparison.Ordinal));
            if (sameDevice)
            {
                ReleaseCom(device);
                return;
            }
        }

        var volumeIid = IidAudioEndpointVolume;
        int hrActivate = device.Activate(ref volumeIid, ClsctxAll, IntPtr.Zero, out IntPtr pVolume);
        ReleaseCom(device);
        if (hrActivate != 0 || pVolume == IntPtr.Zero) return;

        IAudioEndpointVolume? volume = null;
        try
        {
            volume = Marshal.GetObjectForIUnknown(pVolume) as IAudioEndpointVolume;
        }
        finally
        {
            Marshal.Release(pVolume);
        }

        if (volume == null) return;

        ReleaseCom(_volume);
        _volume = volume;
        _deviceId = id;

        // 换设备后的第一拍只取基准：插拔耳机本身不该平白弹一条音量提示。
        _hasSnapshot = false;
    }

    private void DropEndpoint()
    {
        ReleaseCom(_volume);
        _volume = null;
        _deviceId = null;
        _hasSnapshot = false;
    }

    private void LogUnavailable(string message)
    {
        if (_unavailableLogged) return;
        _unavailableLogged = true;
        _log.Warn($"音量监控不可用：{message}");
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

#region Core Audio interop（全部 PreserveSig + 按 vtable 顺序声明）

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr endpoint);
    [PreserveSig] int GetDevice(IntPtr id, out IntPtr device);
    [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int clsctx, IntPtr activationParams, out IntPtr instance);
    [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
    [PreserveSig] int GetId(out IntPtr id);
    [PreserveSig] int GetState(out int state);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
    [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
    [PreserveSig] int GetChannelCount(out uint count);
    [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
    [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
    [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
    [PreserveSig] int SetMute(int muted, ref Guid eventContext);
    [PreserveSig] int GetMute(out int muted);
    [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
    [PreserveSig] int VolumeStepUp(ref Guid eventContext);
    [PreserveSig] int VolumeStepDown(ref Guid eventContext);
    [PreserveSig] int QueryHardwareSupport(out uint mask);
    [PreserveSig] int GetVolumeRange(out float min, out float max, out float increment);
}

#endregion
