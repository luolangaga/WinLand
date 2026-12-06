using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using System.Numerics;
using Windows.UI;
using WinIsland.Island;

namespace WinIsland.Modules;

/// <summary>
/// 内置插件卡片的**唯一**设计令牌来源：动效时长、间距、圆角、字阶、阴影。
///
/// 为什么要有这一层：四个内置卡片（音乐岛体 / 音乐聚光卡 / 充电岛体 / 充电聚光卡）此前各自写死
/// 数字 —— 播控按钮圆角有的 8 有的 10、按钮直径有的 40 有的 52、悬停反馈有的有有的没有。
/// 视觉上"不精致"往往不是缺细节，而是同类元素在不同卡片里不是同一个值。令牌化之后，
/// 改一处全部跟着走，新增卡片也不必再抄一遍数字。
///
/// 与 <see cref="Motion"/> 的分工：<see cref="Motion"/> 是**宿主**的动效策略（是否开启动画、
/// 缓动曲线、可打断的标量/向量补间）。这里是**内置插件卡片**的取值约定，只引用 <see cref="Motion"/>，
/// 不重新实现它 —— 动画一开一关、缓动怎么走，仍然只有宿主一个说了算。
/// </summary>
internal static class CardDesign
{
    // ---- 动效时长（毫秒）。全应用内置卡片只用这四档，不在视图里另写数字。 ----

    /// <summary>按压回弹、开关翻转：必须短到"跟手"，长一点就变成迟滞。</summary>
    public const double Micro = 120;

    /// <summary>悬停进出、透明度微调：比按压慢一档，让指针划过时是"浮起"而不是"跳变"。</summary>
    public const double Fast = 180;

    /// <summary>状态变化与数值过渡（充电状态、进度重定向、颜色换档）。</summary>
    public const double Normal = 240;

    /// <summary>入场与跨形态位移：最慢的一档，只给"一次性的舞台动作"。</summary>
    public const double Slow = 360;

    // ---- 间距（4 的倍数，嵌套层级之间至少差一档） ----

    public const double SpaceXs = 4;
    public const double SpaceS = 6;
    public const double SpaceM = 8;
    public const double SpaceL = 12;
    public const double SpaceXl = 16;
    public const double SpaceXxl = 20;

    // ---- 圆角 ----

    /// <summary>小控件（图标芯片、进度条圆头、标签）。</summary>
    public const double RadiusSmall = 8;

    /// <summary>按钮、次级面板。</summary>
    public const double RadiusMedium = 12;

    /// <summary>卡片级容器、封面。</summary>
    public const double RadiusLarge = 16;

    /// <summary>按直径取整圆（播控按钮、状态胶囊）：调用方传实际尺寸的一半。</summary>
    public static double Pill(double size) => size / 2;

    // ---- 字阶 ----

    public const double FontCaption = 11;
    public const double FontFootnote = 12;
    public const double FontSubhead = 13;
    public const double FontBody = 14;
    public const double FontTitle = 16;
    public const double FontHeadline = 20;

    /// <summary>展示级标题与歌词用的字体：比正文更紧的字距，大字号下更"稳"。</summary>
    public const string DisplayFont = "Segoe UI Variable Display";

    // ---- 交互反馈幅度 ----

    public const float HoverScale = 1.06f;
    public const float PressScale = 0.94f;

    // ---- 阴影 ----

    public const float ShadowBlur = 28f;
    public const float ShadowOffsetY = 10f;
    public const float ShadowOpacity = 0.38f;
}

