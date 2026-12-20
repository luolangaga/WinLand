using System.Globalization;
using System.Management;
using WinIsland.Core;

namespace WinIsland.Modules.Osd;

/// <summary>
/// 内置屏幕亮度监听（<c>root\wmi</c> 的 <c>WmiMonitorBrightness</c> / <c>WmiMonitorBrightnessEvent</c>）。
///
/// 首选 WMI 事件：亮度键、设置页滑块、电源计划改亮度都会发 <c>WmiMonitorBrightnessEvent</c>，
/// 不轮询就没有额外开销。事件订阅失败（精简系统 / 驱动没注册事件类）时退到 2 秒一次的轻量轮询，
/// 至少还能跟到变化。桌面外接显示器通常没有这套 WMI 类，<see cref="Available"/> 保持 false。
/// </summary>
internal sealed class BrightnessMonitor : IDisposable
{
    private const int FallbackPollMs = 2000;

    private readonly IPluginLogger _log;

    private ManagementEventWatcher? _watcher;
    private CancellationTokenSource? _fallback;
    private volatile bool _available;
    private volatile int _last = -1;
    private volatile string _status = "未启动";

    public BrightnessMonitor(IPluginLogger log) => _log = log;

    public event Action<int>? Changed;

    public bool Available => _available;

    public string Status => _status;

    public void Start()
    {
        // WMI 查询本身就要几十到上百毫秒：放后台，别让插件初始化（以及岛的首帧）等它。
        _ = Task.Run(StartCore);
    }

    public void Dispose()
    {
        _fallback?.Cancel();

        if (_watcher != null)
        {
            try
            {
                _watcher.EventArrived -= OnEventArrived;
                _watcher.Stop();
                _watcher.Dispose();
            }
            catch
            {
            }

            _watcher = null;
        }

        _available = false;
    }

    private void StartCore()
    {
        int? initial;
        try
        {
            initial = ReadCurrent();
        }
        catch (Exception ex)
        {
            _status = $"读取失败：{ex.Message}";
            _log.Warn($"亮度监控不可用：{ex.Message}");
            return;
        }

        if (initial is null)
        {
            _status = "本机没有可调亮度的内置屏幕";
            _log.Info("亮度监控：未找到 WmiMonitorBrightness（桌面 / 外接显示器通常没有这条 WMI 类）。");
            return;
        }

        _last = initial.Value;
        _available = true;

        try
        {
            var watcher = new ManagementEventWatcher(
                new ManagementScope(@"root\wmi"),
                new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent"));
            watcher.EventArrived += OnEventArrived;
            watcher.Start();
            _watcher = watcher;
            _status = "正在监听亮度变化";
        }
        catch (Exception ex)
        {
            _status = $"事件订阅失败，已改为轮询：{ex.Message}";
            _log.Warn($"亮度事件订阅失败，改为轮询：{ex.Message}");
            StartFallbackPolling();
        }
    }

    private void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            var ev = e.NewEvent;
            if (ev["Active"] is bool active && !active) return;

            object? raw = ev["Brightness"];
            if (raw == null) return;

            Publish(Convert.ToInt32(raw, CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            _log.Debug($"亮度事件解析失败：{ex.Message}");
        }
    }

    private void StartFallbackPolling()
    {
        var cts = new CancellationTokenSource();
        _fallback = cts;

        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(FallbackPollMs, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    if (ReadCurrent() is { } current) Publish(current);
                }
                catch
                {
                }
            }
        });
    }

    private void Publish(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (percent == _last) return;
        _last = percent;

        try
        {
            Changed?.Invoke(percent);
        }
        catch (Exception ex)
        {
            // 订阅方（插件）已经做了 UI 编组与守卫，这里只是最后一道保险
            _log.Debug($"亮度变化回调失败：{ex.Message}");
        }
    }

    private static int? ReadCurrent()
    {
        using var searcher = new ManagementObjectSearcher(
            @"root\wmi", "SELECT CurrentBrightness, Active FROM WmiMonitorBrightness");

        int? fallback = null;
        foreach (ManagementBaseObject item in searcher.Get())
        {
            using (item)
            {
                object? raw = item["CurrentBrightness"];
                if (raw == null) continue;

                int value = Convert.ToInt32(raw, CultureInfo.InvariantCulture);
                bool active = item["Active"] is bool flag && flag;

                if (active) return value;
                fallback ??= value;
            }
        }

        return fallback;
    }
}
