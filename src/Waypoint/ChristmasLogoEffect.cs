using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Waypoint;

/// <summary>
/// Freezes the 38×38 sidebar Waypoint emblem using a lazily baked frozen <see cref="RenderTargetBitmap"/> layer for zero
/// startup and idle CPU cost. Drives hover shimmer, click pop, glare sweep, and sparkle bursts with an auto-stopping
/// 40 ms (~25 FPS) <see cref="DispatcherTimer"/> (never hooks <c>CompositionTarget.Rendering</c>).
/// </summary>
public sealed class ChristmasLogoEffect
{
    Grid? _host;
    FrozenLogoOverlay? _overlay;
    Transform? _savedRenderTransform;
    Point _savedOrigin;
    readonly ScaleTransform _pulseTransform = new(1.0, 1.0);
    bool _active;

    public ChristmasLogoEffect()
    {
    }

    public void Attach(Grid logoHost)
    {
        if (ReferenceEquals(_host, logoHost) && _overlay is not null)
        {
            _overlay.SetActive(_active);
            return;
        }

        Detach();

        _host = logoHost;
        _savedRenderTransform = logoHost.RenderTransform;
        _savedOrigin = logoHost.RenderTransformOrigin;

        _overlay = new FrozenLogoOverlay(_pulseTransform);
        _overlay.SetActive(_active);
        logoHost.Children.Add(_overlay);

        logoHost.AddHandler(UIElement.MouseEnterEvent, new MouseEventHandler(OnHostMouseEnter), handledEventsToo: true);
        logoHost.AddHandler(UIElement.MouseLeaveEvent, new MouseEventHandler(OnHostMouseLeave), handledEventsToo: true);
        logoHost.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnHostMouseDown), handledEventsToo: true);

        ApplyHostTransform();
    }

    public void Detach()
    {
        if (_host is not null)
        {
            _host.RemoveHandler(UIElement.MouseEnterEvent, new MouseEventHandler(OnHostMouseEnter));
            _host.RemoveHandler(UIElement.MouseLeaveEvent, new MouseEventHandler(OnHostMouseLeave));
            _host.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnHostMouseDown));
            _host.RenderTransform = _savedRenderTransform ?? Transform.Identity;
            _host.RenderTransformOrigin = _savedOrigin;
        }

        if (_overlay is not null)
        {
            _overlay.SetActive(false);
            if (_host is not null)
                _host.Children.Remove(_overlay);
            _overlay = null;
        }

        _host = null;
        _savedRenderTransform = null;
    }

    public void SetActive(bool active)
    {
        _active = active;
        _overlay?.SetActive(active);
        ApplyHostTransform();
    }

    public void RefreshPalette()
    {
        _overlay?.RefreshPalette();
        ApplyHostTransform();
    }

    void ApplyHostTransform()
    {
        if (_host is null) return;
        if (_active && !(Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation))
        {
            _host.RenderTransformOrigin = new Point(0.5, 0.5);
            _host.RenderTransform = _pulseTransform;
        }
        else
        {
            _pulseTransform.ScaleX = 1.0;
            _pulseTransform.ScaleY = 1.0;
            _host.RenderTransform = _savedRenderTransform ?? Transform.Identity;
            _host.RenderTransformOrigin = _savedOrigin;
        }
    }

    void OnHostMouseEnter(object sender, MouseEventArgs e) => _overlay?.OnHoverEnter();
    void OnHostMouseLeave(object sender, MouseEventArgs e) => _overlay?.OnHoverLeave();
    void OnHostMouseDown(object sender, MouseButtonEventArgs e) => _overlay?.OnLogoClick();

    sealed class FrozenLogoOverlay : FrameworkElement
    {
        const double BoxSize = 38.0;
        const double Bevel = 5.5;
        const double Pad = 14.0;
        const double SpriteSize = BoxSize + Pad * 2.0;
        const int SpeckPoolSize = 20;
        const int OpacityLevels = 4;
        const double AnimIntervalMs = 40.0; // ~25 FPS while actively animating

        struct Speck
        {
            public bool Active;
            public double X;
            public double Y;
            public double Vx;
            public double Vy;
            public double Age;
            public double Life;
            public double Size;
            public bool Gold;
        }

        static readonly Geometry BezelOuter = CreateFacetedBezel(-1.5, -1.5, BoxSize + 3.0, BoxSize + 3.0, Bevel + 1.0);
        static readonly Geometry BezelInner = CreateFacetedBezel(0.2, 0.2, BoxSize - 0.4, BoxSize - 0.4, Bevel - 0.2);
        static readonly Geometry GlareClip = CreateRoundedClip(0.5, 0.5, BoxSize - 1.0, BoxSize - 1.0, 5.5);
        static readonly Geometry FrostCracks = CreateFrostCracks();
        static readonly Geometry SnowCapBody = CreateSnowCap();
        static readonly Geometry SnowCapRim = CreateSnowCapRim();
        static readonly Geometry Icicles = CreateIcicles();
        static readonly Geometry IcicleHighlights = CreateIcicleHighlights();
        static readonly Geometry GlintStar = CreateGlintStar();
        static readonly Geometry CornerNotches = CreateCornerNotches();
        static readonly Geometry GlareBands = CreateGlareBands();
        static readonly Rect StaticRect = new(-Pad, -Pad, SpriteSize, SpriteSize);

        readonly ScaleTransform _pulseTransform;
        readonly MatrixTransform _glareTransform = new();
        readonly Speck[] _specks = new Speck[SpeckPoolSize];
        readonly DispatcherTimer _idleTimer;
        readonly DispatcherTimer _animTimer;
        readonly Stopwatch _animClock = new();
        readonly Random _rng = new(12252026);
        int _speckCursor;

        bool _active;
        bool? _bakedIsDark;
        bool _hovered;
        double _hoverBlend;
        double _hoverShiver;
        double _clickPop;
        double _clickFlash;
        double _glareProgress = -1.0;
        double _lastTickSec;

        // Pre-baked frozen bitmap sprites (zero vector/gradient rasterization per frame)
        BitmapSource? _staticSprite;
        BitmapSource? _hoverBezelSprite;
        BitmapSource? _flashSprite;
        BitmapSource[] _iceStarSprites = [];
        BitmapSource[] _goldStarSprites = [];
        Brush _glareBrush = Brushes.Transparent;

        static bool IsReducedMotion => Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation;

        public FrozenLogoOverlay(ScaleTransform pulseTransform)
        {
            _pulseTransform = pulseTransform;
            IsHitTestVisible = false;
            Focusable = false;
            ClipToBounds = false;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            Margin = new Thickness(0);
            Visibility = Visibility.Collapsed;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);

            _idleTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(5.0),
            };
            _idleTimer.Tick += (_, _) =>
            {
                if (!_active || !IsLoaded || IsReducedMotion) return;
                _glareProgress = 0.0;
                SpawnIdleSpeck();
                EnsureAnimating();
            };

            _animTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(AnimIntervalMs),
            };
            _animTimer.Tick += OnAnimTick;

            Loaded += (_, _) => UpdateTimers();
            Unloaded += (_, _) => StopAll();
        }

        public void SetActive(bool active)
        {
            _active = active;

            if (!_active)
            {
                _hovered = false;
                _hoverBlend = 0;
                _hoverShiver = 0;
                _clickPop = 0;
                _clickFlash = 0;
                _glareProgress = -1.0;
                for (int i = 0; i < _specks.Length; i++) _specks[i].Active = false;
                _pulseTransform.ScaleX = 1.0;
                _pulseTransform.ScaleY = 1.0;
                StopAll();
                Visibility = Visibility.Collapsed;
                InvalidateVisual();
                return;
            }

            EnsureSpritesBaked();
            Visibility = Visibility.Visible;
            UpdateTimers();
            if (!IsReducedMotion)
            {
                _glareProgress = 0.0;
                EnsureAnimating();
            }
            InvalidateVisual();
        }

        public void OnHoverEnter()
        {
            _hovered = true;
            if (!_active || IsReducedMotion) return;

            _hoverShiver = 1.0;
            _glareProgress = 0.0;
            SpawnSpeckBurst(count: 6, speedMin: 18, speedMax: 44, fromCap: true);
            EnsureAnimating();
        }

        public void OnHoverLeave()
        {
            _hovered = false;
            if (_active && !IsReducedMotion)
                EnsureAnimating();
        }

        public void OnLogoClick()
        {
            if (!_active || IsReducedMotion) return;

            _clickPop = 1.0;
            _clickFlash = 1.0;
            _glareProgress = 0.0;
            SpawnSpeckBurst(count: 10, speedMin: 26, speedMax: 68, fromCap: false);
            EnsureAnimating();
        }

        void SpawnSpeckBurst(int count, double speedMin, double speedMax, bool fromCap)
        {
            for (int i = 0; i < count; i++)
            {
                ref Speck s = ref _specks[_speckCursor];
                _speckCursor = (_speckCursor + 1) % SpeckPoolSize;

                double x = fromCap ? 2.0 + _rng.NextDouble() * (BoxSize - 4.0) : BoxSize * 0.5 + (_rng.NextDouble() - 0.5) * 20.0;
                double y = fromCap ? -2.0 + _rng.NextDouble() * 6.5 : BoxSize * 0.45 + (_rng.NextDouble() - 0.5) * 18.0;
                double angle = fromCap
                    ? -Math.PI * 0.9 + _rng.NextDouble() * Math.PI * 0.8
                    : _rng.NextDouble() * Math.PI * 2.0;
                double spd = speedMin + _rng.NextDouble() * (speedMax - speedMin);

                s.Active = true;
                s.X = x;
                s.Y = y;
                s.Vx = Math.Cos(angle) * spd;
                s.Vy = Math.Sin(angle) * spd - 8.0;
                s.Age = 0;
                s.Life = 0.52 + _rng.NextDouble() * 0.4;
                s.Size = 1.8 + _rng.NextDouble() * 2.0;
                s.Gold = _rng.NextDouble() < 0.36;
            }
        }

        void SpawnIdleSpeck()
        {
            ref Speck s = ref _specks[_speckCursor];
            _speckCursor = (_speckCursor + 1) % SpeckPoolSize;

            s.Active = true;
            s.X = 4.0 + _rng.NextDouble() * (BoxSize - 8.0);
            s.Y = 2.0 + _rng.NextDouble() * 4.5;
            s.Vx = (_rng.NextDouble() - 0.5) * 10.0;
            s.Vy = 12.0 + _rng.NextDouble() * 10.0;
            s.Age = 0;
            s.Life = 1.1 + _rng.NextDouble() * 0.5;
            s.Size = 1.5 + _rng.NextDouble() * 1.2;
            s.Gold = _rng.NextDouble() < 0.32;
        }

        public void RefreshPalette()
        {
            if (_active)
            {
                EnsureSpritesBaked();
                UpdateTimers();
                InvalidateVisual();
            }
            else
            {
                UpdateTimers();
            }
        }

        void EnsureSpritesBaked()
        {
            bool dark = Theme.IsDark;
            if (_bakedIsDark == dark)
                return;

            _bakedIsDark = dark;

            Brush haloBrush, sheenBrush, snowCapBrush, icicleBrush, flashBrush;
            Pen bezelOuterPen, bezelInnerPen, notchPen, crackPen, snowCapOutlinePen, snowCapRimPen, icicleEdgePen, icicleHighlightPen;
            Color iceStarRgb, goldStarRgb;

            if (dark)
            {
                haloBrush = FrozenRadial(Color.FromArgb(124, 130, 224, 255), Color.FromArgb(56, 86, 186, 240), Color.FromArgb(0, 64, 150, 220));
                sheenBrush = FrozenDiagonal(Color.FromArgb(46, 214, 245, 255), Color.FromArgb(14, 128, 214, 255), Color.FromArgb(34, 96, 186, 240));
                _glareBrush = FrozenGlare(Color.FromArgb(116, 240, 251, 255));
                flashBrush = FrozenRadial(Color.FromArgb(148, 248, 254, 255), Color.FromArgb(80, 230, 188, 102), Color.FromArgb(0, 140, 224, 255));
                bezelOuterPen = FrozenPen(Color.FromArgb(192, 162, 228, 255), 1.35);
                bezelInnerPen = FrozenPen(Color.FromArgb(136, 240, 251, 255), 0.75);
                notchPen = FrozenPen(Color.FromArgb(212, 238, 250, 255), 0.9);
                crackPen = FrozenPen(Color.FromArgb(146, 214, 244, 255), 0.7);
                snowCapBrush = FrozenVertical(Color.FromArgb(248, 248, 252, 255), Color.FromArgb(236, 198, 228, 248));
                snowCapOutlinePen = FrozenPen(Color.FromArgb(165, 130, 192, 232), 0.65);
                snowCapRimPen = FrozenPen(Color.FromArgb(228, 255, 255, 255), 0.9);
                icicleBrush = FrozenVertical(Color.FromArgb(204, 224, 246, 255), Color.FromArgb(164, 122, 206, 245));
                icicleEdgePen = FrozenPen(Color.FromArgb(170, 134, 212, 248), 0.55);
                icicleHighlightPen = FrozenPen(Color.FromArgb(220, 250, 254, 255), 0.55);
                iceStarRgb = Color.FromRgb(244, 252, 255);
                goldStarRgb = Color.FromRgb(238, 196, 102);
            }
            else
            {
                haloBrush = FrozenRadial(Color.FromArgb(98, 104, 188, 232), Color.FromArgb(44, 128, 200, 238), Color.FromArgb(0, 148, 208, 242));
                sheenBrush = FrozenDiagonal(Color.FromArgb(44, 232, 248, 255), Color.FromArgb(16, 108, 184, 228), Color.FromArgb(32, 82, 152, 204));
                _glareBrush = FrozenGlare(Color.FromArgb(128, 255, 255, 255));
                flashBrush = FrozenRadial(Color.FromArgb(140, 255, 255, 255), Color.FromArgb(72, 230, 186, 98), Color.FromArgb(0, 130, 206, 242));
                bezelOuterPen = FrozenPen(Color.FromArgb(216, 150, 222, 252), 1.4);
                bezelInnerPen = FrozenPen(Color.FromArgb(204, 246, 252, 255), 0.85);
                notchPen = FrozenPen(Color.FromArgb(228, 240, 250, 255), 0.9);
                crackPen = FrozenPen(Color.FromArgb(170, 230, 246, 255), 0.75);
                snowCapBrush = FrozenVertical(Color.FromArgb(252, 255, 255, 255), Color.FromArgb(244, 206, 228, 246));
                snowCapOutlinePen = FrozenPen(Color.FromArgb(178, 118, 174, 214), 0.75);
                snowCapRimPen = FrozenPen(Color.FromArgb(238, 255, 255, 255), 0.95);
                icicleBrush = FrozenVertical(Color.FromArgb(220, 228, 245, 255), Color.FromArgb(186, 128, 198, 236));
                icicleEdgePen = FrozenPen(Color.FromArgb(186, 110, 176, 218), 0.6);
                icicleHighlightPen = FrozenPen(Color.FromArgb(232, 255, 255, 255), 0.6);
                iceStarRgb = Color.FromRgb(240, 250, 255);
                goldStarRgb = Color.FromRgb(242, 198, 96);
            }

            // Bake entire static emblem decoration at 2x supersampling (132×132 px)
            const int px = 132;
            const double scale = px / SpriteSize;
            var iceBrush = FrozenSolid(Color.FromArgb(232, iceStarRgb.R, iceStarRgb.G, iceStarRgb.B));
            var goldBrush = FrozenSolid(Color.FromArgb(236, goldStarRgb.R, goldStarRgb.G, goldStarRgb.B));

            _staticSprite = RenderSprite(px, px, dc =>
            {
                dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, Pad * scale, Pad * scale));
                dc.DrawEllipse(haloBrush, null, new Point(BoxSize * 0.5, BoxSize * 0.52), 26.5, 25.5);

                dc.PushClip(GlareClip);
                dc.DrawRectangle(sheenBrush, null, new Rect(0, 0, BoxSize, BoxSize));
                dc.DrawGeometry(null, crackPen, FrostCracks);
                dc.Pop();

                dc.DrawGeometry(null, bezelOuterPen, BezelOuter);
                dc.DrawGeometry(null, bezelInnerPen, BezelInner);
                dc.DrawGeometry(null, notchPen, CornerNotches);

                dc.DrawGeometry(icicleBrush, icicleEdgePen, Icicles);
                dc.DrawGeometry(null, icicleHighlightPen, IcicleHighlights);

                dc.DrawGeometry(snowCapBrush, snowCapOutlinePen, SnowCapBody);
                dc.DrawGeometry(null, snowCapRimPen, SnowCapRim);

                // Baked corner star glints
                dc.PushTransform(new MatrixTransform(3.2, 0, 0, 3.2, 5.2, -2.5));
                dc.DrawGeometry(iceBrush, null, GlintStar);
                dc.Pop();
                dc.PushTransform(new MatrixTransform(3.0, 0, 0, 3.0, 36.2, 33.8));
                dc.DrawGeometry(goldBrush, null, GlintStar);
                dc.Pop();

                dc.Pop();
            });

            _hoverBezelSprite = RenderSprite(px, px, dc =>
            {
                dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, Pad * scale, Pad * scale));
                dc.DrawGeometry(null, bezelInnerPen, BezelOuter);
                dc.Pop();
            });

            _flashSprite = RenderSprite(76, 76, dc =>
            {
                dc.PushTransform(new MatrixTransform(2.0, 0, 0, 2.0, 0, 0));
                dc.PushClip(GlareClip);
                dc.DrawRectangle(flashBrush, null, new Rect(0, 0, BoxSize, BoxSize));
                dc.Pop();
                dc.Pop();
            });

            _iceStarSprites = BakeStarLevels(iceStarRgb, 232);
            _goldStarSprites = BakeStarLevels(goldStarRgb, 236);
        }

        void UpdateTimers()
        {
            if (_active && IsLoaded && !IsReducedMotion)
            {
                if (!_idleTimer.IsEnabled) _idleTimer.Start();
                if (NeedsAnimationFrame()) EnsureAnimating();
            }
            else
            {
                StopAll();
            }
        }

        void EnsureAnimating()
        {
            if (!_active || !IsLoaded || IsReducedMotion || _animTimer.IsEnabled) return;
            _animClock.Restart();
            _lastTickSec = 0;
            _animTimer.Start();
        }

        void StopAll()
        {
            _idleTimer.Stop();
            StopAnimTimer();
        }

        void StopAnimTimer()
        {
            if (_animTimer.IsEnabled)
                _animTimer.Stop();
            _animClock.Reset();
            _lastTickSec = 0;
        }

        bool NeedsAnimationFrame()
        {
            if (_hovered || _hoverBlend > 0.01 || _hoverShiver > 0.001 || _clickPop > 0.001 || _clickFlash > 0.001 || _glareProgress >= 0.0)
                return true;

            for (int i = 0; i < _specks.Length; i++)
                if (_specks[i].Active) return true;

            return false;
        }

        void OnAnimTick(object? sender, EventArgs e)
        {
            if (!_active || IsReducedMotion)
            {
                StopAll();
                return;
            }

            double now = _animClock.Elapsed.TotalSeconds;
            double dt = now - _lastTickSec;
            if (dt <= 0.0) return;
            _lastTickSec = now;
            dt = Math.Clamp(dt, 0.0, 0.06);

            double hoverTarget = _hovered ? 1.0 : 0.0;
            _hoverBlend += (hoverTarget - _hoverBlend) * Math.Min(1.0, dt * 10.0);
            if (!_hovered && _hoverBlend < 0.01) _hoverBlend = 0.0;

            _hoverShiver = Math.Max(0.0, _hoverShiver - dt * 2.6);
            _clickPop = Math.Max(0.0, _clickPop - dt * 3.0);
            _clickFlash = Math.Max(0.0, _clickFlash - dt * 2.8);

            double scale = 1.0 + _hoverBlend * 0.035;
            if (_hoverShiver > 0.0)
                scale += Math.Sin(_hoverShiver * Math.PI * 3.5) * 0.025 * _hoverShiver;
            if (_clickPop > 0.0)
                scale += Math.Sin(_clickPop * Math.PI) * 0.095;
            _pulseTransform.ScaleX = scale;
            _pulseTransform.ScaleY = scale;

            if (_glareProgress >= 0.0)
            {
                _glareProgress += dt / (_hovered ? 0.90 : 1.25);
                if (_glareProgress >= 1.0)
                    _glareProgress = -1.0;
            }

            double drag = Math.Exp(-1.8 * dt);
            for (int i = 0; i < _specks.Length; i++)
            {
                ref Speck s = ref _specks[i];
                if (!s.Active) continue;

                s.Age += dt;
                if (s.Age >= s.Life)
                {
                    s.Active = false;
                    continue;
                }

                s.Vx *= drag;
                s.Vy = s.Vy * drag + 32.0 * dt;
                s.X += s.Vx * dt;
                s.Y += s.Vy * dt;
            }

            InvalidateVisual();

            if (!NeedsAnimationFrame())
                StopAnimTimer();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!_active) return;

            double w = ActualWidth > 1 ? ActualWidth : BoxSize;
            double h = ActualHeight > 1 ? ActualHeight : BoxSize;
            double sx = w / BoxSize;
            double sy = h / BoxSize;
            bool scaled = Math.Abs(sx - 1.0) > 0.01 || Math.Abs(sy - 1.0) > 0.01;

            if (scaled)
                dc.PushTransform(new ScaleTransform(sx, sy));

            // 1. Pre-baked static frozen logo overlay (1 texture blit!)
            if (_staticSprite is not null)
                dc.DrawImage(_staticSprite, StaticRect);

            // 2. Active diagonal glare sweep (only drawn during sweep or static reduced-motion frame)
            double glareOffset = IsReducedMotion
                ? -2.0
                : (_glareProgress >= 0.0 ? -36.0 + EaseInOut(_glareProgress) * 76.0 : -60.0);

            if (glareOffset > -50.0)
            {
                dc.PushClip(GlareClip);
                _glareTransform.Matrix = new Matrix(1, 0, 0, 1, glareOffset, 0);
                dc.PushTransform(_glareTransform);
                dc.DrawGeometry(_glareBrush, null, GlareBands);
                dc.Pop();
                dc.Pop();
            }

            // 3. Hover bezel brighten (single blit)
            if (_hoverBlend > 0.05 && _hoverBezelSprite is not null)
                dc.DrawImage(_hoverBezelSprite, StaticRect);

            // 4. Click flash overlay (single blit)
            if (_clickFlash > 0.12 && _flashSprite is not null)
                dc.DrawImage(_flashSprite, new Rect(0, 0, BoxSize, BoxSize));

            // 5. Fluttering snow & champagne-gold sparkle specks (pre-baked alpha sprites, zero PushOpacity)
            for (int i = 0; i < _specks.Length; i++)
            {
                ref readonly Speck s = ref _specks[i];
                if (!s.Active) continue;

                double lifeT = 1.0 - s.Age / s.Life;
                if (lifeT <= 0.08) continue;

                int level = Math.Clamp((int)(lifeT * OpacityLevels), 0, OpacityLevels - 1);
                double r = s.Size * (0.55 + 0.5 * lifeT);
                BitmapSource sprite = s.Gold ? _goldStarSprites[level] : _iceStarSprites[level];
                dc.DrawImage(sprite, new Rect(s.X - r, s.Y - r, r * 2.0, r * 2.0));
            }

            if (scaled)
                dc.Pop();
        }

        static double EaseInOut(double t) => t * t * (3.0 - 2.0 * t);

        static BitmapSource[] BakeStarLevels(Color rgb, byte maxAlpha)
        {
            const int size = 20;
            var list = new BitmapSource[OpacityLevels];
            for (int i = 0; i < OpacityLevels; i++)
            {
                byte a = (byte)(maxAlpha * (i + 1) / OpacityLevels);
                var brush = FrozenSolid(Color.FromArgb(a, rgb.R, rgb.G, rgb.B));
                list[i] = RenderSprite(size, size, dc =>
                {
                    dc.PushTransform(new MatrixTransform(size * 0.44, 0, 0, size * 0.44, size * 0.5, size * 0.5));
                    dc.DrawGeometry(brush, null, GlintStar);
                    dc.Pop();
                });
            }
            return list;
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

        static Geometry CreateFacetedBezel(double x, double y, double w, double h, double c)
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                ctx.BeginFigure(new Point(x + c, y), false, true);
                ctx.LineTo(new Point(x + w - c, y), true, false);
                ctx.LineTo(new Point(x + w, y + c), true, false);
                ctx.LineTo(new Point(x + w, y + h - c), true, false);
                ctx.LineTo(new Point(x + w - c, y + h), true, false);
                ctx.LineTo(new Point(x + c, y + h), true, false);
                ctx.LineTo(new Point(x, y + h - c), true, false);
                ctx.LineTo(new Point(x, y + c), true, false);
            }
            g.Freeze();
            return g;
        }

        static Geometry CreateRoundedClip(double x, double y, double w, double h, double r)
        {
            var g = new RectangleGeometry(new Rect(x, y, w, h), r, r);
            g.Freeze();
            return g;
        }

        static Geometry CreateGlareBands()
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                ctx.BeginFigure(new Point(12, -4), true, true);
                ctx.LineTo(new Point(20, -4), true, false);
                ctx.LineTo(new Point(4, 42), true, false);
                ctx.LineTo(new Point(-4, 42), true, false);

                ctx.BeginFigure(new Point(23, -4), true, true);
                ctx.LineTo(new Point(26, -4), true, false);
                ctx.LineTo(new Point(10, 42), true, false);
                ctx.LineTo(new Point(7, 42), true, false);
            }
            g.Freeze();
            return g;
        }

        static Geometry CreateFrostCracks()
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                ctx.BeginFigure(new Point(1.2, 32.5), false, false);
                ctx.LineTo(new Point(5.8, 30.2), true, false);
                ctx.LineTo(new Point(8.4, 31.6), true, false);
                ctx.BeginFigure(new Point(5.8, 30.2), false, false);
                ctx.LineTo(new Point(7.4, 26.8), true, false);

                ctx.BeginFigure(new Point(36.8, 9.2), false, false);
                ctx.LineTo(new Point(32.8, 11.4), true, false);
                ctx.LineTo(new Point(30.8, 10.6), true, false);

                ctx.BeginFigure(new Point(35.8, 36.2), false, false);
                ctx.LineTo(new Point(31.8, 32.4), true, false);
                ctx.LineTo(new Point(29.0, 33.4), true, false);
            }
            g.Freeze();
            return g;
        }

        static Geometry CreateCornerNotches()
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                ctx.BeginFigure(new Point(-1.8, 6.2), false, false);
                ctx.LineTo(new Point(-1.8, 10.6), true, false);
                ctx.BeginFigure(new Point(39.8, 27.4), false, false);
                ctx.LineTo(new Point(39.8, 31.8), true, false);
                ctx.BeginFigure(new Point(30.0, 39.5), false, false);
                ctx.LineTo(new Point(33.4, 39.5), true, false);
            }
            g.Freeze();
            return g;
        }

        static Geometry CreateSnowCap()
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                ctx.BeginFigure(new Point(-2.2, 4.6), true, true);
                ctx.QuadraticBezierTo(new Point(-2.6, 0.2), new Point(2.8, -1.6), true, false);
                ctx.QuadraticBezierTo(new Point(8.6, -5.0), new Point(15.2, -2.4), true, false);
                ctx.QuadraticBezierTo(new Point(22.4, -6.0), new Point(28.8, -2.2), true, false);
                ctx.QuadraticBezierTo(new Point(35.2, -3.8), new Point(38.8, 0.8), true, false);
                ctx.QuadraticBezierTo(new Point(41.2, 3.8), new Point(39.0, 6.6), true, false);
                ctx.QuadraticBezierTo(new Point(36.2, 7.6), new Point(34.0, 5.2), true, false);
                ctx.QuadraticBezierTo(new Point(30.4, 3.8), new Point(27.2, 5.4), true, false);
                ctx.QuadraticBezierTo(new Point(22.2, 6.4), new Point(18.0, 4.0), true, false);
                ctx.QuadraticBezierTo(new Point(13.4, 5.6), new Point(9.2, 4.2), true, false);
                ctx.QuadraticBezierTo(new Point(4.6, 3.8), new Point(1.6, 6.2), true, false);
                ctx.QuadraticBezierTo(new Point(-0.8, 7.2), new Point(-2.2, 4.6), true, false);
            }
            g.Freeze();
            return g;
        }

        static Geometry CreateSnowCapRim()
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                ctx.BeginFigure(new Point(1.2, 0.8), false, false);
                ctx.QuadraticBezierTo(new Point(8.6, -3.6), new Point(15.2, -1.2), true, false);
                ctx.QuadraticBezierTo(new Point(22.4, -4.6), new Point(28.6, -1.0), true, false);
                ctx.QuadraticBezierTo(new Point(34.2, -2.4), new Point(37.4, 1.4), true, false);
            }
            g.Freeze();
            return g;
        }

        static Geometry CreateIcicles()
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                AddIcicle(ctx, 5.8, 37.8, 2.8, 6.2);
                AddIcicle(ctx, 13.0, 38.2, 2.3, 4.6);
                AddIcicle(ctx, 21.8, 38.2, 3.0, 7.8);
                AddIcicle(ctx, 30.8, 37.8, 2.4, 5.4);
            }
            g.Freeze();
            return g;
        }

        static void AddIcicle(StreamGeometryContext ctx, double cx, double topY, double halfBase, double length)
        {
            ctx.BeginFigure(new Point(cx - halfBase * 0.55, topY), true, true);
            ctx.LineTo(new Point(cx + halfBase * 0.55, topY), true, false);
            ctx.QuadraticBezierTo(new Point(cx + halfBase * 0.25, topY + length * 0.55), new Point(cx, topY + length), true, false);
            ctx.QuadraticBezierTo(new Point(cx - halfBase * 0.25, topY + length * 0.55), new Point(cx - halfBase * 0.55, topY), true, false);
        }

        static Geometry CreateIcicleHighlights()
        {
            var g = new StreamGeometry();
            using (StreamGeometryContext ctx = g.Open())
            {
                ctx.BeginFigure(new Point(5.2, 38.6), false, false);
                ctx.LineTo(new Point(5.6, 42.4), true, false);
                ctx.BeginFigure(new Point(21.1, 39.0), false, false);
                ctx.LineTo(new Point(21.6, 44.2), true, false);
                ctx.BeginFigure(new Point(30.3, 38.6), false, false);
                ctx.LineTo(new Point(30.6, 41.8), true, false);
            }
            g.Freeze();
            return g;
        }

        static Geometry CreateGlintStar()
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
                    new GradientStop(mid, 0.52),
                    new GradientStop(outer, 1.0),
                ],
            };
            b.Freeze();
            return b;
        }

        static Brush FrozenVertical(Color top, Color bottom)
        {
            var b = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                [
                    new GradientStop(top, 0.0),
                    new GradientStop(bottom, 1.0),
                ],
            };
            b.Freeze();
            return b;
        }

        static Brush FrozenDiagonal(Color topLeft, Color mid, Color bottomRight)
        {
            var b = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops =
                [
                    new GradientStop(topLeft, 0.0),
                    new GradientStop(mid, 0.5),
                    new GradientStop(bottomRight, 1.0),
                ],
            };
            b.Freeze();
            return b;
        }

        static Brush FrozenGlare(Color center)
        {
            var transparent = Color.FromArgb(0, center.R, center.G, center.B);
            var b = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0),
                GradientStops =
                [
                    new GradientStop(transparent, 0.0),
                    new GradientStop(center, 0.5),
                    new GradientStop(transparent, 1.0),
                ],
            };
            b.Freeze();
            return b;
        }
    }
}