/// <summary>
/// 卡片内元素的统一交互反馈：悬停微放大、按压回弹、指针离开归位。
///
/// 全部走组合级属性（Scale），不碰布局 —— 岛体尺寸 morph 逐帧在跑时，反馈动画不会引发重排。
/// 补间用 <see cref="Motion.Vector"/> 的 <c>this.StartingValue</c>：快速划过一排按钮时，
/// 上一段动画被打断后会从当前姿态接续，而不是跳回 1 再重放。
/// </summary>
internal static class CardInteraction
{
    /// <summary>
    /// 给一个可交互元素挂上悬停 / 按压反馈。可重复调用（幂等）。
    /// </summary>
    /// <param name="hoverScale">悬停时的缩放，<c>1</c> 表示只压暗不放大。</param>
    /// <param name="pressScale">按压时的缩放。</param>
    public static void Attach(UIElement element, float hoverScale = CardDesign.HoverScale, float pressScale = CardDesign.PressScale)
    {
        var visual = Motion.Visual(element);
        bool over = false, pressed = false;

        void Center()
        {
            if (element is not FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } fe) return;
            visual.CenterPoint = new Vector3((float)(fe.ActualWidth / 2), (float)(fe.ActualHeight / 2), 0);
        }

        void Apply()
        {
            float scale = pressed ? pressScale : over ? hoverScale : 1f;
            Motion.Vector(visual, "Scale", new Vector3(scale, scale, 1), pressed ? CardDesign.Micro : CardDesign.Fast);
        }

        Center();
        if (element is FrameworkElement framework)
        {
            framework.SizeChanged += (_, _) => Center();
            framework.Loaded += (_, _) => { Center(); Apply(); };
            framework.Unloaded += (_, _) =>
            {
                over = pressed = false;
                visual.StopAnimation("Scale");
                visual.Scale = Vector3.One;
            };
        }

