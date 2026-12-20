using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VendorSyncAI.Desktop.Controls;

public partial class VoiceWaveOrbControl : UserControl
{
    public static readonly DependencyProperty OrbStateProperty = DependencyProperty.Register(
        nameof(OrbState), typeof(string), typeof(VoiceWaveOrbControl),
        new PropertyMetadata("idle", OnVisualChanged));

    public static readonly DependencyProperty AudioLevelProperty = DependencyProperty.Register(
        nameof(AudioLevel), typeof(double), typeof(VoiceWaveOrbControl),
        new PropertyMetadata(0d));

    public static readonly DependencyProperty InputLevelProperty = DependencyProperty.Register(
        nameof(InputLevel), typeof(double), typeof(VoiceWaveOrbControl),
        new PropertyMetadata(0d));

    private const double StageWidth = 360.0;
    private const double CenterY = 110.0;
    private const int SampleCount = 84;

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private Window? host;
    private bool hooked;
    private bool disposed;
    private double smoothedEnergy = 0.14;
    private double phase;
    private double lastTime;
    private string? appliedState;

    public VoiceWaveOrbControl()
    {
        InitializeComponent();
        ApplyPalette("idle");
        RenderFrame(0, 0.16);

        Loaded += OnLoaded;
        Unloaded += (_, _) => Detach();
        IsVisibleChanged += (_, _) => UpdateLoop();
    }

    internal bool IsAnimating => hooked;

    public string OrbState
    {
        get => (string)GetValue(OrbStateProperty);
        set => SetValue(OrbStateProperty, value);
    }

    public double AudioLevel
    {
        get => (double)GetValue(AudioLevelProperty);
        set => SetValue(AudioLevelProperty, value);
    }

    public double InputLevel
    {
        get => (double)GetValue(InputLevelProperty);
        set => SetValue(InputLevelProperty, value);
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs _)
    {
        var control = (VoiceWaveOrbControl)d;
        control.ApplyPalette(control.OrbState);
        control.UpdateLoop();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        host = Window.GetWindow(this);
        if (host != null) host.StateChanged += OnHostStateChanged;
        SystemParameters.StaticPropertyChanged += OnSystemPrefChanged;
        ApplyPalette(OrbState);
        UpdateLoop();
    }

    private void Detach()
    {
        SystemParameters.StaticPropertyChanged -= OnSystemPrefChanged;
        if (host != null) host.StateChanged -= OnHostStateChanged;
        host = null;
        UnhookRendering();
    }

    private void OnHostStateChanged(object? sender, EventArgs e) => UpdateLoop();

