using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;
using WinIsland.Modules;

namespace WinIsland.Island;

/// <summary>Audio-driven music visuals and charging flow. All motion stays inside the painted card.</summary>
///
/// <remarks>
/// <para><b>为什么整层改成合成器原生几何。</b> 此前每个柱子/粒子都是一个 XAML <c>Rectangle</c>/<c>Ellipse</c>，
/// 音乐模式一次建 36 个，每个挂 3 条表达式动画（Scale / Opacity / Translation）= 108 条。
/// XAML 形状是矢量内容，组合层缩放它们时必须按新尺寸**重新光栅化**，而且走的是 XAML 元素可视树
/// （每元素一个 visual + 布局参与）。36 个逐帧缩放的矢量形状叠在一张全屏覆盖窗里，
/// 就是聚光卡卡顿的主因。</para>
///
/// <para>现在所有图形都是 <see cref="CompositionSpriteShape"/>，直接由合成器画进**同一个</b>
/// <see cref="ShapeVisual"/> 的表面里：没有 XAML 元素、没有布局、缩放不触发重光栅化。
/// 圆角柱子的高度改由几何的 <c>Size</c>/<c>Offset</c> 表达式驱动，**圆角半径保持恒定** ——
/// 缩放圆角矩形会把两端圆头拉成椭圆，这里从根上避开了。</para>
///
/// <para><b>音频平滑不再新建动画对象。</b> 原来每个频段每拍 <c>CreateScalarKeyFrameAnimation</c>
/// + 新建缓动函数，音乐响起时每秒约 90 个合成对象。改成 C# 一阶滤波（起音 45ms / 释放 190ms，
/// 与原动画等效）后直接 <c>InsertScalar</c> 写属性，零分配。</para>
/// </remarks>
public sealed class AmbientBackdrop : UserControl
{
    private readonly Canvas _host = new() { IsHitTestVisible = false };
    private ContainerVisual? _scene;
    private readonly List<Visual> _parts = [];
    private readonly List<CompositionEllipseGeometry> _beatRings = [];
    private readonly List<FrameworkElement> _glyphs = [];
    private CompositionPropertySet? _state;
    private string _mode = "off";
    private bool _active, _charging, _built;
    private double _intensity = .35;
    private float _bass, _mid, _treble, _previousBass;
    private long _lastBeat;
    private int _ringIndex;
    public double TargetX { get; set; } = .90;
    public double TargetY { get; set; } = .24;

    // 33ms 一拍下的一阶滤波系数：与原先「起音 45ms / 释放 190ms」的关键帧动画等效。
    private const float AttackK = 0.52f, ReleaseK = 0.16f;

    public AmbientBackdrop()
    {
        IsHitTestVisible = false; Content = _host;
        SizeChanged += (_, e) =>
        {
            SetSize();
            if (_active && !_built && !_transitioning) Build();
        };
        // 卸载必须立刻静默：作废在途的过渡回调，否则它会在元素已经离开可视树后重建一遍粒子。
        Unloaded += (_, _) => { ++_transitionVersion; _transitioning = false; _pending = null; Stop(); };
        // 重新上屏时把过渡状态清零：上一轮若因为合成批次被丢弃而没收到 Completed，
        // _transitioning 会一直卡在 true，场景就永远停在淡出后的透明状态。
        Loaded += (_, _) => { ++_transitionVersion; _transitioning = false; _pending = null; };
        ActualThemeChanged += (_, _) =>
        {
            if (!_active) return;
            if (_transitioning) _pending = Build; else Build();
            UpdateOpacity();
        };
    }

    internal static string ResolveMode(string mode, bool charging) => (mode, charging) switch
    {
        ("off", _) => "off",
        ("beam" or "circuit" or "chargepulse", true) => mode,
        ("spectrum" or "wave" or "bass", false) => mode,
        ("breathe", true) => "chargepulse", ("orbit", true) => "circuit",
        ("ripple" or "breathe", false) => "bass", ("orbit", false) => "wave",
        (_, true) => "beam", _ => "spectrum",
    };

