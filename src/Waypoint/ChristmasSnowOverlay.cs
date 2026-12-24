using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Waypoint;

/// <summary>
/// Purely visual, click-through layered snowfall overlay powered by lazily baked frozen <see cref="RenderTargetBitmap"/>
/// sprites for near-zero CPU/GPU cost (no per-frame gradients, geometries, <c>PushOpacity</c>, or <c>OpacityMask</c>).
/// Driven by a background <see cref="DispatcherTimer"/> (~25 FPS idle, ~30 FPS during bursts) with zero VSync spinning
/// and zero startup/idle cost when inactive.
/// </summary>
public sealed class ChristmasSnowOverlay : FrameworkElement
{
    const int BokehCount = 22;
    const int MediumCount = 26;
    const int ForegroundCount = 8;
    const int TotalFlakes = BokehCount + MediumCount + ForegroundCount;
    const int TrailPoolSize = 48;
    const int BurstPoolSize = 40;
    const int OpacityLevels = 4;
    const int FlakeBuckets = 3;
    const double BottomFadeHeight = 52.0;
    const double IdleIntervalMs = 40.0;   // ~25 FPS idle
    const double ActiveIntervalMs = 33.0; // ~30 FPS during active bursts/pointer wake
    const double CornerSpriteW = 190.0;
    const double CornerSpriteH = 115.0;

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
        public double Vx;         // Interactive wind impulse X (DIPs/sec)
        public double Vy;         // Interactive wind impulse Y (DIPs/sec)
        public double ExtraSpin;  // Interactive spin impulse (deg/sec)
        public byte Layer;        // 0 = bokeh, 1 = medium, 2 = foreground crystal
        public byte Variant;      // Sprite variant
        public byte Bucket;       // Base opacity bucket [0..FlakeBuckets-1]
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
    readonly Stopwatch _clock = new();
    readonly DispatcherTimer _timer;

    int _trailCursor;
    int _burstCursor;
    double _trailDistAccum;
    Point _lastTrailPos;
    bool _hasLastTrailPos;

    bool _pointerActive;
    Point _pointerPos;
    Vector _pointerVel;
    double _activeFxCooldown;
    bool _fastRate;

    bool _active;
    bool? _bakedIsDark;
    double _time;
    double _lastTickSec;

    // Pre-baked frozen texture sprites (rebuilt ONLY in RefreshPalette)
    BitmapSource[] _bokehSprites = [];
    BitmapSource[] _mediumSprites = [];
    BitmapSource[] _starCrystalSprites = [];
    BitmapSource[] _dendriteCrystalSprites = [];
    BitmapSource[] _iceMoteSprites = [];
    BitmapSource[] _goldMoteSprites = [];
    BitmapSource[] _goldStarSprites = [];
    BitmapSource[] _miniFlakeSprites = [];
    BitmapSource? _cornerLeftSprite;
    BitmapSource? _cornerRightSprite;

    static bool IsReducedMotion => Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation;

