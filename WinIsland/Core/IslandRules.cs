using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WinIsland.Core;

/// <summary>规则要求岛体处于哪种形态。</summary>
public enum RuleDisplayMode
{
    /// <summary>照常显示岛体（规则可以把某个 App 从「全屏避让」里豁免出来）。</summary>
    Normal,

    /// <summary>隐藏岛体，屏幕边缘留一条小色条（鼠标靠近即展开）。</summary>
    Strip,

    /// <summary>岛体与色条都不显示。</summary>
    Hide,
}

/// <summary>
/// 一条岛体规则：<see cref="When"/> 里的条件**全部**满足才命中（没写的条件 = 不关心），
/// 命中后按 <see cref="Then"/> 切换岛体形态。规则从上到下匹配，第一条命中的生效。
///
/// 规则存在设置键 <c>island.rules</c>（一段 JSON）里，设置页可以可视化编辑，
/// 也可以直接改源码 —— 通配符、正则、时间段都支持，便于复制粘贴分享。
/// </summary>
public sealed class IslandRule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public RuleWhen When { get; set; } = new();
    public RuleThen Then { get; set; } = new();

    public IslandRule Clone() => new()
    {
        Id = IslandRules.NewId(),
        Name = Name,
        Enabled = Enabled,
        When = When.Clone(),
        Then = Then.Clone(),
    };
}

/// <summary>规则条件。全部可空：留空表示不限制。字符串条件支持 <c>;</c> 分隔多个模式、<c>*</c>/<c>?</c> 通配、前缀 <c>!</c> 取反。</summary>
public sealed class RuleWhen
{
    /// <summary>前台进程（映像名或完整路径，例如 <c>clash.exe</c>、<c>C:\Games\*\game.exe</c>）。</summary>
    public string? Process { get; set; }

    /// <summary>窗口标题：默认「包含」；<c>/正则/</c> 走正则；前缀 <c>!</c> 表示「不包含」。</summary>
    public string? Title { get; set; }

    /// <summary>窗口类名（例如 <c>Chrome_WidgetWin_1</c>），同样支持通配与 <c>!</c>。</summary>
    public string? Class { get; set; }

    /// <summary>true = 必须全屏；false = 必须不是全屏。</summary>
    public bool? Fullscreen { get; set; }

    /// <summary>true = 前台窗口必须已最大化（带标题栏的最大化也算，浏览器标签栏挡岛就是这种）。</summary>
    public bool? Maximized { get; set; }

    /// <summary>true = 系统里正在播放媒体；false = 没有媒体在播放。</summary>
    public bool? MediaPlaying { get; set; }

    /// <summary>true = 岛上此刻有活动内容（音乐/电量/插件卡或临时消息）；false = 空空如也。</summary>
    public bool? HasContent { get; set; }

    /// <summary>时间段（本地时间），例如 <c>22:00-07:00</c>，多个用 <c>,</c> 分隔；留空表示不限。</summary>
    public string? Time { get; set; }

    public RuleWhen Clone() => (RuleWhen)MemberwiseClone();
}

/// <summary>规则动作。</summary>
public sealed class RuleThen
{
    /// <summary>岛体形态：normal / strip / hide。</summary>
    public RuleDisplayMode Mode { get; set; } = RuleDisplayMode.Strip;

    /// <summary>
    /// 可选：规则生效期间把小岛常驻内容钉到某个插件（插件 id，如 <c>media</c>）。
    /// 用于「放歌时让音乐顶到最前、盖过 Clash」这类动态优先级；留空表示不改动。
    /// </summary>
    public string? PinPlugin { get; set; }

    public RuleThen Clone() => (RuleThen)MemberwiseClone();
}

/// <summary>规则文件的根对象（也接受裸数组写法）。</summary>
public sealed class IslandRuleDocument
{
    public int Version { get; set; } = 1;
    public List<IslandRule> Rules { get; set; } = new();
}

/// <summary>规则匹配用到的环境快照。纯数据，方便回归测试直接构造。</summary>
public readonly record struct RuleContext(
    string? Process,
    string? ProcessPath,
    string? Title,
    string? ClassName,
    bool Fullscreen,
    bool Maximized,
    bool MediaPlaying,
    bool HasContent,
    DateTime Now);

