using System.Windows;
using System.Windows.Media;

namespace Waypoint;

/// <summary>
/// Purely visual, click-through layered snowfall overlay with subtle top-corner frost wisps, clean bottom fade,
/// interactive cursor wind wake, subtle sparkle trail, and click snow-bursts.
/// Hooks <see cref="CompositionTarget.Rendering"/> only while active and motion is enabled; renders a single static frame
/// under reduced motion and collapses completely with zero idle cost when inactive.
/// </summary>
public sealed class ChristmasSnowOverlay : FrameworkElement
{
    const int BokehCount = 42;
    const int MediumCount = 48;
    const int ForegroundCount = 14;
    const int TotalFlakes = BokehCount + MediumCount + ForegroundCount;
    const int TrailPoolSize = 72;
    const int BurstPoolSize = 64;
    const double BottomFadeHeight = 52.0;

    static readonly StreamGeometry StarFlakeGeometry = CreateStarFlakeGeometry();
    static readonly StreamGeometry DendriteFlakeGeometry = CreateDendriteFlakeGeometry();
    static readonly StreamGeometry GlintStarGeometry = CreateGlintGeometry();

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
        public double Vx;         // Interactive wind impulse X (DIPs/sec)
        public double Vy;         // Interactive wind impulse Y (DIPs/sec)
        public double ExtraSpin;  // Interactive spin impulse (deg/sec)
        public byte Layer;        // 0 = bokeh, 1 = medium, 2 = foreground crystal
        public byte Variant;      // Geometry/brush variant
        public MatrixTransform? Transform;
    }

    struct Sparkle
    {
        public bool Active;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Age;
        public double Life;
        public double Size;
        public double Angle;
        public double Spin;
        public byte Kind;         // 0 = ice mote, 1 = gold mote, 2 = mini snowflake, 3 = gold star
        public MatrixTransform Transform;
    }

    readonly Flake[] _flakes = new Flake[TotalFlakes];
    readonly Sparkle[] _trail = new Sparkle[TrailPoolSize];
    readonly Sparkle[] _burst = new Sparkle[BurstPoolSize];
    readonly Random _fxRng = new(20261224);

    int _trailCursor;
    int _burstCursor;
    double _trailDistAccum;
    Point _lastTrailPos;
    bool _hasLastTrailPos;

    bool _pointerActive;
    Point _pointerPos;
    Vector _pointerVel;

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

    // Interactive trail & burst brushes/pens (frozen, harmonized with Midnight Evergreen & Snowy Alpine)
    Brush _iceMoteBrush = Brushes.Transparent;
    Brush _goldMoteBrush = Brushes.Transparent;
    Brush _goldStarBrush = Brushes.Transparent;
    Pen _miniFlakePen = new();

    static bool IsReducedMotion => Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation;

    public ChristmasSnowOverlay()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;

        GenerateFlakes();
        InitSparklePools();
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
        _pointerActive = false;
        _hasLastTrailPos = false;
        _trailDistAccum = 0;

        if (!_active)
        {
            DetachRendering();
            ClearParticles();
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
            // Midnight Evergreen & Candlelight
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

            _iceMoteBrush = FrozenRadial(
                Color.FromArgb(156, 238, 250, 255),
                Color.FromArgb(72, 148, 224, 255),
                Color.FromArgb(0, 110, 198, 245));
            _goldMoteBrush = FrozenRadial(
                Color.FromArgb(164, 255, 236, 182),
                Color.FromArgb(78, 230, 182, 85),
                Color.FromArgb(0, 210, 152, 64));
            _goldStarBrush = FrozenSolid(Color.FromArgb(204, 242, 202, 112));
            _miniFlakePen = FrozenPen(Color.FromArgb(174, 226, 246, 255), 0.95);
        }
        else
        {
            // Snowy Alpine Cabin & Holly: filled sky-ice radial puffs darkest at center fading smoothly to alpha 0
            // so snow reads as soft solid flakes on white surfaces with zero bubble-ring artifact.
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

            _iceMoteBrush = FrozenRadial(
                Color.FromArgb(148, 104, 166, 214),
                Color.FromArgb(68, 148, 198, 232),
                Color.FromArgb(0, 190, 220, 242));
            _goldMoteBrush = FrozenRadial(
                Color.FromArgb(156, 196, 142, 42),
                Color.FromArgb(72, 220, 176, 86),
                Color.FromArgb(0, 236, 208, 140));
            _goldStarBrush = FrozenSolid(Color.FromArgb(196, 176, 122, 28));
            _miniFlakePen = FrozenPen(Color.FromArgb(164, 78, 138, 188), 1.0);
        }

        UpdateRenderingHook();
        if (_active)
            InvalidateVisual();
    }

    public void NotifyPointerMove(Point position, Vector velocity)
    {
        if (!_active || IsReducedMotion) return;

        // Clamp extreme teleport spikes
        double speed = velocity.Length;
        if (speed > 650.0)
            velocity *= 650.0 / speed;

        _pointerActive = true;
        _pointerPos = position;
        _pointerVel = velocity;

        if (!_hasLastTrailPos)
        {
            _lastTrailPos = position;
            _hasLastTrailPos = true;
            return;
        }

        double step = (position - _lastTrailPos).Length;
        _lastTrailPos = position;
        if (step > 140.0) return;

        _trailDistAccum += step;
        if (_trailDistAccum >= 11.0)
        {
            _trailDistAccum = 0;
            int count = speed > 260.0 ? 2 : 1;
            for (int i = 0; i < count; i++)
            {
                bool gold = _fxRng.NextDouble() < 0.34;
                ref Sparkle s = ref _trail[_trailCursor];
                _trailCursor = (_trailCursor + 1) % TrailPoolSize;

                s.Active = true;
                s.X = position.X + (_fxRng.NextDouble() * 2.0 - 1.0) * 6.0;
                s.Y = position.Y + (_fxRng.NextDouble() * 2.0 - 1.0) * 6.0;
                s.Vx = velocity.X * 0.08 + (_fxRng.NextDouble() * 2.0 - 1.0) * 14.0;
                s.Vy = velocity.Y * 0.06 - 6.0 + _fxRng.NextDouble() * 14.0;
                s.Age = 0;
                s.Life = 0.42 + _fxRng.NextDouble() * 0.16;
                s.Size = gold ? 2.4 + _fxRng.NextDouble() * 1.4 : 2.6 + _fxRng.NextDouble() * 1.8;
                s.Angle = _fxRng.NextDouble() * 360.0;
                s.Spin = (_fxRng.NextDouble() * 2.0 - 1.0) * 110.0;
                s.Kind = gold ? (byte)(_fxRng.NextDouble() < 0.35 ? 3 : 1) : (byte)0;
            }
        }
    }

    public void NotifyClick(Point position)
    {
        if (!_active || IsReducedMotion) return;

        // Subtle wind gust radiating from click point
        double w = ActualWidth;
        double h = ActualHeight;
        if (w > 1 && h > 1)
        {
            const double blastR = 135.0;
            const double blastR2 = blastR * blastR;
            for (int i = 0; i < _flakes.Length; i++)
            {
                ref Flake f = ref _flakes[i];
                double dx = f.X * w - position.X;
                double dy = f.Y * h - position.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 >= blastR2 || d2 < 1.0) continue;

                double d = Math.Sqrt(d2);
                double falloff = 1.0 - d / blastR;
                double push = (f.Layer switch { 0 => 65.0, 1 => 115.0, _ => 155.0 }) * falloff * falloff;
                f.Vx += (dx / d) * push;
                f.Vy += (dy / d) * push;
                if (f.Layer == 2)
                    f.ExtraSpin += (dx >= 0 ? 1.0 : -1.0) * 160.0 * falloff;
            }
        }

        // Radial puff: 16 icy/gold motes + 4 rotating mini snowflakes/stars
        const int moteCount = 16;
        const int starCount = 4;
        for (int i = 0; i < moteCount; i++)
        {
            double angle = (i / (double)moteCount) * Math.PI * 2.0 + (_fxRng.NextDouble() - 0.5) * 0.35;
            double spd = 65.0 + _fxRng.NextDouble() * 110.0;
            bool gold = i % 4 == 0;
            SpawnBurst(position, angle, spd, gold ? (byte)1 : (byte)0, 2.8 + _fxRng.NextDouble() * 2.4, 0.55 + _fxRng.NextDouble() * 0.25);
        }

        for (int i = 0; i < starCount; i++)
        {
            double angle = (i / (double)starCount) * Math.PI * 2.0 + _fxRng.NextDouble() * 0.9;
            double spd = 55.0 + _fxRng.NextDouble() * 85.0;
            byte kind = i % 2 == 0 ? (byte)2 : (byte)3;
            SpawnBurst(position, angle, spd, kind, kind == 2 ? 4.4 + _fxRng.NextDouble() * 2.0 : 3.4 + _fxRng.NextDouble() * 1.4, 0.65 + _fxRng.NextDouble() * 0.2);
        }
    }

    public void NotifyPointerLeave()
    {
        _pointerActive = false;
        _hasLastTrailPos = false;
        _trailDistAccum = 0;
        _pointerVel = default;
    }

    void SpawnBurst(Point origin, double angle, double speed, byte kind, double size, double life)
    {
        ref Sparkle s = ref _burst[_burstCursor];
        _burstCursor = (_burstCursor + 1) % BurstPoolSize;

        s.Active = true;
        s.X = origin.X;
        s.Y = origin.Y;
        s.Vx = Math.Cos(angle) * speed;
        s.Vy = Math.Sin(angle) * speed - 18.0;
        s.Age = 0;
        s.Life = life;
        s.Size = size;
        s.Angle = _fxRng.NextDouble() * 360.0;
        s.Spin = (_fxRng.NextDouble() * 2.0 - 1.0) * 190.0;
        s.Kind = kind;
    }

    void ClearParticles()
    {
        for (int i = 0; i < _trail.Length; i++) _trail[i].Active = false;
        for (int i = 0; i < _burst.Length; i++) _burst[i].Active = false;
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
        double damp = Math.Exp(-2.4 * dt);
        double spinDamp = Math.Exp(-2.2 * dt);

        const double wakeR = 112.0;
        const double wakeR2 = wakeR * wakeR;

        for (int i = 0; i < _flakes.Length; i++)
        {
            ref Flake f = ref _flakes[i];
            double layerWind = f.Layer switch
            {
                0 => 0.35,
                1 => 0.72,
                _ => 1.15,
            };

            if (_pointerActive)
            {
                double dx = f.X * w - _pointerPos.X;
                double dy = f.Y * h - _pointerPos.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 < wakeR2 && d2 > 0.5)
                {
                    double d = Math.Sqrt(d2);
                    double falloff = 1.0 - d / wakeR;
                    double k = falloff * falloff * layerWind;
                    double invD = 1.0 / d;
                    double swirlSign = (i & 1) == 0 ? 1.0 : -1.0;

                    // Cursor drag + gentle parting + alternating eddy swirl
                    f.Vx += (_pointerVel.X * 0.55 + dx * invD * 52.0 - dy * invD * 34.0 * swirlSign) * k * dt * 6.0;
                    f.Vy += (_pointerVel.Y * 0.45 + dy * invD * 44.0 + dx * invD * 34.0 * swirlSign) * k * dt * 6.0;
                    if (f.Layer == 2)
                        f.ExtraSpin += (swirlSign * 85.0 + _pointerVel.X * 0.2) * k * dt * 4.0;
                }
            }

            f.Vx *= damp;
            f.Vy *= damp;
            f.ExtraSpin *= spinDamp;

            double vx = breeze * layerWind + Math.Sin(_time * f.SwayFreq + f.Phase) * f.SwayAmp + f.Vx;
            f.X += vx * dt * invW;
            f.Y += (f.Speed + f.Vy) * dt * invH;

            if (f.Layer == 2)
                f.Angle += (f.Spin + f.ExtraSpin) * dt;

            if (f.Y > 1.04)
            {
                f.Y = -0.04;
                f.X = Wrap01(f.X + Math.Sin(f.Phase + _time * 0.7) * 0.08);
                f.Vx = 0;
                f.Vy = 0;
            }
            if (f.X < -0.04) f.X += 1.08;
            else if (f.X > 1.04) f.X -= 1.08;
        }

        // Decay cursor velocity gently so hovering still doesn't push forever
        _pointerVel *= Math.Exp(-8.0 * dt);

        UpdateSparklePool(_trail, dt, gravity: 28.0, drag: 2.2);
        UpdateSparklePool(_burst, dt, gravity: 105.0, drag: 3.1);

        InvalidateVisual();
    }

    static void UpdateSparklePool(Sparkle[] pool, double dt, double gravity, double drag)
    {
        double k = Math.Exp(-drag * dt);
        for (int i = 0; i < pool.Length; i++)
        {
            ref Sparkle s = ref pool[i];
            if (!s.Active) continue;

            s.Age += dt;
            if (s.Age >= s.Life)
            {
                s.Active = false;
                continue;
            }

            s.Vx *= k;
            s.Vy = s.Vy * k + gravity * dt;
            s.X += s.Vx * dt;
            s.Y += s.Vy * dt;
            s.Angle += s.Spin * dt;
        }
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

        // 5. Interactive cursor trail & click bursts
        DrawSparklePool(dc, _trail, h, maxOpacity: 0.68);
        DrawSparklePool(dc, _burst, h, maxOpacity: 0.92);
    }

    void DrawSparklePool(DrawingContext dc, Sparkle[] pool, double h, double maxOpacity)
    {
        for (int i = 0; i < pool.Length; i++)
        {
            ref Sparkle s = ref pool[i];
            if (!s.Active) continue;

            double lifeT = 1.0 - s.Age / s.Life;
            double alpha = lifeT * lifeT * maxOpacity * BottomFade(s.Y, h);
            if (alpha <= 0.02) continue;

            dc.PushOpacity(alpha);
            if (s.Kind == 0 || s.Kind == 1)
            {
                double r = s.Size * (0.45 + 0.55 * lifeT);
                dc.DrawEllipse(s.Kind == 0 ? _iceMoteBrush : _goldMoteBrush, null, new Point(s.X, s.Y), r, r);
            }
            else
            {
                double scale = s.Size * (0.6 + 0.55 * lifeT);
                double rad = s.Angle * (Math.PI / 180.0);
                double cos = Math.Cos(rad) * scale;
                double sin = Math.Sin(rad) * scale;
                s.Transform.Matrix = new Matrix(cos, sin, -sin, cos, s.X, s.Y);
                dc.PushTransform(s.Transform);
                if (s.Kind == 2)
                    dc.DrawGeometry(null, _miniFlakePen, StarFlakeGeometry);
                else
                    dc.DrawGeometry(_goldStarBrush, null, GlintStarGeometry);
                dc.Pop();
            }
            dc.Pop();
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

    void InitSparklePools()
    {
        for (int i = 0; i < _trail.Length; i++)
            _trail[i].Transform = new MatrixTransform();
        for (int i = 0; i < _burst.Length; i++)
            _burst[i].Transform = new MatrixTransform();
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

    static StreamGeometry CreateGlintGeometry()
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext ctx = g.Open())
        {
            ctx.BeginFigure(new Point(0, -1.0), true, true);
            ctx.QuadraticBezierTo(new Point(0.18, -0.18), new Point(1.0, 0), true, false);
            ctx.QuadraticBezierTo(new Point(0.18, 0.18), new Point(0, 1.0), true, false);
            ctx.QuadraticBezierTo(new Point(-0.18, 0.18), new Point(-1.0, 0), true, false);
            ctx.QuadraticBezierTo(new Point(-0.18, -0.18), new Point(0, -1.0), true, false);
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

    static Brush FrozenSolid(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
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