    public void Configure(string mode, double intensity, bool active, bool charging = false, double watts = 0)
    {
        mode = ResolveMode(mode, charging);
        active &= IsLoaded && Motion.Enabled && mode != "off";
        bool rebuild = mode != _mode || charging != _charging || active != _active;
        bool changed = rebuild || Math.Abs(intensity - _intensity) > .001;
        _mode = mode; _charging = charging; _active = active; _intensity = Math.Clamp(intensity, .1, .8);
        if (rebuild)
        {
            // 换模式 / 开关动效都不再硬切：先把场景淡出，再重建或拆掉，然后按新状态淡入。
            // 排队而不是重启 —— 33ms 一拍的调用里，连续两次变化只走一次淡出。
            _pending = active ? Build : Stop;
            if (!_transitioning) BeginTransition();
        }
        // Power adjusts the energy brightness, without changing a particle's position mid-flight.
        _state?.InsertScalar("Power", watts > 0 ? (float)Math.Clamp(watts / 65, .2, 1.5) : .45f);
        // 过渡中不抢 Opacity：那一条正被淡出占用，等它结束再按新状态淡入。
        if (changed && !_transitioning) UpdateOpacity();
    }

    private Action? _pending;
    private bool _transitioning;
    private int _transitionVersion;

    /// <summary>
    /// 淡出 → 执行挂起的重建/拆除 → 淡入。整段约 120ms + 240ms。
    ///
    /// 以前 <see cref="Build"/> 直接清空重建：场景还满亮度时换模式，粒子是"啪"地换了一套，
    /// 读起来像闪断而不是切换。淡出把这次替换藏在暗处。
    /// </summary>
    private void BeginTransition()
    {
        // 场景上本来就没有粒子（首次激活、或上一次已拆干净）：没什么可藏的，直接换，别白等一拍淡出。
        if (!Motion.Enabled || !_built || _scene == null)
        {
            RunPending();
            UpdateOpacity();
            return;
        }

        int version = ++_transitionVersion;
        _transitioning = true;
        var compositor = _scene.Compositor;
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = Motion.Duration(CardDesign.Micro);
        fade.InsertExpressionKeyFrame(0, "this.StartingValue");
        fade.InsertKeyFrame(1, 0, Motion.Ease(compositor));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (version != _transitionVersion) return;
            _transitioning = false;
            RunPending();
            UpdateOpacity();
        };
        _scene.StartAnimation("Opacity", fade);
        batch.End();
    }

    private void RunPending()
    {
        var action = _pending;
        _pending = null;
        action?.Invoke();
    }

    public void SetAudio(float bass, float mid, float treble)
    {
        if (!_active || _charging || _state == null) return;
        bass = Math.Clamp(bass, 0, 1); mid = Math.Clamp(mid, 0, 1); treble = Math.Clamp(treble, 0, 1);
        SetBand("Bass", bass, ref _bass); SetBand("Mid", mid, ref _mid); SetBand("Treble", treble, ref _treble);
        if (_mode == "bass" && bass > .30f && bass - _previousBass > .085f && Environment.TickCount64 - _lastBeat > 210)
        {
            _lastBeat = Environment.TickCount64; FireBeat(bass);
        }
        _previousBass = bass;
    }

    /// <summary>一阶滤波后直接写属性：不再每拍新建动画对象与缓动函数。</summary>
    private void SetBand(string name, float target, ref float current)
    {
        // 差值小于阈值就直接吸附到目标，否则按起音/释放系数逼近。
        float next = Math.Abs(target - current) < .0015f
            ? target
            : current + (target - current) * (target > current ? AttackK : ReleaseK);
        if (next == current) return;
        current = next;
        _state!.InsertScalar(name, next);
    }

    private void SetSize()
    {
        if (_scene != null) _scene.Size = new Vector2((float)ActualWidth, (float)ActualHeight);
        _state?.InsertScalar("Width", (float)ActualWidth); _state?.InsertScalar("Height", (float)ActualHeight);
        _state?.InsertScalar("TargetX", (float)TargetX); _state?.InsertScalar("TargetY", (float)TargetY);
    }
    private void UpdateOpacity()
    {
        if (_scene == null) return;
        Motion.Scalar(_scene, "Opacity",
            _active ? (float)(_intensity * (ActualTheme == ElementTheme.Light ? .8 : 1)) : 0, 240);
    }
    private void StopParts()
    {
        foreach (var part in _parts)
        {
            foreach (string property in new[] { "Scale", "Opacity", "Offset", "Translation", "RotationAngleInDegrees" })
                part.StopAnimation(property);
        }
        if (_state != null) foreach (string name in new[] { "Bass", "Mid", "Treble", "Clock" }) _state.StopAnimation(name);
    }
    private void Stop()
    {
        // 立刻拆干净（卸载、或淡出已结束）：不等任何动画。
        _active = false; StopParts();
        _parts.Clear(); _beatRings.Clear(); _glyphs.Clear(); _host.Children.Clear();
        _scene?.Children.RemoveAll();
        _scene?.Dispose(); _scene = null;
        _state?.Dispose(); _state = null;
        _built = false;
        _bass = _mid = _treble = _previousBass = 0;
    }
    private void Build()
    {
        StopParts(); _parts.Clear(); _beatRings.Clear(); _glyphs.Clear(); _host.Children.Clear();
        _scene?.Children.RemoveAll();
        _scene?.Dispose(); _scene = null;
        _state?.Dispose();
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        _scene = compositor.CreateContainerVisual();
        // 裁到可视区：InsetClip 全部为 0 时正好等于自身包围盒。
        _scene.Clip = compositor.CreateInsetClip();
        _state = compositor.CreatePropertySet();
        foreach (string name in new[] { "Bass", "Mid", "Treble", "Clock", "Power" }) _state.InsertScalar(name, 0);
        _bass = _mid = _treble = _previousBass = 0;
        _built = true;
        SetSize();
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        if (_charging) BuildCharge(); else if (_mode == "bass") BuildBass(); else BuildAudioBars();
        ElementCompositionPreview.SetElementChildVisual(_host, _scene);
    }

    // ---- 形状构造：每个图形一个 ShapeVisual（Opacity 是 Visual 的属性，Shape 上没有）----

    private Compositor C => _scene!.Compositor;

    private ShapeVisual AddShape(CompositionGeometry geometry, CompositionBrush? fill,
        CompositionBrush? stroke = null, float strokeThickness = 0)
    {
        var visual = C.CreateShapeVisual();
        var shape = C.CreateSpriteShape(geometry);
        if (fill != null) shape.FillBrush = fill;
        if (stroke != null) { shape.StrokeBrush = stroke; shape.StrokeThickness = strokeThickness; }
        visual.Shapes.Add(shape);
        _parts.Add(visual); _scene!.Children.InsertAtTop(visual);
        return visual;
    }

    private void Bind(CompositionObject target, string property, string expression)
    {
        using var animation = C.CreateExpressionAnimation(expression);
        animation.SetReferenceParameter("s", _state!);
        target.StartAnimation(property, animation);
    }

    /// <summary>取形状的几何：<c>Shapes</c> 集合元素是基类 <c>CompositionShape</c>，要转回具体类型。</summary>
    private static T Geometry<T>(ShapeVisual visual) where T : CompositionGeometry
        => (T)((CompositionSpriteShape)visual.Shapes[0]).Geometry!;
    private static CompositionGeometry Geometry(ShapeVisual visual)
        => ((CompositionSpriteShape)visual.Shapes[0]).Geometry!;

    private Color MusicColor => ActualTheme == ElementTheme.Light
        ? Color.FromArgb(255, 0, 99, 177) : Color.FromArgb(255, 100, 196, 255);
    private Color ChargeColor => ActualTheme == ElementTheme.Light
        ? Color.FromArgb(255, 26, 117, 49) : Color.FromArgb(255, 108, 224, 139);

    /// <summary>圆角矩形形状：圆角半径固定，尺寸与位置由调用方的表达式驱动。</summary>
    private ShapeVisual AddBar(float width, float cornerRadius, CompositionBrush fill)
    {
        var geometry = C.CreateRoundedRectangleGeometry();
        geometry.Size = new Vector2(width, 1);
        geometry.CornerRadius = new Vector2(cornerRadius);
        return AddShape(geometry, fill);
    }

    private void BuildAudioBars()
    {
        const int count = 36;
        bool wave = _mode == "wave";
        float width = wave ? 3 : 5;
        var fill = C.CreateColorBrush(MusicColor);
        for (int i = 0; i < count; i++)
        {
            var bar = AddBar(width, width / 2, fill);
            float fraction = (i + 1f) / (count + 1f);
            float band = Math.Abs(fraction - .5f) * 2;
            // Three measured audio bands are interpolated; these are not invented FFT bins.
            float bass = Math.Max(0, 1 - band * 2), treble = Math.Max(0, band * 2 - 1), mid = 1 - bass - treble;
            string energy = $"(s.Bass*{F(bass)}+s.Mid*{F(mid)}+s.Treble*{F(treble)})";
            float contour = .72f + .28f * MathF.Sin(i * .7f);
            // 高度与位置同源：柱子始终从同一条基线长出来（wave 模式从中心对称长）。
            string height = $"(Max(0.03,{energy}*{F(contour)})*Min(s.Height*0.48,100))";
            Bind(Geometry(bar), "Size", $"Vector2({F(width)},{height})");
            Bind(Geometry(bar), "Offset", wave
                ? $"Vector2(s.Width*{F(fraction)}-{F(width / 2)},s.Height*0.52-{height}/2)"
                : $"Vector2(s.Width*{F(fraction)}-{F(width / 2)},s.Height*0.88-{height})");
            Bind(bar, "Opacity", $"0.10+{energy}*0.78");
        }
    }

    private void BuildBass()
    {
        var stroke = C.CreateColorBrush(MusicColor);
        for (int i = 0; i < 3; i++)
        {
            var geometry = C.CreateEllipseGeometry();
            geometry.Radius = new Vector2(48);
            var ring = AddShape(geometry, null, stroke, 2);
            ring.Opacity = 0;
            Bind(ring, "Offset", "Vector3(s.Width*0.25-48,s.Height*0.45-48,0)");
            _beatRings.Add(geometry);
        }
        var coreGeometry = C.CreateEllipseGeometry();
        coreGeometry.Radius = new Vector2(27);
        var core = AddShape(coreGeometry, null, stroke, 3);
        Bind(core, "Offset", "Vector3(s.Width*0.25-27,s.Height*0.45-27,0)");
        Bind(coreGeometry, "Radius", "Vector2(27*(0.75+s.Bass*0.6))");
        Bind(core, "Opacity", "0.08+s.Bass*0.85");
    }

    private void FireBeat(float strength)
    {
        if (_beatRings.Count == 0) return;
        // 半径而不是缩放：描边粗细保持 2px 不被一起放大。
        int slot = _ringIndex++ % _beatRings.Count;
        var geometry = _beatRings[slot];
        geometry.StopAnimation("Radius");
        geometry.Radius = new Vector2(29);
        var ring = _parts[slot];
        ring.StopAnimation("Opacity"); ring.Opacity = strength;
        using var grow = C.CreateVector2KeyFrameAnimation();
        grow.Duration = Motion.Duration(760);
        grow.InsertExpressionKeyFrame(0, "this.StartingValue");
        grow.InsertKeyFrame(1, new Vector2(120), Motion.Ease(C));
        geometry.StartAnimation("Radius", grow);
        Motion.Scalar(ring, "Opacity", 0, 760);
    }

    private void BuildCharge()
    {
        var color = ChargeColor;
        var solid = C.CreateColorBrush(color);
        // A recognisable laptop is the receiving end of every charging effect.
        var computer = new FontIcon { Glyph = "\uE7F4", FontSize = 28, Width = 36, Height = 36, Foreground = new SolidColorBrush(color) };
        _glyphs.Add(computer); _host.Children.Add(computer);
        ElementCompositionPreview.SetIsTranslationEnabled(computer, true);
        var device = Motion.Visual(computer);
        device.Properties.InsertVector3("Translation", Vector3.Zero);
        Bind(device, "Translation", "Vector3(s.Width*s.TargetX-18,s.Height*s.TargetY-18,0)");
        device.Opacity = 1;
        using var clock = C.CreateScalarKeyFrameAnimation();
        clock.Duration = TimeSpan.FromHours(24); clock.IterationBehavior = AnimationIterationBehavior.Forever;
        clock.InsertKeyFrame(0, 0); clock.InsertKeyFrame(1, 86400);
        _state!.StartAnimation("Clock", clock);

        int count = _mode == "circuit" ? 12 : _mode == "chargepulse" ? 5 : 9;
        for (int i = 0; i < count; i++)
        {
            var trail = C.CreateLinearGradientBrush();
            trail.StartPoint = new Vector2(0, .5f); trail.EndPoint = new Vector2(1, .5f);
            trail.ColorStops.Add(C.CreateColorGradientStop(0, Color.FromArgb(0, color.R, color.G, color.B)));
            trail.ColorStops.Add(C.CreateColorGradientStop(.65f, color));
            trail.ColorStops.Add(C.CreateColorGradientStop(1, ActualTheme == ElementTheme.Light ? color : Color.FromArgb(255, 220, 255, 230)));
            float width = _mode == "chargepulse" ? 5 : _mode == "beam" ? 30 : 15;
            float height = _mode == "beam" ? 3 : 2.5f;
            var energy = AddBar(width, height / 2, trail);
            string phase = $"(s.Clock*0.65+{F(i / (float)count)})";
            // Frac is continuous along each trajectory; opacity hides the wrap at the emitter.
            string p = $"({phase}-Floor({phase}))";
            float lane = (i % 3 - 1) * 12;
            string targetX = "s.Width*s.TargetX-18", targetY = "s.Height*s.TargetY";
            string sourceX = "Max(0,s.Width*s.TargetX-Min(s.Width*0.6,160))";
            Bind(Geometry(energy), "Offset", _mode == "circuit"
                ? $"Vector2({sourceX}+({targetX}-{sourceX})*{p},{targetY}+{F(lane)}*(1-Min(1,{p}*2)))"
                : $"Vector2({sourceX}+({targetX}-{sourceX})*{p},{targetY}+{F(lane)}*(1-{p}))");
            Bind(energy, "Opacity", $"Min(1,{p}*8)*Min(1,(1-{p})*8)*(0.5+Min(s.Power,1)*0.5)");
        }

        var impactGeometry = C.CreateEllipseGeometry();
        impactGeometry.Radius = new Vector2(22);
        var halo = AddShape(impactGeometry, null, solid, 1.5f);
        Bind(halo, "Offset", "Vector3(s.Width*s.TargetX-22,s.Height*s.TargetY-22,0)");
        Bind(impactGeometry, "Radius", "Vector2(22*(1+0.12*Sin(s.Clock*6)))");
        Bind(halo, "Opacity", "0.2+0.18*Sin(s.Clock*6)");

        var screen = AddBar(19, 2, solid);
        Geometry<CompositionRoundedRectangleGeometry>(screen).Size = new Vector2(19, 11);
        Bind(Geometry(screen), "Offset", "Vector2(s.Width*s.TargetX-9.5,s.Height*s.TargetY-8)");
        Bind(screen, "Opacity", "0.14+0.10*(1+Sin(s.Clock*6))");
    }

    private static string F(float value) => value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
}
