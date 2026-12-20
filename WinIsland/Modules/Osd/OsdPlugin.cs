using Windows.UI;
using WinIsland.Core;

namespace WinIsland.Modules.Osd;

/// <summary>
/// 内置「系统提示」插件：把系统的几种瞬时状态变化收进岛体。
///
/// 两条呈现路径：
/// * **HUD**（音量 / 亮度 / 输入法 / 电源计划，以及关掉常驻卡时的麦克风）——
///   岛体短暂展开成一条比紧凑小岛略大的胶囊，浅色填充按进度铺满，停留约 1.6 秒自动收回。
/// * **常驻卡**（麦克风占用）—— 有应用在录音时挂一张活动卡，显示是谁、用了多久，
///   点一下回到那个应用；这是唯一会长期占着岛体的内容，可在设置里关成"只弹提示"。
///
/// 所有来源共用同一条 120ms 节拍：音量每拍读、输入法每两拍、麦克风每八拍、电源计划每十六拍。
/// 一个 timer 比五个 timer 好管，代价只是一点计数取模。
/// </summary>
public sealed class OsdPlugin : IslandPluginBase
{
    private static readonly TimeSpan HudDuration = TimeSpan.FromSeconds(1.6);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(120);

    private const string GlyphVolume = "\uE767";      // Volume
    private const string GlyphMute = "\uE74F";        // Mute
    private const string GlyphBrightness = "\uE706"; // Brightness
    private const string GlyphInputMode = "\uE774";   // Globe
    private const string GlyphMicrophone = "\uE720";  // Microphone
    private const string GlyphPowerPlan = "\uE7E8";   // PowerButton
    private const string GlyphPlugin = "\uE946";      // Info

    private static readonly Color MicRed = Color.FromArgb(255, 0xFF, 0x5A, 0x5A);
    private static readonly Color InputChinese = Color.FromArgb(255, 0x4C, 0x8D, 0xF6);
    private static readonly Color PowerHigh = Color.FromArgb(255, 0xFF, 0x9F, 0x0A);
    private static readonly Color PowerSaver = Color.FromArgb(255, 0x34, 0xC7, 0x59);

    private static readonly Guid SchemeHigh = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid SchemeSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    private AudioEndpointMonitor? _audio;
    private BrightnessMonitor? _brightness;
    private InputLayoutMonitor? _inputMode;
    private MicrophoneMonitor? _microphone;
    private PowerPlanMonitor? _powerPlan;
    private MicrophoneIslandView? _micView;
    private IslandLiveContent? _micContent;
    private IIslandHud? _hud;

    private bool _volumeEnabled = true;
    private bool _brightnessEnabled = true;
    private bool _inputModeEnabled = true;
    private bool _microphoneEnabled = true;
    private bool _micLive = true;
    private bool _powerPlanEnabled = true;

    private int _tick;
    private long? _micSince;
    private TimeSpan _micDuration;

    internal bool HudSupported => _hud != null;

    internal string VolumeStatus => _audio == null
        ? "未启动"
        : _audio.Available ? "已连接默认播放设备" : "不可用（没有默认播放设备）";

    internal string BrightnessStatus => _brightness?.Status ?? "未启动";

    internal string InputModeStatus => !_inputModeEnabled
        ? "已停用"
        : "已启用（跟随前台窗口的输入法状态）";

    internal string MicrophoneStatus => _microphone == null
        ? "未启动"
        : _microphone.InUse ? $"正在被「{_microphone.AppName}」使用" : "当前无人使用";

    internal string PowerPlanStatus => _powerPlan?.Current is { } plan
        ? $"当前：{plan.Name}"
        : "未启动";

