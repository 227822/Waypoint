using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Waypoint;

/// <summary>
/// Freezes the 38×38 sidebar Waypoint emblem with a crisp crystalline bezel, painted icy radial halo, translucent frost
/// sheen, shimmering diagonal ice-glass glare streak, delicate corner frost cracks, puffy snow cap, and tiny icicles.
/// Purely visual and click-through; zero idle CPU when inactive or under reduced motion.
/// </summary>
public sealed class ChristmasLogoEffect
{
    Grid? _host;
    FrozenLogoOverlay? _overlay;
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
        _overlay = new FrozenLogoOverlay();
        _overlay.SetActive(_active);
        logoHost.Children.Add(_overlay);
    }

    public void Detach()
    {
        if (_overlay is not null)
        {
            _overlay.SetActive(false);
            if (_host is not null)
                _host.Children.Remove(_overlay);
            _overlay = null;
        }
        _host = null;
    }

    public void SetActive(bool active)
    {
        _active = active;
        _overlay?.SetActive(active);
    }

    public void RefreshPalette()
    {
        _overlay?.RefreshPalette();
    }

    sealed class FrozenLogoOverlay : FrameworkElement
    {
        const double BoxSize = 38.0;
        const double Bevel = 5.5;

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

        readonly MatrixTransform _glareTransform = new();
        readonly MatrixTransform _glintTopTransform = new();
        readonly MatrixTransform _glintBottomTransform = new();

        bool _active;
        bool _hooked;
        double _time;
        TimeSpan? _lastRenderingTime;

        Brush _haloBrush = Brushes.Transparent;
        Brush _sheenBrush = Brushes.Transparent;
        Brush _glareBrush = Brushes.Transparent;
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

        static bool IsReducedMotion => Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation;

        public FrozenLogoOverlay()
        {
            IsHitTestVisible = false;
            Focusable = false;
            ClipToBounds = false;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            Margin = new Thickness(0);
            Visibility = Visibility.Collapsed;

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
                DetachRendering();
                Visibility = Visibility.Collapsed;
                InvalidateVisual();
                return;
            }

            if (_time <= 0)
                _time = 1.1;

            Visibility = Visibility.Visible;
            UpdateRenderingHook();
            InvalidateVisual();
        }

        public void RefreshPalette()
        {
            bool dark = Theme.IsDark;

            if (dark)
            {
                _haloBrush = FrozenRadial(
                    Color.FromArgb(118, 130, 224, 255),
                    Color.FromArgb(52, 86, 186, 240),
                    Color.FromArgb(0, 64, 150, 220));

                _sheenBrush = FrozenDiagonal(
                    Color.FromArgb(46, 214, 245, 255),
                    Color.FromArgb(14, 128, 214, 255),
                    Color.FromArgb(34, 96, 186, 240));

                _glareBrush = FrozenGlare(Color.FromArgb(104, 240, 251, 255));

                _bezelOuterPen = FrozenPen(Color.FromArgb(182, 162, 228, 255), 1.35);
                _bezelInnerPen = FrozenPen(Color.FromArgb(128, 240, 251, 255), 0.75);
                _notchPen = FrozenPen(Color.FromArgb(204, 238, 250, 255), 0.9);
                _crackPen = FrozenPen(Color.FromArgb(142, 214, 244, 255), 0.7);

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

                _glintBrushes = OpacityBrushes(Color.FromRgb(244, 252, 255), [92, 168, 240]);
            }
            else
            {
                // Light sidebar (#E9EDF2): crisp slate-cyan rim and outline keep ice, snow cap and icicles distinct.
                _haloBrush = FrozenRadial(
                    Color.FromArgb(92, 92, 174, 224),
                    Color.FromArgb(40, 118, 192, 234),
                    Color.FromArgb(0, 148, 208, 242));

                _sheenBrush = FrozenDiagonal(
                    Color.FromArgb(44, 232, 248, 255),
                    Color.FromArgb(16, 108, 184, 228),
                    Color.FromArgb(32, 82, 152, 204));

                _glareBrush = FrozenGlare(Color.FromArgb(118, 255, 255, 255));

                _bezelOuterPen = FrozenPen(Color.FromArgb(212, 74, 144, 196), 1.4);
                _bezelInnerPen = FrozenPen(Color.FromArgb(196, 244, 251, 255), 0.85);
                _notchPen = FrozenPen(Color.FromArgb(224, 58, 124, 178), 0.9);
                _crackPen = FrozenPen(Color.FromArgb(170, 230, 246, 255), 0.75);

                _snowCapBrush = FrozenVertical(
                    Color.FromArgb(252, 255, 255, 255),
                    Color.FromArgb(244, 206, 228, 246));
                _snowCapOutlinePen = FrozenPen(Color.FromArgb(182, 102, 152, 196), 0.75);
                _snowCapRimPen = FrozenPen(Color.FromArgb(238, 255, 255, 255), 0.95);

                _icicleBrush = FrozenVertical(
                    Color.FromArgb(220, 228, 245, 255),
                    Color.FromArgb(186, 108, 178, 222));
                _icicleEdgePen = FrozenPen(Color.FromArgb(192, 78, 138, 186), 0.6);
                _icicleHighlightPen = FrozenPen(Color.FromArgb(232, 255, 255, 255), 0.6);

                _glintBrushes = OpacityBrushes(Color.FromRgb(76, 146, 200), [84, 148, 212]);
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

            _time += Math.Clamp(dt, 0.0, 0.05);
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

            // 1. Painted icy cyan radial glow halo behind/around the emblem (no blur cost)
            dc.DrawEllipse(_haloBrush, null, new Point(BoxSize * 0.5, BoxSize * 0.52), 26.5, 25.5);

            // 2. Translucent glacial ice-glass sheen + animated diagonal glare streak clipped inside the emblem
            dc.PushClip(GlareClip);
            dc.DrawRectangle(_sheenBrush, null, new Rect(0, 0, BoxSize, BoxSize));

            double glareOffset;
            if (IsReducedMotion)
            {
                glareOffset = -2.0;
            }
            else
            {
                // Smooth sweep every 5.2 seconds
                double cycle = _time % 5.2;
                double progress = cycle < 1.35 ? cycle / 1.35 : -1.0;
                glareOffset = progress >= 0 ? -36.0 + EaseInOut(progress) * 76.0 : -60.0;
            }

            if (glareOffset > -50.0)
            {
                _glareTransform.Matrix = new Matrix(1, 0, 0, 1, glareOffset, 0);
                dc.PushTransform(_glareTransform);
                dc.DrawGeometry(_glareBrush, null, GlareBands);
                dc.Pop();
            }

            // 3. Delicate frost crack lines near corners
            dc.DrawGeometry(null, _crackPen, FrostCracks);
            dc.Pop(); // end clip

            // 4. Faceted crystalline ice bezel framing the emblem
            dc.DrawGeometry(null, _bezelOuterPen, BezelOuter);
            dc.DrawGeometry(null, _bezelInnerPen, BezelInner);
            dc.DrawGeometry(null, _notchPen, CornerNotches);

            // 5. Delicate hanging icicles along the bottom edge
            dc.DrawGeometry(_icicleBrush, _icicleEdgePen, Icicles);
            dc.DrawGeometry(null, _icicleHighlightPen, IcicleHighlights);

            // 6. Cozy puffy snow cap perched across the top edge
            dc.DrawGeometry(_snowCapBrush, _snowCapOutlinePen, SnowCapBody);
            dc.DrawGeometry(null, _snowCapRimPen, SnowCapRim);

            // 7. Two tiny twinkling crystal star glints
            double p1 = IsReducedMotion ? 0.88 : 0.5 + 0.5 * Math.Sin(_time * 2.1);
            double p2 = IsReducedMotion ? 0.72 : 0.5 + 0.5 * Math.Sin(_time * 2.6 + 2.3);
            DrawGlint(dc, _glintTopTransform, 5.2, -2.5, 3.0 * (0.7 + 0.35 * p1), p1);
            DrawGlint(dc, _glintBottomTransform, 36.2, 33.8, 2.8 * (0.7 + 0.35 * p2), p2);

            if (Math.Abs(sx - 1.0) > 0.01 || Math.Abs(sy - 1.0) > 0.01)
                dc.Pop();
        }

        void DrawGlint(DrawingContext dc, MatrixTransform transform, double x, double y, double scale, double pulse)
        {
            if (_glintBrushes.Length == 0 || pulse < 0.25) return;
            int idx = Math.Clamp((int)((pulse - 0.25) / 0.75 * _glintBrushes.Length), 0, _glintBrushes.Length - 1);
            transform.Matrix = new Matrix(scale, 0, 0, scale, x, y);
            dc.PushTransform(transform);
            dc.DrawGeometry(_glintBrushes[idx], null, GlintStar);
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
