using Windows.UI;

namespace WinIsland.Core;

/// <summary>
/// 岛体 HUD（宿主 2.7）：临时接管岛体，显示一条「浅色填充 = 进度」的小胶囊。
/// 音量 / 亮度提示走的就是这条能力；任何插件都可以用它做进度反馈（下载、导入、设备电量……）。
///
/// 能放在独立接口上而不是往 <see cref="IPluginContext"/> 里加成员，是为了让旧宿主与测试替身继续原样工作：
/// 插件按能力取 <code>if (Context is IIslandHud hud) { ... }</code>。需要宿主 2.7.0 及以上。
/// </summary>
public interface IIslandHud
{
    /// <summary>
    /// 显示 / 更新一条 HUD。同一插件再次传入相同 <see cref="IslandHudContent.Key"/> 是**原地更新**：
    /// 胶囊尺寸不变，背景填充从当前位置平滑滑到新值；换了 Key（或岛体已被别的临时内容占用）会重新建视图。
    /// 同一时刻岛体只显示一条 HUD，后到的替换先到的。调用线程不限，宿主会编组到 UI 线程。
    /// </summary>
    void Show(IslandHudContent content);

    /// <summary>收起本插件当前显示的 HUD（没有在显示时什么都不做）。</summary>
    void Dismiss();
}

/// <summary>
/// 一条 HUD 的内容。record：宿主登记时整体复制一份，插件之后改自己那份对象不会影响正在显示的那条。
/// </summary>
public sealed record IslandHudContent
{
    /// <summary>插件内唯一的 HUD 标识：相同 Key 原地更新，不同 Key 重新建视图。默认 <c>default</c>。</summary>
    public string Key { get; init; } = "default";

    /// <summary>左侧图标字形（Segoe Fluent Icons），例如音量 <c>\uE767</c>、亮度 <c>\uE706</c>。</summary>
    public string Glyph { get; init; } = "\uE9D9";

    /// <summary>图标右侧的短标签，例如「音量」「亮度」；空串只显示图标与数值。</summary>
    public string Label { get; init; } = "";

    /// <summary>进度 0..1（宿主夹取）。背景那条浅色填充按它铺满，带平滑补间。</summary>
    public double Value { get; init; }

    /// <summary>右侧数值文案；null 时按 <see cref="Value"/> 显示百分比（例如 <c>42%</c>）。</summary>
    public string? ValueText { get; init; }

    /// <summary>填充色强调；null 用中性浅色（深色岛上是半透明白，浅色岛上是半透明黑）。</summary>
    public Color? AccentColor { get; init; }

    /// <summary>这次显示 / 更新后停留多久（从最后一次更新起算），默认 1.6 秒。</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(1.6);
}