    protected override Task OnInitializeAsync()
    {
        _hud = Context as IIslandHud;
        if (_hud == null)
        {
            Log.Warn("宿主没有 HUD 能力（需要 2.7.0），音量 / 亮度等提示不会显示。");
        }

        _volumeEnabled = Settings.Get("volume", true);
        _brightnessEnabled = Settings.Get("brightness", true);
        _inputModeEnabled = Settings.Get("ime", true);
        _microphoneEnabled = Settings.Get("microphone", true);
        _micLive = Settings.Get("micLive", true);
        _powerPlanEnabled = Settings.Get("power", true);

        _audio = new AudioEndpointMonitor(Log);
        _audio.Start();

        _brightness = new BrightnessMonitor(Log);
        _brightness.Changed += OnBrightnessChanged;
        _brightness.Start();

        _inputMode = new InputLayoutMonitor();
        _microphone = new MicrophoneMonitor(Log);
        _powerPlan = new PowerPlanMonitor(Log);

        _micView = new MicrophoneIslandView();
        _micContent = new IslandLiveContent
        {
            // 高于媒体（200）：开会 / 录音正在发生这件事，比"在放什么歌"更该占据小岛
            Priority = 220,
            OwnerLabel = "麦克风",
            OwnerGlyph = GlyphMicrophone,
            OwnerAccent = MicRed,
            MorphView = _micView,
            CompactSize = new Windows.Foundation.Size(230, 40),
            ExpandedSize = new Windows.Foundation.Size(420, 120),
            OnTap = OnMicrophoneTap,
        };

        Context.OnSettingsChanged("volume", () =>
        {
            _volumeEnabled = Settings.Get("volume", true);
            if (!_volumeEnabled) _hud?.Dismiss();
        });
        Context.OnSettingsChanged("brightness", () =>
        {
            _brightnessEnabled = Settings.Get("brightness", true);
            if (!_brightnessEnabled) _hud?.Dismiss();
        });
        Context.OnSettingsChanged("ime", () =>
        {
            _inputModeEnabled = Settings.Get("ime", true);
            if (!_inputModeEnabled) _hud?.Dismiss();
        });
        Context.OnSettingsChanged("power", () =>
        {
            _powerPlanEnabled = Settings.Get("power", true);
            if (!_powerPlanEnabled) _hud?.Dismiss();
        });
        Context.OnSettingsChanged("microphone", () =>
        {
            _microphoneEnabled = Settings.Get("microphone", true);
            if (!_microphoneEnabled) _hud?.Dismiss();
            PollMicrophone();
        });
        Context.OnSettingsChanged("micLive", () =>
        {
            _micLive = Settings.Get("micLive", true);
            PollMicrophone();
        });

        // 和岛自身的看门狗同档：120ms 一拍，节流靠 _tick 取模，一处管住所有来源。
        Context.CreateTimer(PollInterval, true, OnTick);

        Context.Island.AddSettingsPage(new SettingsPageDescriptor(
            "osd", Manifest.Name, GlyphPlugin, () => new OsdSettingsPage(Context, this), 30));

        return Task.CompletedTask;
    }

    protected override Task OnShutdownAsync()
    {
        _hud?.Dismiss();
        SetContent(null);

        _brightness?.Dispose();
        _brightness = null;

        _audio?.Dispose();
        _audio = null;

        _microphone?.Dispose();
        _microphone = null;

        _powerPlan = null;
        _inputMode = null;
        _micView = null;
        _micContent = null;

        return Task.CompletedTask;
    }

    /// <summary>设置页的预览按钮：按真实布局弹一条 60% 的提示。</summary>
    internal void Preview(bool brightness)
    {
        if (_hud == null) return;

        _hud.Show(new IslandHudContent
        {
            Key = brightness ? "brightness" : "volume",
            Glyph = brightness ? GlyphBrightness : GlyphVolume,
            Label = brightness ? "亮度" : "音量",
            Value = 0.6,
            ValueText = "60%",
            Duration = HudDuration,
        });
    }

    internal void PreviewInputMode() => ShowInputModeHud(new InputModeReading(true));

    internal void PreviewPowerPlan()
    {
        if (_powerPlan?.Current is { } plan) ShowPowerPlanHud(plan);
    }

    private void OnTick()
    {
        PollVolume();

        _tick++;
        if (_tick % 2 == 0) PollInputMode();
        if (_tick % 8 == 0) PollMicrophone();
        if (_tick % 16 == 0) PollPowerPlan();
        if (_tick >= 960) _tick = 0;
    }

    private void PollVolume()
    {
        var reading = _audio?.Poll();
        if (reading is not { } volume) return;

        if (!_volumeEnabled || _hud == null) return;

        int percent = (int)Math.Round(volume.Level * 100);

        Log.Debug($"音量变化：{percent}%{(volume.Muted ? "（静音）" : string.Empty)}");

        _hud.Show(new IslandHudContent
        {
            Key = "volume",
            Glyph = volume.Muted ? GlyphMute : GlyphVolume,
            Label = "音量",
            Value = volume.Muted ? 0 : volume.Level,
            ValueText = volume.Muted ? "静音" : $"{percent}%",
            Duration = HudDuration,
        });
    }

    private void OnBrightnessChanged(int percent)
    {
        // WMI 事件在自己的线程上，进 UI 前先编组；RunOnUI 本身带作用域守卫。
        RunOnUI(() =>
        {
            if (!_brightnessEnabled || _hud == null) return;

            Log.Debug($"亮度变化：{percent}%");

            _hud.Show(new IslandHudContent
            {
                Key = "brightness",
                Glyph = GlyphBrightness,
                Label = "亮度",
                Value = percent / 100.0,
                ValueText = $"{percent}%",
                Duration = HudDuration,
            });
        });
    }

