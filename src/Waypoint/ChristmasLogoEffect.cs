using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Waypoint;

/// <summary>
/// Freezes the 38×38 sidebar Waypoint emblem with a crisp crystalline bezel, breathing icy radial halo, translucent
/// frost sheen, shimmering diagonal ice-glass glare streak, corner frost cracks, puffy snow cap, tiny icicles, and
/// interactive hover/click frost shimmer, micro-pulse, and snow-cap sparkle bursts.
/// Purely visual and passive (never swallows events); zero idle CPU when inactive or under reduced motion.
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
        const int SpeckPoolSize = 28;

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
            public MatrixTransform Transform;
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

        readonly ScaleTransform _pulseTransform;
        readonly MatrixTransform _glareTransform = new();
        readonly MatrixTransform _glintTopTransform = new();
        readonly MatrixTransform _glintBottomTransform = new();
        readonly Speck[] _specks = new Speck[SpeckPoolSize];
        readonly Random _rng = new(12252026);
        int _speckCursor;

        bool _active;
        bool _hooked;
        bool _hovered;
        double _hoverBlend;
        double _hoverShiver;
        double _clickPop;
        double _clickFlash;
        double _glareTimer = 1.05;
        double _glareProgress = -1.0;
        double _idleSpeckTimer = 1.4;
        double _time;
        TimeSpan? _lastRenderingTime;

        Brush _haloBrush = Brushes.Transparent;
        Brush _sheenBrush = Brushes.Transparent;
        Brush _glareBrush = Brushes.Transparent;
        Brush _flashBrush = Brushes.Transparent;
        Pen _bezelOuterPen = new();
        Pen _bezelInnerPen = new();
        Pen _notchPen = new();
        Pen _crackPen = new();
        Brush _snowCapBrush = Brushes.Transparent;
        Pen _snowCapOutlinePen = new();
        Pen _snowCapRimPen = new();
        Brush _icicleBrush = Brushes.Transparent;
        Pen _icicleEdgePen = new();
        Pen _icicleHighlightPen = new();
        Brush[] _glintBrushes = [];
        Brush _goldGlintBrush = Brushes.Transparent;
        Brush _speckIceBrush = Brushes.Transparent;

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

            for (int i = 0; i < _specks.Length; i++)
                _specks[i].Transform = new MatrixTransform();

            RefreshPalette();

            Loaded += (_, _) => UpdateRenderingHook();
            Unloaded += (_, _) => DetachRendering();
        }

        public void SetActive(bool active)
        {
            _active = active;
            _lastRenderingTime = null;

            if (!_active)
            {
                _hovered = false;
                _hoverBlend = 0;
                _hoverShiver = 0;
                _clickPop = 0;
                _clickFlash = 0;
                for (int i = 0; i < _specks.Length; i++) _specks[i].Active = false;
                _pulseTransform.ScaleX = 1.0;
                _pulseTransform.ScaleY = 1.0;
                DetachRendering();
                Visibility = Visibility.Collapsed;
                InvalidateVisual();
                return;
            }

            if (_time <= 0)
                _time = 1.1;

            _glareProgress = 0.0;
            Visibility = Visibility.Visible;
            UpdateRenderingHook();
            InvalidateVisual();
        }

        public void OnHoverEnter()
        {
            _hovered = true;
            if (!_active || IsReducedMotion) return;

            _hoverShiver = 1.0;
            _glareProgress = 0.0;
            _glareTimer = 0.0;
            SpawnSpeckBurst(count: 7, speedMin: 18, speedMax: 44, fromCap: true);
        }

        public void OnHoverLeave()
        {
            _hovered = false;
        }

        public void OnLogoClick()
        {
            if (!_active || IsReducedMotion) return;

            _clickPop = 1.0;
            _clickFlash = 1.0;
            _glareProgress = 0.0;
            _glareTimer = 0.0;
            SpawnSpeckBurst(count: 11, speedMin: 26, speedMax: 68, fromCap: false);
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
                s.Life = 0.55 + _rng.NextDouble() * 0.45;
                s.Size = 1.6 + _rng.NextDouble() * 1.9;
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
            s.Life = 1.15 + _rng.NextDouble() * 0.65;
            s.Size = 1.3 + _rng.NextDouble() * 1.2;
            s.Gold = _rng.NextDouble() < 0.3;
        }

        public void RefreshPalette()
        {
            bool dark = Theme.IsDark;

            if (dark)
            {
                _haloBrush = FrozenRadial(
                    Color.FromArgb(124, 130, 224, 255),
                    Color.FromArgb(56, 86, 186, 240),
                    Color.FromArgb(0, 64, 150, 220));

                _sheenBrush = FrozenDiagonal(
                    Color.FromArgb(46, 214, 245, 255),
                    Color.FromArgb(14, 128, 214, 255),
                    Color.FromArgb(34, 96, 186, 240));

                _glareBrush = FrozenGlare(Color.FromArgb(116, 240, 251, 255));
                _flashBrush = FrozenRadial(
                    Color.FromArgb(156, 248, 254, 255),
                    Color.FromArgb(88, 230, 188, 102),
                    Color.FromArgb(0, 140, 224, 255));

                _bezelOuterPen = FrozenPen(Color.FromArgb(192, 162, 228, 255), 1.35);
                _bezelInnerPen = FrozenPen(Color.FromArgb(136, 240, 251, 255), 0.75);
                _notchPen = FrozenPen(Color.FromArgb(212, 238, 250, 255), 0.9);
                _crackPen = FrozenPen(Color.FromArgb(146, 214, 244, 255), 0.7);

                _snowCapBrush = FrozenVertical(
                    Color.FromArgb(248, 248, 252, 255),
                    Color.FromArgb(236, 198, 228, 248));
                _snowCapOutlinePen = FrozenPen(Color.FromArgb(165, 130, 192, 232), 0.65);
                _snowCapRimPen = FrozenPen(Color.FromArgb(228, 255, 255, 255), 0.9);

                _icicleBrush = FrozenVertical(
                    Color.FromArgb(204, 224, 246, 255),
                    Color.FromArgb(164, 122, 206, 245));
                _icicleEdgePen = FrozenPen(Color.FromArgb(170, 134, 212, 248), 0.55);
                _icicleHighlightPen = FrozenPen(Color.FromArgb(220, 250, 254, 255), 0.55);

                _glintBrushes = OpacityBrushes(Color.FromRgb(244, 252, 255), [96, 174, 244]);
                _goldGlintBrush = FrozenSolid(Color.FromArgb(236, 238, 196, 102));
                _speckIceBrush = FrozenSolid(Color.FromArgb(232, 228, 248, 255));
            }
            else
            {
                // Light Snowy Alpine theme: crisp evergreen-tinted sidebar underneath so bright frost & gold read sharply.
                _haloBrush = FrozenRadial(
                    Color.FromArgb(98, 104, 188, 232),
                    Color.FromArgb(44, 128, 200, 238),
                    Color.FromArgb(0, 148, 208, 242));

                _sheenBrush = FrozenDiagonal(
                    Color.FromArgb(44, 232, 248, 255),
                    Color.FromArgb(16, 108, 184, 228),
                    Color.FromArgb(32, 82, 152, 204));

                _glareBrush = FrozenGlare(Color.FromArgb(128, 255, 255, 255));
                _flashBrush = FrozenRadial(
                    Color.FromArgb(148, 255, 255, 255),
                    Color.FromArgb(78, 230, 186, 98),
                    Color.FromArgb(0, 130, 206, 242));

                _bezelOuterPen = FrozenPen(Color.FromArgb(216, 150, 222, 252), 1.4);
                _bezelInnerPen = FrozenPen(Color.FromArgb(204, 246, 252, 255), 0.85);
                _notchPen = FrozenPen(Color.FromArgb(228, 240, 250, 255), 0.9);
                _crackPen = FrozenPen(Color.FromArgb(170, 230, 246, 255), 0.75);

                _snowCapBrush = FrozenVertical(
                    Color.FromArgb(252, 255, 255, 255),
                    Color.FromArgb(244, 206, 228, 246));
                _snowCapOutlinePen = FrozenPen(Color.FromArgb(178, 118, 174, 214), 0.75);
                _snowCapRimPen = FrozenPen(Color.FromArgb(238, 255, 255, 255), 0.95);

                _icicleBrush = FrozenVertical(
                    Color.FromArgb(220, 228, 245, 255),
                    Color.FromArgb(186, 128, 198, 236));
                _icicleEdgePen = FrozenPen(Color.FromArgb(186, 110, 176, 218), 0.6);
                _icicleHighlightPen = FrozenPen(Color.FromArgb(232, 255, 255, 255), 0.6);

                _glintBrushes = OpacityBrushes(Color.FromRgb(240, 250, 255), [98, 170, 240]);
                _goldGlintBrush = FrozenSolid(Color.FromArgb(238, 242, 198, 96));
                _speckIceBrush = FrozenSolid(Color.FromArgb(230, 228, 248, 255));
            }

            UpdateRenderingHook();
            if (_active)
                InvalidateVisual();
        }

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

            // Smooth hover aura blend
            double hoverTarget = _hovered ? 1.0 : 0.0;
            _hoverBlend += (hoverTarget - _hoverBlend) * Math.Min(1.0, dt * 10.0);

            // Hover micro-shiver & click joyful pop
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

            // Periodic glare sweep (and immediate sweep triggered on hover/click)
            _glareTimer += dt;
            if (_glareProgress >= 0.0)
            {
                _glareProgress += dt / (_hovered ? 0.92 : 1.3);
                if (_glareProgress >= 1.0)
                    _glareProgress = -1.0;
            }
            else if (_glareTimer >= 4.8)
            {
                _glareTimer = 0.0;
                _glareProgress = 0.0;
            }

            // Lazy ambient sparkle specks drifting off the snow cap
            _idleSpeckTimer -= dt;
            if (_idleSpeckTimer <= 0.0)
            {
                _idleSpeckTimer = _hovered ? 0.45 + _rng.NextDouble() * 0.35 : 1.55 + _rng.NextDouble() * 1.1;
                SpawnIdleSpeck();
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
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!_active) return;

            double w = ActualWidth > 1 ? ActualWidth : BoxSize;
            double h = ActualHeight > 1 ? ActualHeight : BoxSize;
            double sx = w / BoxSize;
            double sy = h / BoxSize;

            if (Math.Abs(sx - 1.0) > 0.01 || Math.Abs(sy - 1.0) > 0.01)
                dc.PushTransform(new ScaleTransform(sx, sy));

            // 1. Breathing icy cyan radial glow halo behind/around the emblem (brightens on hover/click)
            double breath = IsReducedMotion ? 1.0 : 0.90 + 0.12 * Math.Sin(_time * 1.65);
            double haloScale = breath + _hoverBlend * 0.16 + _clickFlash * 0.14;
            double haloOpacity = Math.Clamp(0.88 + _hoverBlend * 0.25 + _clickFlash * 0.3, 0.0, 1.0);
            dc.PushOpacity(haloOpacity);
            dc.DrawEllipse(_haloBrush, null, new Point(BoxSize * 0.5, BoxSize * 0.52), 26.5 * haloScale, 25.5 * haloScale);
            dc.Pop();

            // 2. Translucent glacial ice-glass sheen + animated diagonal glare streak clipped inside the emblem
            dc.PushClip(GlareClip);
            dc.DrawRectangle(_sheenBrush, null, new Rect(0, 0, BoxSize, BoxSize));

            double glareOffset;
            if (IsReducedMotion)
            {
                glareOffset = -2.0;
            }
            else if (_glareProgress >= 0.0)
            {
                glareOffset = -36.0 + EaseInOut(_glareProgress) * 76.0;
            }
            else
            {
                glareOffset = -60.0;
            }

            if (glareOffset > -50.0)
            {
                _glareTransform.Matrix = new Matrix(1, 0, 0, 1, glareOffset, 0);
                dc.PushTransform(_glareTransform);
                dc.DrawGeometry(_glareBrush, null, GlareBands);
                dc.Pop();
            }

            if (_clickFlash > 0.02)
            {
                dc.PushOpacity(_clickFlash * _clickFlash * 0.85);
                dc.DrawRectangle(_flashBrush, null, new Rect(0, 0, BoxSize, BoxSize));
                dc.Pop();
            }

            // 3. Delicate frost crack lines near corners
            dc.DrawGeometry(null, _crackPen, FrostCracks);
            dc.Pop(); // end clip

            // 4. Faceted crystalline ice bezel framing the emblem (extra bright crisp pass on hover/click)
            dc.DrawGeometry(null, _bezelOuterPen, BezelOuter);
            if (_hoverBlend > 0.03 || _clickFlash > 0.03)
            {
                dc.PushOpacity(Math.Clamp(_hoverBlend * 0.65 + _clickFlash * 0.7, 0.0, 1.0));
                dc.DrawGeometry(null, _bezelInnerPen, BezelOuter);
                dc.Pop();
            }
            dc.DrawGeometry(null, _bezelInnerPen, BezelInner);
            dc.DrawGeometry(null, _notchPen, CornerNotches);

            // 5. Delicate hanging icicles along the bottom edge
            dc.DrawGeometry(_icicleBrush, _icicleEdgePen, Icicles);
            dc.DrawGeometry(null, _icicleHighlightPen, IcicleHighlights);

            // 6. Cozy puffy snow cap perched across the top edge
            dc.DrawGeometry(_snowCapBrush, _snowCapOutlinePen, SnowCapBody);
            dc.DrawGeometry(null, _snowCapRimPen, SnowCapRim);

            // 7. Two twinkling crystal star glints (accented warmly with champagne gold on the lower corner)
            double boost = 1.0 + _hoverBlend * 0.45 + _clickFlash * 0.6;
            double p1 = IsReducedMotion ? 0.88 : 0.5 + 0.5 * Math.Sin(_time * 2.1);
            double p2 = IsReducedMotion ? 0.78 : 0.5 + 0.5 * Math.Sin(_time * 2.6 + 2.3);
            DrawGlint(dc, _glintTopTransform, 5.2, -2.5, 3.0 * (0.7 + 0.35 * p1) * boost, p1, gold: false);
            DrawGlint(dc, _glintBottomTransform, 36.2, 33.8, 2.8 * (0.7 + 0.35 * p2) * boost, p2, gold: true);

            // 8. Fluttering snow & champagne-gold sparkle specks
            for (int i = 0; i < _specks.Length; i++)
            {
                ref Speck s = ref _specks[i];
                if (!s.Active) continue;

                double lifeT = 1.0 - s.Age / s.Life;
                double alpha = lifeT * lifeT * 0.9;
                if (alpha <= 0.02) continue;

                double scale = s.Size * (0.55 + 0.5 * lifeT);
                s.Transform.Matrix = new Matrix(scale, 0, 0, scale, s.X, s.Y);
                dc.PushOpacity(alpha);
                dc.PushTransform(s.Transform);
                dc.DrawGeometry(s.Gold ? _goldGlintBrush : _speckIceBrush, null, GlintStar);
                dc.Pop();
                dc.Pop();
            }

            if (Math.Abs(sx - 1.0) > 0.01 || Math.Abs(sy - 1.0) > 0.01)
                dc.Pop();
        }

        void DrawGlint(DrawingContext dc, MatrixTransform transform, double x, double y, double scale, double pulse, bool gold)
        {
            if (pulse < 0.22) return;
            Brush brush;
            if (gold)
            {
                brush = _goldGlintBrush;
            }
            else
            {
                if (_glintBrushes.Length == 0) return;
                int idx = Math.Clamp((int)((pulse - 0.22) / 0.78 * _glintBrushes.Length), 0, _glintBrushes.Length - 1);
                brush = _glintBrushes[idx];
            }

            transform.Matrix = new Matrix(scale, 0, 0, scale, x, y);
            dc.PushTransform(transform);
            dc.DrawGeometry(brush, null, GlintStar);
            dc.Pop();
        }

        static double EaseInOut(double t) => t * t * (3.0 - 2.0 * t);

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
                // Primary angled specular streak
                ctx.BeginFigure(new Point(12, -4), true, true);
                ctx.LineTo(new Point(20, -4), true, false);
                ctx.LineTo(new Point(4, 42), true, false);
                ctx.LineTo(new Point(-4, 42), true, false);

                // Narrow companion glint streak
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
                // Bottom-left frost crack
                ctx.BeginFigure(new Point(1.2, 32.5), false, false);
                ctx.LineTo(new Point(5.8, 30.2), true, false);
                ctx.LineTo(new Point(8.4, 31.6), true, false);
                ctx.BeginFigure(new Point(5.8, 30.2), false, false);
                ctx.LineTo(new Point(7.4, 26.8), true, false);

                // Top-right micro crack below snow cap
                ctx.BeginFigure(new Point(36.8, 9.2), false, false);
                ctx.LineTo(new Point(32.8, 11.4), true, false);
                ctx.LineTo(new Point(30.8, 10.6), true, false);

                // Bottom-right micro crack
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
                // Tiny bright crystal ticks at opposite chamfered edges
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
                // Overhanging puffy multi-mound snow cap perched across the top edge
                ctx.BeginFigure(new Point(-2.2, 4.6), true, true);
                ctx.QuadraticBezierTo(new Point(-2.6, 0.2), new Point(2.8, -1.6), true, false);
                ctx.QuadraticBezierTo(new Point(8.6, -5.0), new Point(15.2, -2.4), true, false);
                ctx.QuadraticBezierTo(new Point(22.4, -6.0), new Point(28.8, -2.2), true, false);
                ctx.QuadraticBezierTo(new Point(35.2, -3.8), new Point(38.8, 0.8), true, false);
                ctx.QuadraticBezierTo(new Point(41.2, 3.8), new Point(39.0, 6.6), true, false);
                // Undulating fluffy bottom overhang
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
