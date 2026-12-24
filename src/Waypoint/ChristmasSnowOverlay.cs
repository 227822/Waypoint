using System.Windows;
using System.Windows.Media;

namespace Waypoint;

/// <summary>
/// Purely visual, click-through layered snowfall overlay with subtle top-corner frost wisps and a smooth bottom fade.
/// Hooks <see cref="CompositionTarget.Rendering"/> only while active and motion is enabled; renders a single static frame
/// under reduced motion and collapses completely with zero idle cost when inactive.
/// </summary>
public sealed class ChristmasSnowOverlay : FrameworkElement
{
    const int BokehCount = 42;
    const int MediumCount = 48;
    const int ForegroundCount = 14;
    const int TotalFlakes = BokehCount + MediumCount + ForegroundCount;
    const double BottomFadeHeight = 52.0;

    static readonly StreamGeometry StarFlakeGeometry = CreateStarFlakeGeometry();
    static readonly StreamGeometry DendriteFlakeGeometry = CreateDendriteFlakeGeometry();

    struct Flake
    {
        public double X;          // Normalized [0, 1]
        public double Y;          // Normalized [0, 1]
        public double Size;       // Radius in DIPs
        public double Speed;      // Fall speed in DIPs/sec
        public double SwayAmp;    // Horizontal sway amplitude in DIPs
        public double SwayFreq;   // Horizontal sway frequency in rad/sec
        public double Phase;      // Sway / tumble / twinkle phase
        public double Angle;      // Rotation in degrees (foreground crystals)
        public double Spin;       // Rotation speed in deg/sec
        public double Opacity;    // Individual flake opacity weight [0.35, 1.0]
        public byte Layer;        // 0 = bokeh, 1 = medium, 2 = foreground crystal
        public byte Variant;      // Geometry/brush variant
        public MatrixTransform? Transform;
    }

    readonly Flake[] _flakes = new Flake[TotalFlakes];

    bool _active;
    bool _hooked;
    bool _paletteReady;
    double _time;
    TimeSpan? _lastRenderingTime;

    double _cachedW;
    double _cachedH;
    StreamGeometry? _frostLinesLeft;
    StreamGeometry? _frostLinesRight;

    // Cached palette brushes and pens (frozen, zero per-frame allocations)
    Brush _bokehBrush = Brushes.Transparent;
    Brush _bokehAltBrush = Brushes.Transparent;
    Brush[] _mediumHaloBrushes = [];
    Brush[] _mediumCoreBrushes = [];
    Pen[] _crystalOuterPens = [];
    Pen[] _crystalInnerPens = [];
    Brush? _cornerMistBrush;
    Pen? _frostLinePen;

    static bool IsReducedMotion => Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation;

    public ChristmasSnowOverlay()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;

        GenerateFlakes();
        RefreshPalette();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void SetActive(bool active)
    {
        if (_active == active)
        {
            UpdateRenderingHook();
            return;
        }

        _active = active;
        _lastRenderingTime = null;

        if (!_active)
        {
            DetachRendering();
            Visibility = Visibility.Collapsed;
            InvalidateVisual();
            return;
        }

        if (!_paletteReady)
            RefreshPalette();

        if (_time <= 0)
            _time = 2.4;

        Visibility = Visibility.Visible;
        UpdateRenderingHook();
        InvalidateVisual();
    }