    private void PollInputMode()
    {
        if (!_inputModeEnabled) return;

        var reading = _inputMode?.Poll();
        if (reading is not { } mode) return;

        Log.Debug($"输入法切换：{(mode.Chinese ? "中文" : "英文")}");
        ShowInputModeHud(mode);
    }

    private void ShowInputModeHud(InputModeReading reading)
    {
        if (_hud == null) return;

        // 二值状态：填充恒定铺满，用强调色区分"中文"，中性灰就是"英文"
        _hud.Show(new IslandHudContent
        {
            Key = "inputMode",
            Glyph = GlyphInputMode,
            Label = "输入法",
            Value = 1,
            ValueText = reading.Chinese ? "中文" : "英文",
            AccentColor = reading.Chinese ? InputChinese : null,
            Duration = HudDuration,
        });
    }

    private void PollPowerPlan()
    {
        if (!_powerPlanEnabled) return;

        var reading = _powerPlan?.Poll();
        if (reading is not { } plan) return;

        Log.Debug($"电源计划切换：{plan.Name}");
        ShowPowerPlanHud(plan);
    }

    private void ShowPowerPlanHud(PowerPlanReading reading)
    {
        if (_hud == null) return;

        _hud.Show(new IslandHudContent
        {
            Key = "powerPlan",
            Glyph = GlyphPowerPlan,
            Label = "电源计划",
            Value = 1,
            ValueText = Shorten(reading.Name, 10),
            AccentColor = AccentFor(reading.Scheme),
            Duration = HudDuration,
        });
    }

    private void PollMicrophone()
    {
        if (_microphone == null) return;

        // 总开关关掉就彻底不去碰录音设备（枚举 capture 会话本身也是有代价的）
        if (!_microphoneEnabled)
        {
            _micSince = null;
            _micDuration = TimeSpan.Zero;
            SetContent(null);
            return;
        }

        bool changed = _microphone.Poll();
        bool inUse = _microphone.InUse;

        if (inUse)
        {
            _micSince ??= Environment.TickCount64;
            _micDuration = TimeSpan.FromMilliseconds(Environment.TickCount64 - _micSince.Value);
        }
        else
        {
            _micSince = null;
            _micDuration = TimeSpan.Zero;
        }

        if (changed)
        {
            Log.Debug(inUse
                ? $"麦克风被占用：{_microphone.AppName}（PID {_microphone.ProcessId}）"
                : "麦克风已释放");
        }

        if (_micLive)
        {
            SyncMicrophoneCard();
            return;
        }

        // 不常驻：只在开始 / 结束时弹一条，和音量那套一致
        SetContent(null);
        if (changed) ShowMicrophoneHud(inUse);
    }

    /// <summary>把常驻卡和当前占用状态对齐；没有占用就撤掉（撤掉后岛该隐藏就隐藏）。</summary>
    private void SyncMicrophoneCard()
    {
        if (_microphone == null || !_micLive || !_microphoneEnabled || !_microphone.InUse)
        {
            SetContent(null);
            return;
        }

        _micView?.Apply(_microphone.AppName ?? "未知应用", _micDuration);
        SetContent(_micContent);
    }

    private void ShowMicrophoneHud(bool inUse)
    {
        if (_hud == null) return;

        _hud.Show(new IslandHudContent
        {
            Key = "microphone",
            Glyph = GlyphMicrophone,
            Label = "麦克风",
            Value = inUse ? 1 : 0,
            ValueText = inUse ? Shorten(_microphone?.AppName ?? "未知应用", 10) : "已释放",
            AccentColor = inUse ? MicRed : null,
            Duration = HudDuration,
        });
    }

    /// <summary>点麦克风卡 = 把正在录音的应用调到前台（只切窗口，不启动、不输入）。</summary>
    private void OnMicrophoneTap()
    {
        int pid = _microphone?.ProcessId ?? 0;
        if (pid <= 0) return;

        if (Context is IPluginHostServices services && services.TryActivateProcess(pid)) return;

        Log.Debug($"无法把占用麦克风的进程 {pid} 调到前台");
    }

    private static Color? AccentFor(Guid scheme)
    {
        if (scheme == SchemeHigh) return PowerHigh;
        if (scheme == SchemeSaver) return PowerSaver;
        return null;
    }

    private static string Shorten(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        text = text.Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }
}
