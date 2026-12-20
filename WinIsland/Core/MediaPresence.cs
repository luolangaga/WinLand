using Windows.Media.Control;

namespace WinIsland.Core;

/// <summary>
/// 宿主级的「现在有没有媒体在播放」探测，供岛体规则的条件使用。
///
/// 媒体插件自己也有一份会话管理，但插件可以被停用，而规则必须始终可判 ——
/// 所以这里独立轮询 SMTC（<see cref="GlobalSystemMediaTransportControlsSessionManager"/>）：
/// 看门狗每拍调用 <see cref="Tick"/>，内部按 1.5 秒节流，只缓存一个布尔值，绝不阻塞 UI。
/// </summary>
public sealed class MediaPresence
{
    public static MediaPresence Shared { get; } = new();

    private const long PollIntervalMs = 1500;
    private const long ManagerMaxAgeMs = 30_000;

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private long _managerCreatedAt;
    private long _lastPollAt;
    private bool _polling;
    private string? _lastReportedError;

    /// <summary>可选的日志出口（宿主启动时接到 PluginLogService）。</summary>
    public Action<string>? Log { get; set; }

    /// <summary>当前是否有任意媒体会话处于播放状态。</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>正在播放的会话来源（AppUserModelId），仅用于设置页展示。</summary>
    public string? SourceApp { get; private set; }

    /// <summary>系统媒体 API 是否可用（没有媒体功能包 / 被策略禁用时为 false）。</summary>
    public bool Available { get; private set; } = true;

    public string? LastError { get; private set; }

    /// <summary>看门狗每拍调用：节流后异步刷新一次状态。</summary>
    public void Tick()
    {
        long now = Environment.TickCount64;
        if (_polling || now - _lastPollAt < PollIntervalMs) return;
        _lastPollAt = now;
        _ = PollAsync(now);
    }

    /// <summary>强制立刻刷新（设置页打开「现在」预览时用，不计节流）。</summary>
    public async Task RefreshAsync()
    {
        if (_polling) return;
        _lastPollAt = Environment.TickCount64;
        await PollAsync(_lastPollAt);
    }

    private async Task PollAsync(long now)
    {
        _polling = true;
        try
        {
            if (_manager == null || now - _managerCreatedAt > ManagerMaxAgeMs)
            {
                _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                _managerCreatedAt = now;
            }

            bool playing = false;
            string? source = null;
            foreach (var session in _manager.GetSessions())
            {
                try
                {
                    var info = session.GetPlaybackInfo();
                    if (info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        playing = true;
                        source = session.SourceAppUserModelId;
                        break;
                    }
                }
                catch
                {
                    // 单个会话读不到（正在退出/权限变化）不影响其它会话
                }
            }

            IsPlaying = playing;
            SourceApp = source;
            Available = true;
            LastError = null;
            _lastReportedError = null;
        }
        catch (Exception ex)
        {
            // 取不到媒体管理器（精简系统/无媒体功能包/COM 僵死）时静默降级：
            // 只是「媒体播放」条件永远按「没有播放」处理，规则其它条件照常工作。
            IsPlaying = false;
            SourceApp = null;
            Available = false;
            LastError = ex.Message;
            _manager = null;
            if (_lastReportedError != ex.Message)
            {
                _lastReportedError = ex.Message;
                Log?.Invoke($"读取系统媒体状态失败：{ex.Message}");
            }
        }
        finally
        {
            _polling = false;
        }
    }
}