    public void RefreshPalette()
    {
        bool isDark = Theme.IsDark;
        _paletteReady = true;

        if (isDark)
        {
            _bokehBrush = FrozenRadial(
                Color.FromArgb(78, 240, 249, 255),
                Color.FromArgb(38, 165, 224, 255),
                Color.FromArgb(0, 120, 200, 255));
            _bokehAltBrush = FrozenRadial(
                Color.FromArgb(66, 205, 242, 255),
                Color.FromArgb(28, 130, 210, 255),
                Color.FromArgb(0, 110, 190, 255));

            _mediumHaloBrushes = OpacityBrushes(Color.FromRgb(140, 218, 255), [14, 22, 32, 42]);
            _mediumCoreBrushes = OpacityBrushes(Color.FromRgb(246, 252, 255), [58, 82, 108, 130]);

            _crystalOuterPens = OpacityPens(Color.FromRgb(138, 222, 255), [14, 24, 34], 0.28);
            _crystalInnerPens = OpacityPens(Color.FromRgb(234, 247, 255), [54, 82, 110], 0.11);

            _cornerMistBrush = FrozenRadialAt(
                Color.FromArgb(46, 186, 232, 255),
                Color.FromArgb(17, 132, 202, 245),
                Color.FromArgb(0, 100, 180, 235));
            _frostLinePen = FrozenPen(Color.FromArgb(42, 204, 240, 255), 0.9);
        }
        else
        {
            // Light themes: filled cool sky-ice radial puffs darkest at the center and fading outward to alpha 0,
            // so snow reads as soft solid flakes on white pages with zero bubble-ring artifact (and still glows on the dark sidebar).
            _bokehBrush = FrozenRadial(
                Color.FromArgb(40, 146, 192, 230),
                Color.FromArgb(18, 174, 210, 238),
                Color.FromArgb(0, 200, 226, 246));
            _bokehAltBrush = FrozenRadial(
                Color.FromArgb(32, 158, 198, 232),
                Color.FromArgb(14, 182, 214, 240),
                Color.FromArgb(0, 206, 228, 248));

            _mediumHaloBrushes = RadialOpacityBrushes(
                Color.FromRgb(146, 192, 230),
                Color.FromRgb(182, 214, 240),
                [14, 20, 28, 36]);
            _mediumCoreBrushes = RadialOpacityBrushes(
                Color.FromRgb(126, 178, 222),
                Color.FromRgb(176, 212, 240),
                [60, 76, 92, 108]);

            _crystalOuterPens = OpacityPens(Color.FromRgb(104, 158, 204), [36, 54, 74], 0.30);
            _crystalInnerPens = OpacityPens(Color.FromRgb(234, 246, 255), [64, 92, 118], 0.12);

            _cornerMistBrush = FrozenRadialAt(
                Color.FromArgb(52, 136, 184, 224),
                Color.FromArgb(20, 164, 204, 236),
                Color.FromArgb(0, 188, 218, 244));
            _frostLinePen = FrozenPen(Color.FromArgb(56, 96, 148, 194), 0.95);
        }

        UpdateRenderingHook();
        if (_active)
            InvalidateVisual();
    }

    void OnLoaded(object sender, RoutedEventArgs e) => UpdateRenderingHook();
    void OnUnloaded(object sender, RoutedEventArgs e) => DetachRendering();

    void UpdateRenderingHook()
    {
        if (_active && IsLoaded && !IsReducedMotion)
        {
            if (!_hooked)
            {
                _lastRenderingTime = null;
                CompositionTarget.Rendering += OnRendering;
                _hooked = true;
            }
        }
        else
        {
            DetachRendering();
        }
    }

    void DetachRendering()
    {
        if (!_hooked) return;
        CompositionTarget.Rendering -= OnRendering;
        _hooked = false;
        _lastRenderingTime = null;
    }