    public ChristmasSnowOverlay()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);

        GenerateFlakes();
        InitSparklePools();

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(IdleIntervalMs),
        };
        _timer.Tick += OnTick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void SetActive(bool active)
    {
        if (_active == active)
        {
            UpdateTimerState();
            return;
        }

        _active = active;
        _pointerActive = false;
        _hasLastTrailPos = false;
        _trailDistAccum = 0;
        _activeFxCooldown = 0;

        if (!_active)
        {
            StopTimer();
            ClearParticles();
            Visibility = Visibility.Collapsed;
            InvalidateVisual();
            return;
        }

        EnsureSpritesBaked();

        if (_time <= 0)
            _time = 2.4;

        Visibility = Visibility.Visible;
        UpdateTimerState();
        InvalidateVisual();
    }

    public void RefreshPalette()
    {
        if (_active)
        {
            EnsureSpritesBaked();
            UpdateTimerState();
            InvalidateVisual();
        }
        else
        {
            UpdateTimerState();
        }
    }

    void EnsureSpritesBaked()
    {
        bool isDark = Theme.IsDark;
        if (_bakedIsDark == isDark)
            return;

        _bakedIsDark = isDark;

        if (isDark)
        {
            // Midnight Evergreen & Candlelight (softer ~45-50% flake opacity)
            _bokehSprites =
            [
                BakeBokeh(Color.FromArgb(46, 240, 249, 255), Color.FromArgb(22, 165, 224, 255), Color.FromArgb(0, 120, 200, 255)),
                BakeBokeh(Color.FromArgb(78, 240, 249, 255), Color.FromArgb(38, 165, 224, 255), Color.FromArgb(0, 120, 200, 255)),
                BakeBokeh(Color.FromArgb(38, 205, 242, 255), Color.FromArgb(16, 130, 210, 255), Color.FromArgb(0, 110, 190, 255)),
                BakeBokeh(Color.FromArgb(66, 205, 242, 255), Color.FromArgb(28, 130, 210, 255), Color.FromArgb(0, 110, 190, 255)),
            ];

            _mediumSprites =
            [
                BakeMediumFlake(Color.FromRgb(140, 218, 255), 18, Color.FromRgb(246, 252, 255), 62, radialCore: false),
                BakeMediumFlake(Color.FromRgb(140, 218, 255), 28, Color.FromRgb(246, 252, 255), 94, radialCore: false),
                BakeMediumFlake(Color.FromRgb(140, 218, 255), 40, Color.FromRgb(246, 252, 255), 126, radialCore: false),
            ];

            _starCrystalSprites = BakeCrystalBuckets(StarFlakeGeometry, Color.FromRgb(138, 222, 255), [16, 24, 34], Color.FromRgb(234, 247, 255), [54, 82, 110]);
            _dendriteCrystalSprites = BakeCrystalBuckets(DendriteFlakeGeometry, Color.FromRgb(138, 222, 255), [16, 24, 34], Color.FromRgb(234, 247, 255), [54, 82, 110]);

            _iceMoteSprites = BakeMoteLevels(Color.FromArgb(156, 238, 250, 255), Color.FromArgb(72, 148, 224, 255), Color.FromArgb(0, 110, 198, 245));
            _goldMoteSprites = BakeMoteLevels(Color.FromArgb(164, 255, 236, 182), Color.FromArgb(78, 230, 182, 85), Color.FromArgb(0, 210, 152, 64));
            _goldStarSprites = BakeStarLevels(Color.FromRgb(242, 202, 112), 204);
            _miniFlakeSprites = BakeMiniFlakeLevels(Color.FromRgb(226, 246, 255), 174);

            _cornerLeftSprite = BakeCornerFrost(
                originRight: false,
                Color.FromArgb(44, 186, 232, 255),
                Color.FromArgb(16, 132, 202, 245),
                Color.FromArgb(0, 100, 180, 235),
                Color.FromArgb(40, 204, 240, 255));
            _cornerRightSprite = BakeCornerFrost(
                originRight: true,
                Color.FromArgb(44, 186, 232, 255),
                Color.FromArgb(16, 132, 202, 245),
                Color.FromArgb(0, 100, 180, 235),
                Color.FromArgb(40, 204, 240, 255));
        }
        else
        {
            // Snowy Alpine Cabin & Holly: filled sky-ice radial puffs darkest at center fading smoothly to alpha 0
            // so flakes read cleanly on white surfaces with zero bubble-ring artifact.
            _bokehSprites =
            [
                BakeBokeh(Color.FromArgb(24, 146, 192, 230), Color.FromArgb(11, 174, 210, 238), Color.FromArgb(0, 200, 226, 246)),
                BakeBokeh(Color.FromArgb(40, 146, 192, 230), Color.FromArgb(18, 174, 210, 238), Color.FromArgb(0, 200, 226, 246)),
                BakeBokeh(Color.FromArgb(19, 158, 198, 232), Color.FromArgb(8, 182, 214, 240), Color.FromArgb(0, 206, 228, 248)),
                BakeBokeh(Color.FromArgb(32, 158, 198, 232), Color.FromArgb(14, 182, 214, 240), Color.FromArgb(0, 206, 228, 248)),
            ];

            _mediumSprites =
            [
                BakeMediumFlake(Color.FromRgb(146, 192, 230), 16, Color.FromRgb(126, 178, 222), 62, radialCore: true),
                BakeMediumFlake(Color.FromRgb(146, 192, 230), 25, Color.FromRgb(126, 178, 222), 84, radialCore: true),
                BakeMediumFlake(Color.FromRgb(146, 192, 230), 34, Color.FromRgb(126, 178, 222), 108, radialCore: true),
            ];

            _starCrystalSprites = BakeCrystalBuckets(StarFlakeGeometry, Color.FromRgb(104, 158, 204), [34, 52, 72], Color.FromRgb(234, 246, 255), [62, 90, 116]);
            _dendriteCrystalSprites = BakeCrystalBuckets(DendriteFlakeGeometry, Color.FromRgb(104, 158, 204), [34, 52, 72], Color.FromRgb(234, 246, 255), [62, 90, 116]);

            _iceMoteSprites = BakeMoteLevels(Color.FromArgb(148, 104, 166, 214), Color.FromArgb(68, 148, 198, 232), Color.FromArgb(0, 190, 220, 242));
            _goldMoteSprites = BakeMoteLevels(Color.FromArgb(156, 196, 142, 42), Color.FromArgb(72, 220, 176, 86), Color.FromArgb(0, 236, 208, 140));
            _goldStarSprites = BakeStarLevels(Color.FromRgb(176, 122, 28), 196);
            _miniFlakeSprites = BakeMiniFlakeLevels(Color.FromRgb(78, 138, 188), 164);

            _cornerLeftSprite = BakeCornerFrost(
                originRight: false,
                Color.FromArgb(50, 136, 184, 224),
                Color.FromArgb(19, 164, 204, 236),
                Color.FromArgb(0, 188, 218, 244),
                Color.FromArgb(52, 96, 148, 194));
            _cornerRightSprite = BakeCornerFrost(
                originRight: true,
                Color.FromArgb(50, 136, 184, 224),
                Color.FromArgb(19, 164, 204, 236),
                Color.FromArgb(0, 188, 218, 244),
                Color.FromArgb(52, 96, 148, 194));
        }
    }

    public void NotifyPointerMove(Point position, Vector velocity)
    {
        if (!_active || IsReducedMotion) return;

        double speed = velocity.Length;
        if (speed > 650.0)
            velocity *= 650.0 / speed;

        _pointerActive = true;
        _pointerPos = position;
        _pointerVel = velocity;
        _activeFxCooldown = 0.55;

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
        if (_trailDistAccum >= 14.0)
        {
            _trailDistAccum = 0;
            bool gold = _fxRng.NextDouble() < 0.34;
            ref Sparkle s = ref _trail[_trailCursor];
            _trailCursor = (_trailCursor + 1) % TrailPoolSize;

            s.Active = true;
            s.X = position.X + (_fxRng.NextDouble() * 2.0 - 1.0) * 5.0;
            s.Y = position.Y + (_fxRng.NextDouble() * 2.0 - 1.0) * 5.0;
            s.Vx = velocity.X * 0.08 + (_fxRng.NextDouble() * 2.0 - 1.0) * 14.0;
            s.Vy = velocity.Y * 0.06 - 6.0 + _fxRng.NextDouble() * 14.0;
            s.Age = 0;
            s.Life = 0.42 + _fxRng.NextDouble() * 0.16;
            s.Size = gold ? 2.6 + _fxRng.NextDouble() * 1.4 : 2.8 + _fxRng.NextDouble() * 1.8;
            s.Angle = _fxRng.NextDouble() * 360.0;
            s.Spin = (_fxRng.NextDouble() * 2.0 - 1.0) * 110.0;
            s.Kind = gold ? (byte)(_fxRng.NextDouble() < 0.35 ? 3 : 1) : (byte)0;
        }
    }

    public void NotifyClick(Point position)
    {
        if (!_active || IsReducedMotion) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w > 1 && h > 1)
        {
            const double blastR = 130.0;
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

        const int moteCount = 12;
        const int starCount = 4;
        for (int i = 0; i < moteCount; i++)
        {
            double angle = (i / (double)moteCount) * Math.PI * 2.0 + (_fxRng.NextDouble() - 0.5) * 0.35;
            double spd = 65.0 + _fxRng.NextDouble() * 110.0;
            bool gold = i % 3 == 0;
            SpawnBurst(position, angle, spd, gold ? (byte)1 : (byte)0, 3.0 + _fxRng.NextDouble() * 2.4, 0.52 + _fxRng.NextDouble() * 0.24);
        }

        for (int i = 0; i < starCount; i++)
        {
            double angle = (i / (double)starCount) * Math.PI * 2.0 + _fxRng.NextDouble() * 0.9;
            double spd = 55.0 + _fxRng.NextDouble() * 85.0;
            byte kind = i % 2 == 0 ? (byte)2 : (byte)3;
            SpawnBurst(position, angle, spd, kind, kind == 2 ? 4.8 + _fxRng.NextDouble() * 2.0 : 3.8 + _fxRng.NextDouble() * 1.4, 0.62 + _fxRng.NextDouble() * 0.2);
        }

        _activeFxCooldown = 0.85;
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

    void OnLoaded(object sender, RoutedEventArgs e) => UpdateTimerState();
    void OnUnloaded(object sender, RoutedEventArgs e) => StopTimer();

    void UpdateTimerState()
    {
        if (_active && IsLoaded && !IsReducedMotion)
        {
            if (!_timer.IsEnabled)
            {
                _clock.Restart();
                _lastTickSec = 0;
                _fastRate = false;
                _timer.Interval = TimeSpan.FromMilliseconds(IdleIntervalMs);
                _timer.Start();
            }
        }
        else
        {
            StopTimer();
        }
    }

    void StopTimer()
    {
        if (_timer.IsEnabled)
            _timer.Stop();
        _clock.Reset();
        _lastTickSec = 0;
        _fastRate = false;
    }

    void OnTick(object? sender, EventArgs e)
    {
        if (!_active || IsReducedMotion)
        {
            StopTimer();
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastTickSec;
        if (dt <= 0.0) return;
        _lastTickSec = now;
        dt = Math.Clamp(dt, 0.0, 0.06);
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

        _pointerVel *= Math.Exp(-8.0 * dt);
        _activeFxCooldown = Math.Max(0.0, _activeFxCooldown - dt);

        bool anyTrail = UpdateSparklePool(_trail, dt, gravity: 28.0, drag: 2.2);
        bool anyBurst = UpdateSparklePool(_burst, dt, gravity: 105.0, drag: 3.1);
        bool wantFast = anyTrail || anyBurst || _activeFxCooldown > 0.0;
        if (wantFast != _fastRate)
        {
            _fastRate = wantFast;
            _timer.Interval = TimeSpan.FromMilliseconds(wantFast ? ActiveIntervalMs : IdleIntervalMs);
        }

        InvalidateVisual();
    }

    static bool UpdateSparklePool(Sparkle[] pool, double dt, double gravity, double drag)
    {
        bool any = false;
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

            any = true;
            s.Vx *= k;
            s.Vy = s.Vy * k + gravity * dt;
            s.X += s.Vx * dt;
            s.Y += s.Vy * dt;
            s.Angle += s.Spin * dt;
        }
        return any;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_active) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        // 1. Cached top-corner frost wisps (2 texture blits)
        if (_cornerLeftSprite is not null)
            dc.DrawImage(_cornerLeftSprite, new Rect(0, 0, CornerSpriteW, CornerSpriteH));
        if (_cornerRightSprite is not null)
            dc.DrawImage(_cornerRightSprite, new Rect(w - CornerSpriteW, 0, CornerSpriteW, CornerSpriteH));

        // 2. Distant bokeh layer (single sprite blit per flake, zero PushOpacity)
        if (_bokehSprites.Length == 4)
        {
            for (int i = 0; i < BokehCount; i++)
            {
                ref readonly Flake f = ref _flakes[i];
                double x = f.X * w;
                double y = f.Y * h;
                double fade = BottomFade(y, h);
                if (fade <= 0.12) continue;

                int idx = f.Variant * 2 + (fade > 0.58 ? 1 : 0);
                double r = f.Size * (0.48 + 0.52 * fade);
                dc.DrawImage(_bokehSprites[idx], new Rect(x - r, y - r, r * 2.0, r * 2.0));
            }
        }

        // 3. Medium tumbling flakes (halo + core combined in ONE sprite blit per flake)
        int medEnd = BokehCount + MediumCount;
        if (_mediumSprites.Length == FlakeBuckets)
        {
            for (int i = BokehCount; i < medEnd; i++)
            {
                ref readonly Flake f = ref _flakes[i];
                double x = f.X * w;
                double y = f.Y * h;
                double fade = BottomFade(y, h);
                if (fade <= 0.12) continue;

                int bucket = fade > 0.85 ? f.Bucket : Math.Clamp((int)(f.Bucket * fade), 0, FlakeBuckets - 1);
                double r = f.Size * 1.65 * (0.48 + 0.52 * fade);
                double ry = r * (0.86 + 0.14 * Math.Abs(Math.Cos(_time * f.SwayFreq * 1.2 + f.Phase)));
                dc.DrawImage(_mediumSprites[bucket], new Rect(x - r, y - ry, r * 2.0, ry * 2.0));
            }
        }

        // 4. Foreground rotating 6-pointed crystalline snowflakes (cached bitmap sprites)
        if (_starCrystalSprites.Length == FlakeBuckets && _dendriteCrystalSprites.Length == FlakeBuckets)
        {
            for (int i = medEnd; i < _flakes.Length; i++)
            {
                ref Flake f = ref _flakes[i];
                double x = f.X * w;
                double y = f.Y * h;
                double fade = BottomFade(y, h);
                if (fade <= 0.12) continue;

                int bucket = fade > 0.85 ? f.Bucket : Math.Clamp((int)(f.Bucket * fade), 0, FlakeBuckets - 1);
                double r = f.Size * (0.55 + 0.45 * fade);
                double rad = f.Angle * (Math.PI / 180.0);
                double cos = Math.Cos(rad);
                double sin = Math.Sin(rad);

                MatrixTransform transform = f.Transform!;
                transform.Matrix = new Matrix(cos, sin, -sin, cos, x, y);

                BitmapSource sprite = f.Variant == 0 ? _starCrystalSprites[bucket] : _dendriteCrystalSprites[bucket];
                dc.PushTransform(transform);
                dc.DrawImage(sprite, new Rect(-r, -r, r * 2.0, r * 2.0));
                dc.Pop();
            }
        }

        // 5. Interactive cursor trail & click bursts (pre-baked alpha-level sprites, zero PushOpacity)
        DrawSparklePool(dc, _trail, h);
        DrawSparklePool(dc, _burst, h);
    }

    void DrawSparklePool(DrawingContext dc, Sparkle[] pool, double h)
    {
        for (int i = 0; i < pool.Length; i++)
        {
            ref Sparkle s = ref pool[i];
            if (!s.Active) continue;

            double lifeT = 1.0 - s.Age / s.Life;
            double fade = lifeT * BottomFade(s.Y, h);
            if (fade <= 0.08) continue;

            int level = Math.Clamp((int)(fade * OpacityLevels), 0, OpacityLevels - 1);
            if (s.Kind == 0 || s.Kind == 1)
            {
                double r = s.Size * (0.45 + 0.55 * lifeT);
                BitmapSource sprite = s.Kind == 0 ? _iceMoteSprites[level] : _goldMoteSprites[level];
                dc.DrawImage(sprite, new Rect(s.X - r, s.Y - r, r * 2.0, r * 2.0));
            }
            else
            {
                double r = s.Size * (0.6 + 0.5 * lifeT);
                double rad = s.Angle * (Math.PI / 180.0);
                double cos = Math.Cos(rad);
                double sin = Math.Sin(rad);
                s.Transform.Matrix = new Matrix(cos, sin, -sin, cos, s.X, s.Y);

                BitmapSource sprite = s.Kind == 2 ? _miniFlakeSprites[level] : _goldStarSprites[level];
                dc.PushTransform(s.Transform);
                dc.DrawImage(sprite, new Rect(-r, -r, r * 2.0, r * 2.0));
                dc.Pop();
            }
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
                Size = 2.6 + rng.NextDouble() * 3.0,
                Speed = 14.0 + rng.NextDouble() * 14.0,
                SwayAmp = 4.0 + rng.NextDouble() * 8.0,
                SwayFreq = 0.45 + rng.NextDouble() * 0.45,
                Phase = rng.NextDouble() * Math.PI * 2.0,
                Layer = 0,
                Variant = (byte)(i % 2),
                Bucket = (byte)(i % FlakeBuckets),
            };
        }

        for (int i = 0; i < MediumCount; i++, idx++)
        {
            _flakes[idx] = new Flake
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                Size = 1.6 + rng.NextDouble() * 1.9,
                Speed = 30.0 + rng.NextDouble() * 26.0,
                SwayAmp = 10.0 + rng.NextDouble() * 14.0,
                SwayFreq = 0.75 + rng.NextDouble() * 0.85,
                Phase = rng.NextDouble() * Math.PI * 2.0,
                Layer = 1,
                Variant = (byte)(i % 2),
                Bucket = (byte)rng.Next(FlakeBuckets),
            };
        }

        for (int i = 0; i < ForegroundCount; i++, idx++)
        {
            _flakes[idx] = new Flake
            {
                X = rng.NextDouble(),
                Y = rng.NextDouble(),
                Size = 6.0 + rng.NextDouble() * 5.8,
                Speed = 42.0 + rng.NextDouble() * 30.0,
                SwayAmp = 16.0 + rng.NextDouble() * 20.0,
                SwayFreq = 0.55 + rng.NextDouble() * 0.65,
                Phase = rng.NextDouble() * Math.PI * 2.0,
                Angle = rng.NextDouble() * 360.0,
                Spin = (rng.NextDouble() * 2.0 - 1.0) * 34.0,
                Layer = 2,
                Variant = (byte)(i % 2),
                Bucket = (byte)rng.Next(FlakeBuckets),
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

    static BitmapSource BakeBokeh(Color inner, Color mid, Color outer)
    {
        const int size = 32;
        var brush = FrozenRadial(inner, mid, outer);
        return RenderSprite(size, size, dc =>
            dc.DrawEllipse(brush, null, new Point(size * 0.5, size * 0.5), size * 0.46, size * 0.46));
    }

    static BitmapSource BakeMediumFlake(Color haloRgb, byte haloAlpha, Color coreRgb, byte coreAlpha, bool radialCore)
    {
        const int size = 28;
        double c = size * 0.5;
        Brush haloBrush = radialCore
            ? FrozenRadial(Color.FromArgb(haloAlpha, haloRgb.R, haloRgb.G, haloRgb.B), Color.FromArgb((byte)(haloAlpha / 2), haloRgb.R, haloRgb.G, haloRgb.B), Color.FromArgb(0, haloRgb.R, haloRgb.G, haloRgb.B))
            : FrozenSolid(Color.FromArgb(haloAlpha, haloRgb.R, haloRgb.G, haloRgb.B));
        Brush coreBrush = radialCore
            ? FrozenRadial(Color.FromArgb(coreAlpha, coreRgb.R, coreRgb.G, coreRgb.B), Color.FromArgb((byte)(coreAlpha / 2), 176, 212, 240), Color.FromArgb(0, 176, 212, 240))
            : FrozenSolid(Color.FromArgb(coreAlpha, coreRgb.R, coreRgb.G, coreRgb.B));

        return RenderSprite(size, size, dc =>
        {
            dc.DrawEllipse(haloBrush, null, new Point(c, c), c * 0.90, c * 0.90);
            dc.DrawEllipse(coreBrush, null, new Point(c, c), c * 0.54, c * 0.54);
        });
    }

    static BitmapSource[] BakeCrystalBuckets(StreamGeometry geom, Color outerRgb, byte[] outerAlphas, Color innerRgb, byte[] innerAlphas)
    {
        const int size = 48;
        var sprites = new BitmapSource[FlakeBuckets];
        for (int i = 0; i < FlakeBuckets; i++)
        {
            var outerPen = FrozenPen(Color.FromArgb(outerAlphas[i], outerRgb.R, outerRgb.G, outerRgb.B), 0.28);
            var innerPen = FrozenPen(Color.FromArgb(innerAlphas[i], innerRgb.R, innerRgb.G, innerRgb.B), 0.12);
            sprites[i] = RenderSprite(size, size, dc =>
            {
                dc.PushTransform(new MatrixTransform(size * 0.44, 0, 0, size * 0.44, size * 0.5, size * 0.5));
                dc.DrawGeometry(null, outerPen, geom);
                dc.DrawGeometry(null, innerPen, geom);
                dc.Pop();
            });
        }
        return sprites;
    }

    static BitmapSource[] BakeMoteLevels(Color inner, Color mid, Color outer)
    {
        const int size = 24;
        var list = new BitmapSource[OpacityLevels];
        for (int i = 0; i < OpacityLevels; i++)
        {
            double k = (i + 1) / (double)OpacityLevels;
            var brush = FrozenRadial(
                ScaleAlpha(inner, k),
                ScaleAlpha(mid, k),
                outer);
            list[i] = RenderSprite(size, size, dc =>
                dc.DrawEllipse(brush, null, new Point(size * 0.5, size * 0.5), size * 0.46, size * 0.46));
        }
        return list;
    }

    static BitmapSource[] BakeStarLevels(Color rgb, byte maxAlpha)
    {
        const int size = 24;
        var list = new BitmapSource[OpacityLevels];
        for (int i = 0; i < OpacityLevels; i++)
        {
            byte a = (byte)(maxAlpha * (i + 1) / OpacityLevels);
            var brush = FrozenSolid(Color.FromArgb(a, rgb.R, rgb.G, rgb.B));
            list[i] = RenderSprite(size, size, dc =>
            {
                dc.PushTransform(new MatrixTransform(size * 0.42, 0, 0, size * 0.42, size * 0.5, size * 0.5));
                dc.DrawGeometry(brush, null, GlintStarGeometry);
                dc.Pop();
            });
        }
        return list;
    }

    static BitmapSource[] BakeMiniFlakeLevels(Color rgb, byte maxAlpha)
    {
        const int size = 28;
        var list = new BitmapSource[OpacityLevels];
        for (int i = 0; i < OpacityLevels; i++)
        {
            byte a = (byte)(maxAlpha * (i + 1) / OpacityLevels);
            var pen = FrozenPen(Color.FromArgb(a, rgb.R, rgb.G, rgb.B), 0.16);
            list[i] = RenderSprite(size, size, dc =>
            {
                dc.PushTransform(new MatrixTransform(size * 0.42, 0, 0, size * 0.42, size * 0.5, size * 0.5));
                dc.DrawGeometry(null, pen, StarFlakeGeometry);
                dc.Pop();
            });
        }
        return list;
    }

    static BitmapSource BakeCornerFrost(bool originRight, Color mistInner, Color mistMid, Color mistOuter, Color lineColor)
    {
        int pw = (int)CornerSpriteW;
        int ph = (int)CornerSpriteH;
        double originX = originRight ? CornerSpriteW : 0.0;
        double dir = originRight ? -1.0 : 1.0;

        var mistBrush = FrozenRadial(mistInner, mistMid, mistOuter);
        var linePen = FrozenPen(lineColor, 0.92);
        var lines = BuildCornerFrostLines(originX, dir);

        return RenderSprite(pw, ph, dc =>
        {
            dc.DrawEllipse(mistBrush, null, new Point(originX, 0), 170, 108);
            dc.DrawGeometry(null, linePen, lines);
        });
    }

    static BitmapSource RenderSprite(int width, int height, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
            draw(dc);

        var rtb = new RenderTargetBitmap(width, height, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    static StreamGeometry BuildCornerFrostLines(double originX, double dir)
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext ctx = g.Open())
        {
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
            for (int arm = 0; arm < 6; arm++)
            {
                double a = arm * Math.PI / 3.0;
                var p = new Point(Math.Cos(a) * 0.34, Math.Sin(a) * 0.34);
                if (arm == 0) ctx.BeginFigure(p, false, true);
                else ctx.LineTo(p, true, false);
            }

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

    static Color ScaleAlpha(Color c, double factor) =>
        Color.FromArgb((byte)Math.Clamp(c.A * factor, 0, 255), c.R, c.G, c.B);

    static double Wrap01(double value)
    {
        double r = value % 1.0;
        return r < 0 ? r + 1.0 : r;
    }

    static Brush FrozenSolid(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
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
}
