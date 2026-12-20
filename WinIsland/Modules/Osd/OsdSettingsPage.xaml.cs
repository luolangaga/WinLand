using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinIsland.Core;

namespace WinIsland.Modules.Osd;

public sealed partial class OsdSettingsPage : UserControl
{
    private readonly ISettingsStore _settings;
    private readonly OsdPlugin _plugin;
    private bool _loading = true;

    public OsdSettingsPage(IPluginContext context, OsdPlugin plugin)
    {
        _settings = context.Settings;
        _plugin = plugin;

        InitializeComponent();

        VolumeToggle.IsOn = _settings.Get("volume", true);
        BrightnessToggle.IsOn = _settings.Get("brightness", true);
        InputModeToggle.IsOn = _settings.Get("ime", true);
        PowerPlanToggle.IsOn = _settings.Get("power", true);
        MicrophoneToggle.IsOn = _settings.Get("microphone", true);
        MicLiveToggle.IsOn = _settings.Get("micLive", true);
        _loading = false;

        SyncMicLiveAvailability();
        RefreshStatus();
    }

    private void VolumeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Set("volume", VolumeToggle.IsOn);
    }

    private void BrightnessToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Set("brightness", BrightnessToggle.IsOn);
    }

    private void InputModeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Set("ime", InputModeToggle.IsOn);
    }

    private void PowerPlanToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Set("power", PowerPlanToggle.IsOn);
    }

    private void MicrophoneToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Set("microphone", MicrophoneToggle.IsOn);
        SyncMicLiveAvailability();
        RefreshStatus();
    }

    private void MicLiveToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Set("micLive", MicLiveToggle.IsOn);
    }

    /// <summary>总开关关掉时，常驻卡的开关留着也没意义，置灰但不改它的值。</summary>
    private void SyncMicLiveAvailability()
    {
        MicLiveToggle.IsEnabled = MicrophoneToggle.IsOn;
        MicLiveToggle.Opacity = MicrophoneToggle.IsOn ? 1 : 0.45;
    }

    private void PreviewVolume_Click(object sender, RoutedEventArgs e) => _plugin.Preview(brightness: false);

    private void PreviewBrightness_Click(object sender, RoutedEventArgs e) => _plugin.Preview(brightness: true);

    private void PreviewInputMode_Click(object sender, RoutedEventArgs e) => _plugin.PreviewInputMode();

    private void PreviewPowerPlan_Click(object sender, RoutedEventArgs e) => _plugin.PreviewPowerPlan();

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshStatus();

    private void RefreshStatus()
    {
        StatusText.Text =
            $"音量：{_plugin.VolumeStatus}\n" +
            $"亮度：{_plugin.BrightnessStatus}\n" +
            $"输入法：{_plugin.InputModeStatus}\n" +
            $"电源计划：{_plugin.PowerPlanStatus}\n" +
            $"麦克风：{_plugin.MicrophoneStatus}\n" +
            (_plugin.HudSupported ? "提示：可用" : "提示：宿主未提供 HUD 能力（需要 2.7.0）");
    }
}