    private void OnSystemPrefChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(UpdateLoop);
    }

    private void UpdateLoop()
    {
        if (disposed) return;
        bool active = IsLoaded && IsVisible && host is { WindowState: not WindowState.Minimized };
        if (active)
        {
            if (!hooked)
            {
                lastTime = clock.Elapsed.TotalSeconds;
                CompositionTarget.Rendering += OnRenderTick;
                hooked = true;
            }
        }
        else
        {
            UnhookRendering();
        }
    }

    private void UnhookRendering()
    {
        if (!hooked) return;
        CompositionTarget.Rendering -= OnRenderTick;
        hooked = false;
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (disposed || !IsVisible)
        {
            UnhookRendering();
            return;
        }

        double now = clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - lastTime, 0.001, 0.05);
        lastTime = now;

        string state = OrbState ?? "idle";
        double targetEnergy = ComputeTargetEnergy(state, now);

        // Fast liquid attack, smooth graceful decay
        double blend = targetEnergy > smoothedEnergy ? Math.Min(1.0, dt * 14.0) : Math.Min(1.0, dt * 4.5);
        smoothedEnergy += (targetEnergy - smoothedEnergy) * blend;

        double speed = state switch
        {
            "speaking" => 4.2 + smoothedEnergy * 3.4,
            "listening" or "recording" => 3.2 + smoothedEnergy * 3.8,
            "thinking" or "executing" => 4.8,
            "muted" => 0.45,
            _ => 1.55
        };

        phase += dt * speed;
        RenderFrame(phase, smoothedEnergy);
    }

    private double ComputeTargetEnergy(string state, double now)
    {
        if (state == "muted") return 0.03;

        double rawAudio = double.IsFinite(AudioLevel) ? Math.Clamp(AudioLevel, 0, 1) : 0;
        double rawInput = double.IsFinite(InputLevel) ? Math.Clamp(InputLevel, 0, 1) : 0;

        double mic = Math.Max(Math.Sqrt(rawAudio), rawInput * 0.92);
        double idleBreath = 0.14 + 0.055 * Math.Sin(now * 2.1);

        return state switch
        {
            "listening" or "recording" => Math.Clamp(Math.Max(idleBreath + 0.10, 0.18 + mic * 0.85), 0.12, 1.0),
            "speaking" => Math.Clamp(Math.Max(idleBreath + 0.22 + 0.14 * Math.Abs(Math.Sin(now * 5.2)), 0.26 + Math.Sqrt(rawAudio) * 0.78), 0.20, 1.0),
            "thinking" or "executing" => 0.28 + 0.12 * Math.Sin(now * 3.8),
            "approval" => 0.26 + 0.10 * Math.Sin(now * 2.8),
            "alert" => 0.22 + 0.14 * Math.Abs(Math.Sin(now * 4.5)),
            _ => idleBreath
        };
    }

    private void RenderFrame(double t, double energy)
    {
        bool muted = OrbState == "muted";
        double waveAmp = muted ? 2.5 : 8.0 + energy * 46.0;

        WaveFront.Data = BuildWave(t, waveAmp, 2.35, 0.0, 0.55);
        WaveMid.Data = BuildWave(t * 0.84 + 1.4, waveAmp * 0.76, 1.85, 0.7, 0.35);
        WaveBack.Data = BuildWave(t * 1.18 + 2.8, waveAmp * 0.54, 3.10, -0.6, 0.45);
        WaveGlow.Data = WaveFront.Data;

        // Centered glowing circle and concentric pulse rings breathe in sync
        double orbScale = 1.0 + (muted ? 0.0 : energy * 0.115 + 0.015 * Math.Sin(t * 1.4));
        OrbScale.ScaleX = OrbScale.ScaleY = orbScale;

        double innerScale = 1.0 + (muted ? 0.0 : energy * 0.24 + 0.03 * Math.Sin(t * 1.8));
        InnerRingScale.ScaleX = InnerRingScale.ScaleY = innerScale;
        InnerPulseRing.Opacity = muted ? 0.16 : Math.Clamp(0.28 + energy * 0.42, 0.24, 0.72);

        double outerScale = 1.0 + (muted ? 0.0 : energy * 0.36 + 0.045 * Math.Sin(t * 1.2 + 0.9));
        OuterRingScale.ScaleX = OuterRingScale.ScaleY = outerScale;
        OuterPulseRing.Opacity = muted ? 0.10 : Math.Clamp(0.16 + energy * 0.34, 0.12, 0.52);

        double glowScale = 0.92 + energy * 0.30;
        GlowScale.ScaleX = GlowScale.ScaleY = glowScale;
        AmbientGlow.Opacity = muted ? 0.25 : Math.Clamp(0.55 + energy * 0.45, 0.5, 1.0);
        CenterOrb.Opacity = muted ? 0.62 : 1.0;
    }

    private static Geometry BuildWave(double t, double amplitude, double freq, double harmonicPhase, double secondaryMix)
    {
        var geo = new StreamGeometry();
        using var ctx = geo.Open();
        for (int i = 0; i <= SampleCount; i++)
        {
            double u = (double)i / SampleCount; // 0..1 across width
            double x = u * StageWidth;

            // Smooth raised-cosine envelope so waves taper gracefully to zero at both ends
            double edge = Math.Sin(u * Math.PI);
            double envelope = Math.Pow(edge, 1.65);

            // Organic compound vertical displacement (moves smoothly up and down)
            double angle = (u - 0.5) * Math.Tau * freq;
            double primary = Math.Sin(angle - t);
            double secondary = Math.Sin(angle * 1.72 + t * 1.37 + harmonicPhase);
            double tertiary = Math.Cos(angle * 0.65 - t * 0.78);
            double y = CenterY + envelope * amplitude * (primary * (1.0 - secondaryMix * 0.45) + secondary * secondaryMix * 0.45 + tertiary * 0.18);

            var pt = new Point(x, y);
            if (i == 0) ctx.BeginFigure(pt, false, false);
            else ctx.LineTo(pt, true, true);
        }
        geo.Freeze();
        return geo;
    }

    private void ApplyPalette(string? state)
    {
        if (appliedState == state || OrbCoreMain == null) return;
        appliedState = state;

        var (main, light, deep, wave) = state switch
        {
            "speaking" => (
                Color.FromRgb(45, 212, 160),   // luminous emerald-teal
                Color.FromRgb(186, 255, 233),
                Color.FromRgb(12, 92, 74),
                Color.FromRgb(52, 211, 153)),
            "listening" or "recording" => (
                Color.FromRgb(91, 75, 255),    // vibrant electric indigo #5B4BFF
                Color.FromRgb(210, 204, 255),
                Color.FromRgb(34, 22, 148),
                Color.FromRgb(124, 109, 255)),
            "thinking" or "executing" => (
                Color.FromRgb(139, 92, 246),   // glowing violet
                Color.FromRgb(224, 208, 255),
                Color.FromRgb(56, 25, 130),
                Color.FromRgb(167, 139, 250)),
            "approval" => (
                Color.FromRgb(245, 158, 11),   // warm amber
                Color.FromRgb(255, 233, 184),
                Color.FromRgb(120, 62, 6),
                Color.FromRgb(251, 191, 36)),
            "alert" => (
                Color.FromRgb(244, 63, 94),    // soft rose
                Color.FromRgb(255, 200, 212),
                Color.FromRgb(118, 18, 38),
                Color.FromRgb(251, 113, 133)),
            "muted" => (
                Color.FromRgb(71, 85, 105),    // quiet slate
                Color.FromRgb(148, 163, 184),
                Color.FromRgb(24, 32, 48),
                Color.FromRgb(100, 116, 139)),
            _ => (
                Color.FromRgb(91, 75, 255),    // idle electric indigo #5B4BFF
                Color.FromRgb(200, 194, 255),
                Color.FromRgb(36, 24, 138),
                Color.FromRgb(124, 109, 255))
        };

        OrbCoreMain.Color = main;
        OrbCoreLight.Color = light;
        OrbCoreDeep.Color = deep;
        OrbEdgeColor.Color = Color.FromArgb(120, wave.R, wave.G, wave.B);
        OrbRimGlow.Color = Color.FromArgb(92, main.R, main.G, main.B);
        GlowInner.Color = Color.FromArgb(110, main.R, main.G, main.B);
        GlowMid.Color = Color.FromArgb(46, main.R, main.G, main.B);
        OuterRingStroke.Color = wave;
        InnerRingStroke.Color = light;

        WaveGlowColorA.Color = main;
        WaveGlowColorB.Color = light;
        WaveGlowColorC.Color = main;
        WaveBackColor.Color = wave;
        WaveMidColorA.Color = main;
        WaveMidColorB.Color = light;
        WaveMidColorC.Color = main;
        WaveFrontColorA.Color = wave;
        WaveFrontColorB.Color = Color.FromRgb(255, 255, 255);
        WaveFrontColorC.Color = wave;
    }

    internal void DisposeHost()
    {
        disposed = true;
        Detach();
    }
}