        // Button 自己把 PointerPressed/Released 标成已处理，普通订阅收不到 —— 必须 handledEventsToo。
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { pressed = true; Apply(); }), true);
        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { pressed = false; Apply(); }), true);
        element.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => { pressed = false; Apply(); }), true);
        element.PointerEntered += (_, _) => { over = true; Apply(); };
        element.PointerExited += (_, _) => { over = pressed = false; Apply(); };
    }

    /// <summary>
    /// 入场：自下而上淡入并回位。<paramref name="order"/> 是错峰序号（0 起），每档延后 45ms ——
    /// 同一张卡里最多三四档，再多就拖沓。
    ///
    /// <paramref name="fromScale"/> 小于 1 时额外带一个"长出来"的缩放：封面这类大块面只做位移
    /// 几乎看不出来，缩放才让入场有明确的舞台感。
    ///
    /// 基础值故意写成"已就位"状态再由动画接管：万一动画没跑起来（元素被立刻卸载），
    /// 退化结果也只是"瞬间出现"，而不是内容停在半路的透明状态。
    /// </summary>
    public static void Enter(UIElement element, int order = 0, float distance = 10f, float fromScale = 1f)
    {
        if (!Motion.Enabled) return;

        var visual = Motion.Visual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        if (fromScale != 1f && element is FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } sized)
            visual.CenterPoint = new Vector3((float)(sized.ActualWidth / 2), (float)(sized.ActualHeight / 2), 0);

        void Start()
        {
            if (element is FrameworkElement { IsLoaded: false }) return;
            var delay = TimeSpan.FromMilliseconds(order * 45);
            using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.Duration = Motion.Duration(CardDesign.Slow);
            animation.DelayTime = delay;
            animation.InsertExpressionKeyFrame(0, "Vector3(0, " + distance.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ", 0)");
            animation.InsertKeyFrame(1, Vector3.Zero, Motion.Ease(visual.Compositor));
            visual.StartAnimation("Translation", animation);
            using var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = Motion.Duration(CardDesign.Normal);
            fade.DelayTime = delay;
            fade.InsertKeyFrame(0, 0);
            fade.InsertKeyFrame(1, 1, Motion.Ease(visual.Compositor));
            visual.StartAnimation("Opacity", fade);
            if (fromScale != 1f)
            {
                using var grow = visual.Compositor.CreateVector3KeyFrameAnimation();
                grow.Duration = Motion.Duration(CardDesign.Slow);
                grow.DelayTime = delay;
                grow.InsertExpressionKeyFrame(0, $"Vector3({fromScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}, {fromScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}, 1)");
                grow.InsertKeyFrame(1, Vector3.One, Motion.Ease(visual.Compositor));
                visual.StartAnimation("Scale", grow);
            }
        }

        if (element is FrameworkElement { IsLoaded: true })
        {
            Start();
            return;
        }

        if (element is FrameworkElement pending)
        {
            void OnLoaded(object sender, RoutedEventArgs e)
            {
                pending.Loaded -= OnLoaded;
                Start();
            }
            pending.Loaded += OnLoaded;
        }
    }

    /// <summary>
    /// 状态变化的"点一下"：数值或图标换了之后轻微放大再回落，让变化被看见但不被强调。
    /// 幅度故意小（4%），因为它可能一秒触发好几次。
    /// </summary>
    public static void Pulse(UIElement element, float peak = 1.04f, double milliseconds = CardDesign.Normal)
    {
        if (!Motion.Enabled) return;

        try
        {
            var visual = Motion.Visual(element);
            if (element is FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } fe)
                visual.CenterPoint = new Vector3((float)(fe.ActualWidth / 2), (float)(fe.ActualHeight / 2), 0);

            // `Scale` 是 **Vector3**：必须用 Vector3 关键帧。早先这里用的是 Scalar 关键帧，
            // StartAnimation 当场抛 "The expression output does not match animating property type.
            // Context: Scalar (output) vs Vector3 (target)"。这个异常会顺着 PropertyChanged
            // 的调用链冒出去 —— 同一轮里排在后面的订阅者（包括 x:Bind 对派生属性的更新）
            // 就全被跳过，表现为"播放/暂停图标永远停在初始的那一个"。
            using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.Duration = Motion.Duration(milliseconds);
            animation.InsertKeyFrame(0, Vector3.One);
            animation.InsertKeyFrame(0.35f, new Vector3(peak, peak, 1f), Motion.Ease(visual.Compositor));
            animation.InsertKeyFrame(1, Vector3.One, Motion.Ease(visual.Compositor));
            visual.StartAnimation("Scale", animation);
        }
        catch
        {
            // 反馈动画是纯装饰：组合层任何一次失败都只该丢掉这一下动画，
            // 绝不能穿出到 PropertyChanged / 事件回调里，把真正的数据更新一起带走。
        }
    }

    /// <summary>
    /// 给一个**空宿主元素**（放在内容背后的一层透明 Border）挂投影。
    ///
    /// 为什么不能直接挂在内容元素上：<c>SetElementChildVisual</c> 的子视觉绘制在元素自身内容**之上**，
    /// 挂在封面上就会把封面盖住。所以投影必须落在内容背后那一层空宿主上。
    ///
    /// 只用于聚光卡里底下有不透明底衬的元素（封面）。岛体是透明窗 + 形状区域，
    /// 投影会被窗口形状裁掉，看不到却白付合成开销 —— 岛体里一律用描边和渐变表达层次。
    /// </summary>
    public static void AddShadow(FrameworkElement host, bool light,
        float blur = CardDesign.ShadowBlur, float offsetY = CardDesign.ShadowOffsetY, float opacity = CardDesign.ShadowOpacity)
    {
        var compositor = Motion.Visual(host).Compositor;
        var shadow = compositor.CreateDropShadow();
        shadow.BlurRadius = blur;
        shadow.Offset = new Vector3(0, offsetY, 0);
        shadow.Color = light ? Color.FromArgb(255, 40, 40, 48) : Microsoft.UI.Colors.Black;
        shadow.Opacity = light ? opacity * 0.45f : opacity;

        var sprite = compositor.CreateSpriteVisual();
        sprite.Shadow = shadow;
        sprite.IsHitTestVisible = false;

        void Resize()
        {
            if (host.ActualWidth <= 0 || host.ActualHeight <= 0) return;
            sprite.Size = new Vector2((float)host.ActualWidth, (float)host.ActualHeight);
        }

        Resize();
        host.SizeChanged += (_, _) => Resize();
        ElementCompositionPreview.SetElementChildVisual(host, sprite);
    }
}