    void OnRendering(object? sender, EventArgs e)
    {
        if (!_active || IsReducedMotion)
        {
            DetachRendering();
            return;
        }

        double dt = 1.0 / 60.0;
        if (e is RenderingEventArgs args)
        {
            if (_lastRenderingTime is TimeSpan prev)
            {
                dt = (args.RenderingTime - prev).TotalSeconds;
                if (dt <= 0) return;
            }
            _lastRenderingTime = args.RenderingTime;
        }

        dt = Math.Clamp(dt, 0.0, 0.05);
        _time += dt;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        double invW = 1.0 / w;
        double invH = 1.0 / h;
        double breeze = Math.Sin(_time * 0.22) * 14.0 + Math.Sin(_time * 0.53 + 1.1) * 6.0;

        for (int i = 0; i < _flakes.Length; i++)
        {
            ref Flake f = ref _flakes[i];
            double layerWind = f.Layer switch
            {
                0 => 0.35,
                1 => 0.72,
                _ => 1.15,
            };

            double vx = breeze * layerWind + Math.Sin(_time * f.SwayFreq + f.Phase) * f.SwayAmp;
            f.X += vx * dt * invW;
            f.Y += f.Speed * dt * invH;

            if (f.Layer == 2)
                f.Angle += f.Spin * dt;

            if (f.Y > 1.04)
            {
                f.Y = -0.04;
                f.X = Wrap01(f.X + Math.Sin(f.Phase + _time * 0.7) * 0.08);
            }
            if (f.X < -0.04) f.X += 1.08;
            else if (f.X > 1.04) f.X -= 1.08;
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_active) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        EnsureSizeGeometry(w, h);

        // 1. Subtle top-corner frost vignette wisps
        DrawCornerFrost(dc, w, h);

        // 2. Distant bokeh layer
        for (int i = 0; i < BokehCount; i++)
        {
            ref readonly Flake f = ref _flakes[i];
            double x = f.X * w;
            double y = f.Y * h;
            double fade = BottomFade(y, h);
            if (fade <= 0.02) continue;

            double shimmer = 0.85 + 0.15 * Math.Sin(_time * 1.1 + f.Phase);
            double r = f.Size * shimmer;
            bool pushedFade = fade < 0.999;
            if (pushedFade) dc.PushOpacity(fade);
            dc.DrawEllipse(f.Variant == 0 ? _bokehBrush : _bokehAltBrush, null, new Point(x, y), r, r);
            if (pushedFade) dc.Pop();
        }

        // 3. Medium tumbling flakes
        int medEnd = BokehCount + MediumCount;
        for (int i = BokehCount; i < medEnd; i++)
        {
            ref readonly Flake f = ref _flakes[i];
            double x = f.X * w;
            double y = f.Y * h;
            double fade = BottomFade(y, h);
            if (fade <= 0.02) continue;

            double r = f.Size;
            double tumble = 0.74 + 0.26 * Math.Abs(Math.Cos(_time * f.SwayFreq * 1.3 + f.Phase));
            int bucket = Math.Clamp((int)(f.Opacity * _mediumCoreBrushes.Length), 0, _mediumCoreBrushes.Length - 1);

            double haloR = r * 1.65;
            bool pushedFade = fade < 0.999;
            if (pushedFade) dc.PushOpacity(fade);
            dc.DrawEllipse(_mediumHaloBrushes[bucket], null, new Point(x, y), haloR, haloR * (0.85 + 0.15 * tumble));
            dc.DrawEllipse(_mediumCoreBrushes[bucket], null, new Point(x, y), r, r * tumble);
            if (pushedFade) dc.Pop();
        }

        // 4. Foreground geometric 6-pointed crystalline snowflakes
        for (int i = medEnd; i < _flakes.Length; i++)
        {
            ref Flake f = ref _flakes[i];
            double x = f.X * w;
            double y = f.Y * h;
            double fade = BottomFade(y, h);
            if (fade <= 0.02) continue;

            double rad = f.Angle * (Math.PI / 180.0);
            double cos = Math.Cos(rad) * f.Size;
            double sin = Math.Sin(rad) * f.Size;

            MatrixTransform transform = f.Transform!;
            transform.Matrix = new Matrix(cos, sin, -sin, cos, x, y);

            StreamGeometry geom = f.Variant == 0 ? StarFlakeGeometry : DendriteFlakeGeometry;
            int outerIdx = Math.Clamp((int)(f.Opacity * _crystalOuterPens.Length), 0, _crystalOuterPens.Length - 1);
            int innerIdx = Math.Clamp((int)(f.Opacity * _crystalInnerPens.Length), 0, _crystalInnerPens.Length - 1);

            bool pushedFade = fade < 0.999;
            if (pushedFade) dc.PushOpacity(fade);
            dc.PushTransform(transform);
            dc.DrawGeometry(null, _crystalOuterPens[outerIdx], geom);
            dc.DrawGeometry(null, _crystalInnerPens[innerIdx], geom);
            dc.Pop();
            if (pushedFade) dc.Pop();
        }
    }

    static double BottomFade(double y, double h)
    {
        double remaining = h - y;
        if (remaining >= BottomFadeHeight) return 1.0;
        if (remaining <= 0.0) return 0.0;
        double t = remaining / BottomFadeHeight;
        return t * t * (3.0 - 2.0 * t);
    }

    void DrawCornerFrost(DrawingContext dc, double w, double h)
    {
        double mistR = Math.Clamp(Math.Min(w, h) * 0.24, 110, 210);
        if (_cornerMistBrush is not null)
        {
            dc.DrawEllipse(_cornerMistBrush, null, new Point(0, 0), mistR, mistR * 0.68);
            dc.DrawEllipse(_cornerMistBrush, null, new Point(w, 0), mistR, mistR * 0.68);
        }

        if (_frostLinePen is not null)
        {
            if (_frostLinesLeft is not null)
                dc.DrawGeometry(null, _frostLinePen, _frostLinesLeft);
            if (_frostLinesRight is not null)
                dc.DrawGeometry(null, _frostLinePen, _frostLinesRight);
        }
    }