/// <summary>
/// 规则引擎：解析 <c>island.rules</c>、做条件匹配、给出默认（无规则命中时）的形态。
/// 纯逻辑、不碰 Win32/WinRT —— 前台应用与媒体状态由调用方塞进 <see cref="RuleContext"/>。
/// </summary>
public static class IslandRules
{
    public const string SettingKey = "island.rules";
    public const string EnabledKey = "island.rules.enabled";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        // 规则源码是要给人看、给人复制分享的：中文必须原样显示，而不是 \uXXXX
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// 解析规则 JSON。空字符串 = 没有规则；解析/校验失败时返回空文档 + 可读的错误，
    /// 调用方应保留旧规则并把错误显示出来（绝不带着半套规则运行）。
    /// </summary>
    public static (IslandRuleDocument Document, string? Error) Parse(string? json)
    {
        var empty = new IslandRuleDocument();
        if (string.IsNullOrWhiteSpace(json)) return (empty, null);

        IslandRuleDocument? document;
        try
        {
            string text = json.Trim();
            if (text.StartsWith('['))
            {
                var rules = JsonSerializer.Deserialize<List<IslandRule>>(text, JsonOptions);
                document = new IslandRuleDocument { Rules = rules ?? new List<IslandRule>() };
            }
            else
            {
                document = JsonSerializer.Deserialize<IslandRuleDocument>(text, JsonOptions);
            }
        }
        catch (JsonException ex)
        {
            return (empty, $"JSON 解析失败：{ex.Message}");
        }
        catch (NotSupportedException ex)
        {
            return (empty, $"JSON 解析失败：{ex.Message}");
        }

        if (document == null) return (empty, "JSON 解析失败：内容为空对象");
        document.Rules ??= new List<IslandRule>();

        var errors = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < document.Rules.Count; i++)
        {
            var rule = document.Rules[i];
            if (rule == null)
            {
                errors.Add($"第 {i + 1} 条规则为空");
                continue;
            }

            rule.Name = string.IsNullOrWhiteSpace(rule.Name) ? $"规则 {i + 1}" : rule.Name.Trim();
            rule.When ??= new RuleWhen();
            rule.Then ??= new RuleThen();
            rule.When.Process = Clean(rule.When.Process);
            rule.When.Title = Clean(rule.When.Title);
            rule.When.Class = Clean(rule.When.Class);
            rule.When.Time = Clean(rule.When.Time);
            rule.Then.PinPlugin = Clean(rule.Then.PinPlugin);
            if (!Enum.IsDefined(rule.Then.Mode))
            {
                errors.Add($"「{rule.Name}」的动作看不懂（只支持 normal / strip / hide）");
                continue;
            }

            if (string.IsNullOrWhiteSpace(rule.Id) || !ids.Add(rule.Id))
            {
                rule.Id = NewId();
                ids.Add(rule.Id);
            }

            ValidateRule(rule, errors);
        }

        if (errors.Count > 0)
        {
            string message = errors[0];
            if (errors.Count > 1) message += $"（另外还有 {errors.Count - 1} 处问题）";
            return (empty, message);
        }