    void EnsureSizeGeometry(double w, double h)
    {
        if (Math.Abs(_cachedW - w) < 0.5 && Math.Abs(_cachedH - h) < 0.5 && _frostLinesLeft is not null)
            return;

        _cachedW = w;
        _cachedH = h;

        _frostLinesLeft = BuildCornerFrostLines(0, 1);
        _frostLinesRight = BuildCornerFrostLines(w, -1);
    }

    static StreamGeometry BuildCornerFrostLines(double originX, double dir)
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext ctx = g.Open())
        {
            // Gentle fern-like ice tendrils tucked tightly into the top corner
            ctx.BeginFigure(new Point(originX, 2), false, false);
            ctx.QuadraticBezierTo(new Point(originX + dir * 28, 8), new Point(originX + dir * 56, 20), true, false);

            ctx.BeginFigure(new Point(originX + dir * 18, 7), false, false);
            ctx.LineTo(new Point(originX + dir * 26, 17), true, false);

            ctx.BeginFigure(new Point(originX + dir * 34, 12), false, false);
            ctx.LineTo(new Point(originX + dir * 40, 23), true, false);

            ctx.BeginFigure(new Point(originX, 16), false, false);
            ctx.QuadraticBezierTo(new Point(originX + dir * 14, 28), new Point(originX + dir * 26, 48), true, false);

            ctx.BeginFigure(new Point(originX + dir * 10, 26), false, false);
            ctx.LineTo(new Point(originX + dir * 22, 30), true, false);

            ctx.BeginFigure(new Point(originX + dir * 16, 36), false, false);
            ctx.LineTo(new Point(originX + dir * 28, 39), true, false);
        }
        g.Freeze();
        return g;
    }

    void GenerateFlakes()
    {
        var rng = new Random(20261225);
        int idx = 0;

        for (int i = 0; i < BokehCount; i++, idx++)
        {
            _flakes[idx] = new Flake
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                Size = 2.4 + rng.NextDouble() * 3.0,
                Speed = 14.0 + rng.NextDouble() * 14.0,
                SwayAmp = 4.0 + rng.NextDouble() * 8.0,
                SwayFreq = 0.45 + rng.NextDouble() * 0.45,
                Phase = rng.NextDouble() * Math.PI * 2.0,
                Opacity = 0.4 + rng.NextDouble() * 0.6,
                Layer = 0,
                Variant = (byte)(i % 2),
            };
        }

        for (int i = 0; i < MediumCount; i++, idx++)
        {
            _flakes[idx] = new Flake
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                Size = 1.5 + rng.NextDouble() * 1.9,
                Speed = 30.0 + rng.NextDouble() * 26.0,
                SwayAmp = 10.0 + rng.NextDouble() * 14.0,
                SwayFreq = 0.75 + rng.NextDouble() * 0.85,
                Phase = rng.NextDouble() * Math.PI * 2.0,
                Opacity = 0.35 + rng.NextDouble() * 0.65,
                Layer = 1,
                Variant = (byte)(i % 2),
            };
        }

        for (int i = 0; i < ForegroundCount; i++, idx++)
        {
            _flakes[idx] = new Flake
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                Size = 5.5 + rng.NextDouble() * 5.8,
                Speed = 42.0 + rng.NextDouble() * 30.0,
                SwayAmp = 16.0 + rng.NextDouble() * 20.0,
                SwayFreq = 0.55 + rng.NextDouble() * 0.65,
                Phase = rng.NextDouble() * Math.PI * 2.0,
                Angle = rng.NextDouble() * 360.0,
                Spin = (rng.NextDouble() * 2.0 - 1.0) * 34.0,
                Opacity = 0.45 + rng.NextDouble() * 0.55,
                Layer = 2,
                Variant = (byte)(i % 2),
                Transform = new MatrixTransform(),
            };
        }
    }

    static StreamGeometry CreateStarFlakeGeometry()
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext ctx = g.Open())
        {
            for (int arm = 0; arm < 6; arm++)
            {
                double a = arm * Math.PI / 3.0;
                double ca = Math.Cos(a), sa = Math.Sin(a);
                ctx.BeginFigure(new Point(0, 0), false, false);
                ctx.LineTo(new Point(ca, sa), true, false);

                // Side chevrons at 0.58 radius
                double bx = ca * 0.58, by = sa * 0.58;
                double a1 = a + 0.72, a2 = a - 0.72;
                ctx.BeginFigure(new Point(bx, by), false, false);
                ctx.LineTo(new Point(bx + Math.Cos(a1) * 0.34, by + Math.Sin(a1) * 0.34), true, false);
                ctx.BeginFigure(new Point(bx, by), false, false);
                ctx.LineTo(new Point(bx + Math.Cos(a2) * 0.34, by + Math.Sin(a2) * 0.34), true, false);
            }
        }
        g.Freeze();
        return g;
    }

    static StreamGeometry CreateDendriteFlakeGeometry()
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext ctx = g.Open())
        {
            // Inner hexagon
            for (int arm = 0; arm < 6; arm++)
            {
                double a = arm * Math.PI / 3.0;
                var p = new Point(Math.Cos(a) * 0.34, Math.Sin(a) * 0.34);
                if (arm == 0) ctx.BeginFigure(p, false, true);
                else ctx.LineTo(p, true, false);
            }

            // 6 rays with double tiny barbs
            for (int arm = 0; arm < 6; arm++)
            {
                double a = arm * Math.PI / 3.0;
                double ca = Math.Cos(a), sa = Math.Sin(a);
                ctx.BeginFigure(new Point(ca * 0.22, sa * 0.22), false, false);
                ctx.LineTo(new Point(ca, sa), true, false);

                double bx = ca * 0.68, by = sa * 0.68;
                double a1 = a + 0.85, a2 = a - 0.85;
                ctx.BeginFigure(new Point(bx, by), false, false);
                ctx.LineTo(new Point(bx + Math.Cos(a1) * 0.24, by + Math.Sin(a1) * 0.24), true, false);
                ctx.BeginFigure(new Point(bx, by), false, false);
                ctx.LineTo(new Point(bx + Math.Cos(a2) * 0.24, by + Math.Sin(a2) * 0.24), true, false);
            }
        }
        g.Freeze();
        return g;
    }

    static double Wrap01(double value)
    {
        double r = value % 1.0;
        return r < 0 ? r + 1.0 : r;
    }

    static Brush[] RadialOpacityBrushes(Color innerRgb, Color midRgb, byte[] alphas)
    {
        var list = new Brush[alphas.Length];
        for (int i = 0; i < alphas.Length; i++)
        {
            byte a = alphas[i];
            list[i] = FrozenRadial(
                Color.FromArgb(a, innerRgb.R, innerRgb.G, innerRgb.B),
                Color.FromArgb((byte)(a * 5 / 10), midRgb.R, midRgb.G, midRgb.B),
                Color.FromArgb(0, midRgb.R, midRgb.G, midRgb.B));
        }
        return list;
    }

    static Brush[] OpacityBrushes(Color rgb, byte[] alphas)
    {
        var list = new Brush[alphas.Length];
        for (int i = 0; i < alphas.Length; i++)
        {
            var b = new SolidColorBrush(Color.FromArgb(alphas[i], rgb.R, rgb.G, rgb.B));
            b.Freeze();
            list[i] = b;
        }
        return list;
    }

    static Pen[] OpacityPens(Color rgb, byte[] alphas, double thickness)
    {
        var list = new Pen[alphas.Length];
        for (int i = 0; i < alphas.Length; i++)
        {
            var b = new SolidColorBrush(Color.FromArgb(alphas[i], rgb.R, rgb.G, rgb.B));
            b.Freeze();
            var p = new Pen(b, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            p.Freeze();
            list[i] = p;
        }
        return list;
    }

    static Pen FrozenPen(Color color, double thickness)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        var p = new Pen(b, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        p.Freeze();
        return p;
    }

    static Brush FrozenRadial(Color inner, Color mid, Color outer)
    {
        var b = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            GradientStops =
            [
                new GradientStop(inner, 0.0),
                new GradientStop(mid, 0.45),
                new GradientStop(outer, 1.0),
            ],
        };
        b.Freeze();
        return b;
    }

    static Brush FrozenRadialAt(Color inner, Color mid, Color outer)
    {
        var b = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            GradientStops =
            [
                new GradientStop(inner, 0.0),
                new GradientStop(mid, 0.42),
                new GradientStop(outer, 1.0),
            ],
        };
        b.Freeze();
        return b;
    }
}