        document.Version = document.Version <= 0 ? 1 : document.Version;
        return (document, null);
    }

    /// <summary>序列化成带缩进的 JSON（写回设置 / 源码编辑器显示）。</summary>
    public static string Serialize(IslandRuleDocument document)
        => JsonSerializer.Serialize(document, JsonOptions);

    public static string Serialize(IEnumerable<IslandRule> rules)
        => Serialize(new IslandRuleDocument { Rules = rules.ToList() });

    /// <summary>第一条启用的、条件全满足的规则；没有命中返回 null。</summary>
    public static IslandRule? Match(IReadOnlyList<IslandRule> rules, RuleContext context)
    {
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            if (Matches(rule, context)) return rule;
        }
        return null;
    }

    /// <summary>规则的全部条件是否满足（<see cref="When"/> 为空 = 永远满足）。坏正则按不命中处理。</summary>
    public static bool Matches(IslandRule rule, RuleContext context)
    {
        var when = rule.When ?? new RuleWhen();
        try
        {
            if (!MatchesPatterns(when.Process, context.Process, context.ProcessPath)) return false;
            if (!MatchesPatterns(when.Class, context.ClassName)) return false;
            if (!MatchesTitle(when.Title, context.Title)) return false;
            if (when.Fullscreen is bool fullscreen && fullscreen != context.Fullscreen) return false;
            if (when.Maximized is bool maximized && maximized != context.Maximized) return false;
            if (when.MediaPlaying is bool playing && playing != context.MediaPlaying) return false;
            if (when.HasContent is bool content && content != context.HasContent) return false;
            if (!MatchesTime(when.Time, context.Now)) return false;
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>没有规则命中时的默认形态：沿用「全屏应用时」与「空闲时贴边隐藏」两项设置。</summary>
    public static RuleDisplayMode BaseMode(bool fullscreen, string? fullscreenSetting, bool idleEdgeHide, bool hasContent)
    {
        if (fullscreen)
        {
            if (string.Equals(fullscreenSetting, "hide", StringComparison.OrdinalIgnoreCase))
                return RuleDisplayMode.Hide;
            if (string.Equals(fullscreenSetting, "strip", StringComparison.OrdinalIgnoreCase))
                return RuleDisplayMode.Strip;
        }

        if (idleEdgeHide && !hasContent) return RuleDisplayMode.Strip;
        return RuleDisplayMode.Normal;
    }

    /// <summary>是否有启用的规则依赖「媒体播放」条件 —— 没有就不必轮询系统媒体会话。</summary>
    public static bool UsesMedia(IReadOnlyList<IslandRule> rules)
        => rules.Any(rule => rule.Enabled && rule.When?.MediaPlaying != null);

    // ---- 展示文案（设置页 / 规则列表共用） ----

    public static string DescribeWhen(RuleWhen? when)
    {
        if (when == null) return "任何时候";
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(when.Process)) parts.Add($"前台 {when.Process}");
        if (!string.IsNullOrWhiteSpace(when.Title))
        {
            string title = when.Title.Trim();
            parts.Add(title.StartsWith('!') ? $"标题不含「{title[1..].Trim()}」"
                : title.Length > 2 && title.StartsWith('/') && title.EndsWith('/') ? $"标题匹配 {title}"
                : $"标题含「{title}」");
        }
        if (!string.IsNullOrWhiteSpace(when.Class)) parts.Add($"窗口类 {when.Class}");
        if (when.Fullscreen is bool fullscreen) parts.Add(fullscreen ? "全屏" : "非全屏");
        if (when.Maximized is bool maximized) parts.Add(maximized ? "已最大化" : "未最大化");
        if (when.MediaPlaying is bool playing) parts.Add(playing ? "媒体正在播放" : "媒体未播放");
        if (when.HasContent is bool content) parts.Add(content ? "岛上有内容" : "岛上没有内容");
        if (!string.IsNullOrWhiteSpace(when.Time)) parts.Add($"时间 {when.Time.Trim()}");

        return parts.Count == 0 ? "任何时候" : string.Join(" · ", parts);
    }

    public static string DescribeMode(RuleDisplayMode mode) => mode switch
    {
        RuleDisplayMode.Strip => "显示小色条",
        RuleDisplayMode.Hide => "完全隐藏",
        _ => "正常显示",
    };

    public static string DescribeThen(RuleThen? then, Func<string, string>? pluginName = null)
    {
        if (then == null) return "正常显示";
        string text = DescribeMode(then.Mode);
        if (!string.IsNullOrWhiteSpace(then.PinPlugin))
        {
            string name = pluginName?.Invoke(then.PinPlugin) ?? then.PinPlugin;
            text += $"（常驻 {name}）";
        }
        return text;
    }

    public static string Describe(IslandRule rule, Func<string, string>? pluginName = null)
        => $"当 {DescribeWhen(rule.When)} → {DescribeThen(rule.Then, pluginName)}";

    // ---- 条件实现 ----

    /// <summary>
    /// 匹配模式串：<c>;</c> 分隔多个模式，<c>*</c>/<c>?</c> 通配，<c>!</c> 前缀取反。
    /// 正向条件要求至少命中一个；反向前提是「一个都不许命中」。可同时对比映像名与完整路径。
    /// </summary>
    private static bool MatchesPatterns(string? expression, params string?[] candidates)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;

        bool hasPositive = false;
        bool anyPositive = false;
        foreach (string raw in expression.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool negated = raw.StartsWith('!');
            string pattern = negated ? raw[1..].Trim() : raw;
            if (pattern.Length == 0) continue;

            bool hit = false;
            foreach (string? candidate in candidates)
            {
                if (string.IsNullOrEmpty(candidate)) continue;
                if (Glob(candidate, pattern)) { hit = true; break; }
            }

            if (negated)
            {
                if (hit) return false;
            }
            else
            {
                hasPositive = true;
                if (hit) anyPositive = true;
            }
        }

        return !hasPositive || anyPositive;
    }

    private static bool MatchesTitle(string? expression, string? title)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;

        string text = title ?? "";
        string value = expression.Trim();
        bool negated = value.StartsWith('!');
        if (negated) value = value[1..].Trim();
        if (value.Length == 0) return true;

        bool hit;
        if (value.Length > 2 && value.StartsWith('/') && value.EndsWith('/'))
        {
            hit = Regex.IsMatch(text, value[1..^1],
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        }
        else
        {
            hit = text.Contains(value, StringComparison.OrdinalIgnoreCase);
        }

        return negated ? !hit : hit;
    }

    private static bool MatchesTime(string? expression, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;
        if (!TryParseTimeRanges(expression, out var ranges)) return false;

        var time = now.TimeOfDay;
        foreach (var (start, end) in ranges)
        {
            if (start == end) return true;                          // 00:00-00:00 当作全天
            if (start < end)
            {
                if (time >= start && time < end) return true;
            }
            else
            {
                // 跨午夜：22:00-07:00
                if (time >= start || time < end) return true;
            }
        }
        return false;
    }

    private static bool TryParseTimeRanges(string expression, out List<(TimeSpan Start, TimeSpan End)> ranges)
    {
        ranges = new List<(TimeSpan, TimeSpan)>();
        foreach (string raw in expression.Split(new[] { ',', ';', '，', '；' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = raw.IndexOfAny(new[] { '-', '~', '—' });
            if (dash <= 0 || dash >= raw.Length - 1) return false;
            string left = raw[..dash].Trim();
            string right = raw[(dash + 1)..].Trim();
            if (!TryParseTimeOfDay(left, out var start) || !TryParseTimeOfDay(right, out var end)) return false;
            ranges.Add((start, end));
        }
        return ranges.Count > 0;
    }

    private static bool TryParseTimeOfDay(string text, out TimeSpan value)
        => TimeSpan.TryParseExact(text, new[] { @"h\:mm", @"hh\:mm" },
               CultureInfo.InvariantCulture, out value)
           && value >= TimeSpan.Zero && value < TimeSpan.FromDays(1);

    /// <summary>通配符匹配：<c>*</c> 任意串、<c>?</c> 单字符，忽略大小写。手写 DP，不分配、不建正则。</summary>
    private static bool Glob(string text, string pattern)
    {
        int ti = 0, pi = 0, star = -1, mark = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || SameChar(pattern[pi], text[ti])))
            {
                ti++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                star = pi++;
                mark = ti;
            }
            else if (star >= 0)
            {
                pi = star + 1;
                ti = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }

    private static bool SameChar(char a, char b)
        => a == b || char.ToUpperInvariant(a) == char.ToUpperInvariant(b);

    private static void ValidateRule(IslandRule rule, List<string> errors)
    {
        string name = rule.Name;

        string? title = rule.When.Title?.Trim();
        if (title is { Length: > 2 } && title.StartsWith('/') && title.EndsWith('/'))
        {
            try
            {
                _ = new Regex(title[1..^1], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(50));
            }
            catch (ArgumentException ex)
            {
                errors.Add($"「{name}」的标题正则写错了：{ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(rule.When.Time) && !TryParseTimeRanges(rule.When.Time, out _))
            errors.Add($"「{name}」的时间段看不懂：用 22:00-07:00 这种写法，多个用逗号分隔");
    }

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
