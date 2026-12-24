using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Waypoint;

/// <summary>
/// Renders purely visual winter overlays on <see cref="MainWindow"/> without modifying any control template:
/// icy frost glaze/sheen/icicles on hovered buttons, interactive snow caps on visible cards clipped strictly
/// to ancestor <see cref="ScrollViewer"/> viewports, swaying/twinkling fairy lights along <c>StatusStrip</c>,
/// snow-cap fluff bursts on pointer sweep, and crystalline frost ripples on click.
/// </summary>
public sealed class ChristmasFrostOverlay
{
    const int MaxParticles = 96;
    const int MaxRipples = 8;
    const int MaxBulbStates = 64;

    static readonly double[] SnowBulbPhases = [0.0, 1.3, 2.7, 4.1, 5.2, 0.8, 2.1, 3.6];
    static readonly Geometry StarGlintGeometry = BuildStarGlintGeometry();

    MainWindow? _window;
    FrameworkElement? _adornedRoot;
    AdornerLayer? _adornerLayer;
    FrostAdorner? _adorner;
    ListBox? _sectionsList;
    Border? _sidebarBorder;
    Border? _statusStrip;
    Border? _branchChip;
    Border? _modeSwitch;

    readonly RoutedEventHandler _mouseEnterHandler;
    readonly RoutedEventHandler _mouseLeaveHandler;
    readonly MouseEventHandler _mouseMoveHandler;
    readonly ScrollChangedEventHandler _scrollChangedHandler;
    readonly SelectionChangedEventHandler _selectionChangedHandler;

    readonly List<HoverState> _hovers = [];
    readonly List<SnowCard> _cards = [];
    readonly FrostParticle[] _particles = new FrostParticle[MaxParticles];
    readonly ClickRipple[] _ripples = new ClickRipple[MaxRipples];
    readonly BulbPhysics[] _bulbs = new BulbPhysics[MaxBulbStates];

    readonly DispatcherTimer _discoveryTimer;
    readonly DispatcherTimer _deferredDiscoveryTimer;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Random _rng = new(20261225);

    bool _active;
    bool _renderingHooked;
    bool _dirtyCards = true;
    bool _reduceMotion;
    int _particleCursor;
    int _rippleCursor;
    double _lastFrameTime;
    double _lastTwinkleRedraw;
    double _lastFluffTime;

    FrostPalette _palette = FrostPalette.Create();

    public ChristmasFrostOverlay()
    {
        _mouseEnterHandler = OnPointerEntered;
        _mouseLeaveHandler = OnPointerLeft;
        _mouseMoveHandler = OnPreviewMouseMove;
        _scrollChangedHandler = OnScrollChanged;
        _selectionChangedHandler = OnSelectionChanged;

        _discoveryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(450),
        };
        _discoveryTimer.Tick += (_, _) =>
        {
            if (!_active || _window is null || !_window.IsVisible || _window.WindowState == WindowState.Minimized)
                return;
            RefreshCards();
            _adorner?.InvalidateVisual();
        };

        _deferredDiscoveryTimer = new DispatcherTimer(DispatcherPriority.Loaded)
        {
            Interval = TimeSpan.FromMilliseconds(90),
        };
        _deferredDiscoveryTimer.Tick += (_, _) =>
        {
            _deferredDiscoveryTimer.Stop();
            if (!_active)
                return;
            _dirtyCards = true;
            RefreshCards();
            _adorner?.InvalidateVisual();
        };
    }

    /// <summary>Attaches event hooks and prepares the window-level adorner overlay.</summary>
    public void Attach(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (_window is not null)
            Detach();

        _window = window;
        _sectionsList = window.FindName("Sections") as ListBox;
        _statusStrip = window.FindName("StatusStrip") as Border;
        _branchChip = window.FindName("BranchChip") as Border;
        _modeSwitch = window.FindName("ModeSwitch") as Border;
        _sidebarBorder = window.FindName("WindowLayout") is Grid layout &&
                         layout.Children.Count > 0 && layout.Children[0] is Border sb ? sb : null;

        window.Loaded += OnWindowLoaded;
        window.SizeChanged += OnWindowSizeChanged;
        window.StateChanged += OnWindowStateChanged;
        window.Deactivated += OnWindowDeactivated;
        window.AddHandler(UIElement.MouseEnterEvent, _mouseEnterHandler, handledEventsToo: true);
        window.AddHandler(UIElement.MouseLeaveEvent, _mouseLeaveHandler, handledEventsToo: true);
        window.AddHandler(UIElement.PreviewMouseMoveEvent, _mouseMoveHandler, handledEventsToo: true);
        window.AddHandler(ScrollViewer.ScrollChangedEvent, _scrollChangedHandler, handledEventsToo: true);
        window.AddHandler(Selector.SelectionChangedEvent, _selectionChangedHandler, handledEventsToo: true);

        RefreshPalette();

        if (window.IsLoaded)
            EnsureAdorner();
    }

    /// <summary>Unhooks all event handlers, stops timers/rendering, and removes the adorner.</summary>
    public void Detach()
    {
        StopActivity();

        if (_window is { } window)
        {
            window.Loaded -= OnWindowLoaded;
            window.SizeChanged -= OnWindowSizeChanged;
            window.StateChanged -= OnWindowStateChanged;
            window.Deactivated -= OnWindowDeactivated;
            window.RemoveHandler(UIElement.MouseEnterEvent, _mouseEnterHandler);
            window.RemoveHandler(UIElement.MouseLeaveEvent, _mouseLeaveHandler);
            window.RemoveHandler(UIElement.PreviewMouseMoveEvent, _mouseMoveHandler);
            window.RemoveHandler(ScrollViewer.ScrollChangedEvent, _scrollChangedHandler);
            window.RemoveHandler(Selector.SelectionChangedEvent, _selectionChangedHandler);
        }

        RemoveAdorner();

        _sectionsList = null;
        _sidebarBorder = null;
        _statusStrip = null;
        _branchChip = null;
        _modeSwitch = null;
        _window = null;
    }

    /// <summary>Activates or deactivates rendering and discovery with zero idle overhead when inactive.</summary>
    public void SetActive(bool active)
    {
        if (_active == active)
            return;

        _active = active;

        if (active)
        {
            _reduceMotion = Theme.Current.ReduceMotion;
            EnsureAdorner();
            RefreshPalette();
            _dirtyCards = true;
            _lastFrameTime = _clock.Elapsed.TotalSeconds;
            _lastTwinkleRedraw = _lastFrameTime;

            if (_window is { IsLoaded: true })
                RefreshCards();

            if (_adorner is not null)
            {
                _adorner.Visibility = Visibility.Visible;
                _adorner.InvalidateVisual();
            }

            _discoveryTimer.Start();
            UpdateRenderingHook();
        }
        else
        {
            StopActivity();
        }
    }

    /// <summary>Rebuilds cached frozen brushes and pens to match the active light/dark theme and scheme.</summary>
    public void RefreshPalette()
    {
        _reduceMotion = Theme.Current.ReduceMotion;
        _palette = FrostPalette.Create();
        UpdateRenderingHook();

        if (_active)
        {
            _dirtyCards = true;
            _adorner?.InvalidateVisual();
        }
    }

    /// <summary>Passively notifies the frost overlay of pointer movement for swaying fairy lights and snow-cap fluff.</summary>
    public void NotifyPointerMove(Point position, Vector velocity)
    {
        if (!_active || _reduceMotion || _adornedRoot is null)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        double speed = velocity.Length;

        // Nudge nearby StatusStrip fairy-light bulbs so they gently swing and flare brighter.
        if (_statusStrip is not null && TryGetBounds(_statusStrip, _adornedRoot, out var stripRect))
        {
            if (position.Y >= stripRect.Top - 16 && position.Y <= stripRect.Top + 28 &&
                position.X >= stripRect.Left - 12 && position.X <= stripRect.Right + 12)
            {
                const double spacing = 54.0;
                int bulbCount = Math.Min(MaxBulbStates, Math.Max(2, (int)(stripRect.Width / spacing)));
                double step = stripRect.Width / bulbCount;
                for (int i = 0; i < bulbCount; i++)
                {
                    double bx = stripRect.Left + (i + 0.5) * step;
                    double by = stripRect.Top + 3.8;
                    double dx = position.X - bx;
                    double dy = position.Y - by;
                    double distSq = dx * dx + dy * dy;
                    if (distSq < 42.0 * 42.0)
                    {
                        double falloff = 1.0 - Math.Sqrt(distSq) / 42.0;
                        double push = Math.Clamp(velocity.X * 0.015, -16.0, 16.0) * falloff;
                        _bulbs[i].SwayVel += push;
                        _bulbs[i].GlowBoost = Math.Min(1.0, Math.Max(_bulbs[i].GlowBoost, falloff * 0.95));
                    }
                }
            }
        }

        // Sweep across card snow caps to fluff crests and release a delicate puff of snow specks.
        if (speed > 45.0 && now - _lastFluffTime > 0.045)
        {
            for (int i = 0; i < _cards.Count; i++)
            {
                var card = _cards[i];
                if (card.IsStatusStrip || !TryGetBounds(card.Element, _adornedRoot, out var rect))
                    continue;
                if (position.X >= rect.Left - 6 && position.X <= rect.Right + 6 &&
                    position.Y >= rect.Top - 14 && position.Y <= rect.Top + 12)
                {
                    card.Fluff = Math.Min(1.0, card.Fluff + 0.55);
                    _lastFluffTime = now;
                    int puffs = speed > 450 ? 4 : 2;
                    for (int p = 0; p < puffs; p++)
                    {
                        double px = position.X + (_rng.NextDouble() - 0.5) * 18.0;
                        double py = rect.Top - _rng.NextDouble() * 4.0;
                        double vx = velocity.X * (0.04 + _rng.NextDouble() * 0.06) + (_rng.NextDouble() - 0.5) * 42.0;
                        double vy = -18.0 - _rng.NextDouble() * 34.0;
                        SpawnParticle(px, py, vx, vy, 1.4 + _rng.NextDouble() * 1.8, 0.55 + _rng.NextDouble() * 0.35,
                            gold: _rng.NextDouble() < 0.28, star: _rng.NextDouble() < 0.30);
                    }
                    break;
                }
            }
        }
    }

    /// <summary>Passively triggers an expanding crystalline frost ripple and sparkle burst at the click point.</summary>
    public void NotifyClick(Point position)
    {
        if (!_active || _reduceMotion)
            return;

        ref var ripple = ref _ripples[_rippleCursor];
        _rippleCursor = (_rippleCursor + 1) % MaxRipples;
        ripple = new ClickRipple
        {
            Active = true,
            X = position.X,
            Y = position.Y,
            Age = 0.0,
            Duration = 0.62,
            MaxRadius = 46.0,
        };

        const int burst = 8;
        for (int i = 0; i < burst; i++)
        {
            double angle = (Math.PI * 2.0 * i / burst) + (_rng.NextDouble() - 0.5) * 0.45;
            double spd = 38.0 + _rng.NextDouble() * 58.0;
            SpawnParticle(
                position.X + Math.Cos(angle) * 3.0,
                position.Y + Math.Sin(angle) * 3.0,
                Math.Cos(angle) * spd,
                Math.Sin(angle) * spd - 8.0,
                1.6 + _rng.NextDouble() * 1.9,
                0.48 + _rng.NextDouble() * 0.28,
                gold: i % 3 == 0,
                star: i % 2 == 0);
        }

        _adorner?.InvalidateVisual();
    }

    /// <summary>Passively clears active pointer proximity when the mouse leaves the window.</summary>
    public void NotifyPointerLeave()
    {
    }

    void SpawnParticle(double x, double y, double vx, double vy, double size, double maxLife, bool gold, bool star)
    {
        ref var p = ref _particles[_particleCursor];
        _particleCursor = (_particleCursor + 1) % MaxParticles;
        p = new FrostParticle
        {
            Active = true,
            X = x,
            Y = y,
            Vx = vx,
            Vy = vy,
            Size = size,
            Age = 0.0,
            Life = maxLife,
            IsGold = gold,
            IsStar = star,
        };
    }

    void StopActivity()
    {
        UnhookRendering();
        _discoveryTimer.Stop();
        _deferredDiscoveryTimer.Stop();
        _hovers.Clear();
        _cards.Clear();
        Array.Clear(_particles);
        Array.Clear(_ripples);
        Array.Clear(_bulbs);
        _dirtyCards = true;

        if (_adorner is not null)
        {
            _adorner.Visibility = Visibility.Collapsed;
            _adorner.InvalidateVisual();
        }
    }

    void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        EnsureAdorner();
        if (_active)
        {
            _dirtyCards = true;
            RefreshCards();
            if (_adorner is not null)
            {
                _adorner.Visibility = Visibility.Visible;
                _adorner.InvalidateVisual();
            }
            UpdateRenderingHook();
        }
    }

    void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_active)
            return;
        _dirtyCards = true;
        ScheduleDeferredDiscovery();
        _adorner?.InvalidateVisual();
    }

    void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (!_active)
            return;
        if (_window?.WindowState != WindowState.Minimized)
        {
            _lastFrameTime = _clock.Elapsed.TotalSeconds;
            _dirtyCards = true;
            ScheduleDeferredDiscovery();
            _adorner?.InvalidateVisual();
        }
    }

    void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_active || _hovers.Count == 0)
            return;
        _hovers.Clear();
        _adorner?.InvalidateVisual();
    }

    void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_active)
            return;
        if (Math.Abs(e.ExtentHeightChange) > 0.5 || Math.Abs(e.ExtentWidthChange) > 0.5 ||
            Math.Abs(e.ViewportHeightChange) > 0.5 || Math.Abs(e.ViewportWidthChange) > 0.5)
        {
            _dirtyCards = true;
            ScheduleDeferredDiscovery();
        }
        _adorner?.InvalidateVisual();
    }

    void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_active)
            return;
        _dirtyCards = true;
        ScheduleDeferredDiscovery();
        _adorner?.InvalidateVisual();
    }

    void ScheduleDeferredDiscovery()
    {
        _deferredDiscoveryTimer.Stop();
        _deferredDiscoveryTimer.Start();
    }

    void OnPointerEntered(object sender, RoutedEventArgs e)
    {
        if (!_active || e.OriginalSource is not DependencyObject source)
            return;

        var target = FindFrostTarget(source);
        if (target is not null)
            ActivateHover(target);
    }

    void OnPointerLeft(object sender, RoutedEventArgs e)
    {
        if (!_active || e.OriginalSource is not DependencyObject source)
            return;

        var target = FindFrostTarget(source);
        if (target is null)
            return;

        if (!target.IsMouseOver)
            DeactivateHover(target);
    }

    void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_active || _window is null)
            return;

        var target = FindFrostTarget(e.OriginalSource as DependencyObject);

        for (int i = _hovers.Count - 1; i >= 0; i--)
        {
            var hover = _hovers[i];
            if (!ReferenceEquals(hover.Element, target) && hover.Entering && !hover.Element.IsMouseOver)
                DeactivateHover(hover.Element);
        }

        if (target is not null)
            ActivateHover(target);
    }

    FrameworkElement? FindFrostTarget(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null && current != _window)
        {
            if (current is Popup or Thumb)
                return null;

            if (current is ButtonBase button)
            {
                if (button is CheckBox or RepeatButton)
                    return null;
                if (!button.IsVisible || button.ActualWidth < 16 || button.ActualHeight < 16)
                    return null;
                return button;
            }

            if (current is ListBoxItem item)
            {
                if (_sectionsList is not null && ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), _sectionsList))
                    return item.IsVisible ? item : null;
                return null;
            }

            if (current is Border border && ReferenceEquals(border, _branchChip))
                return border.IsVisible ? border : null;

            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    void ActivateHover(FrameworkElement target)
    {
        for (int i = 0; i < _hovers.Count; i++)
        {
            if (ReferenceEquals(_hovers[i].Element, target))
            {
                var existing = _hovers[i];
                if (!existing.Entering)
                {
                    existing.Entering = true;
                    existing.SheenProgress = 0;
                    existing.IcicleGrow = _reduceMotion ? 1.0 : 0.0;
                    if (_reduceMotion)
                    {
                        existing.Opacity = 1;
                        existing.SheenProgress = 0.38;
                    }
                    _adorner?.InvalidateVisual();
                }
                return;
            }
        }

        while (_hovers.Count >= 3)
            _hovers.RemoveAt(0);

        bool isSidebar = _sidebarBorder is not null && _sidebarBorder.IsAncestorOf(target);
        bool isCaption = target is Button b &&
                         (b.Name is "MinimizeWindowButton" or "MaximizeWindowButton" or "CloseWindowButton");
        bool isClose = target is Button cb && cb.Name == "CloseWindowButton";
        bool isSmall = isCaption || target.ActualWidth < 46 || target.ActualHeight < 24;
        double corner = 4.0;
        if (target is Button btn && btn.ActualWidth <= 34 && btn.ActualHeight <= 34 && !isCaption)
            corner = btn.ActualWidth * 0.5;
        else if (isCaption)
            corner = 0.0;

        var state = new HoverState(
            target,
            isSidebar ? _palette.SidebarIsDark : _palette.IsDark,
            isSmall,
            isClose,
            corner)
        {
            Entering = true,
            Opacity = _reduceMotion ? 1.0 : 0.25,
            SheenProgress = _reduceMotion ? 0.38 : 0.0,
            IcicleGrow = _reduceMotion ? 1.0 : 0.0,
        };

        _hovers.Add(state);
        _adorner?.InvalidateVisual();
    }

    void DeactivateHover(FrameworkElement target)
    {
        for (int i = _hovers.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_hovers[i].Element, target))
            {
                if (_reduceMotion)
                    _hovers.RemoveAt(i);
                else
                    _hovers[i].Entering = false;
                _adorner?.InvalidateVisual();
                break;
            }
        }
    }

    void EnsureAdorner()
    {
        if (_adorner is not null || _window is null)
            return;

        if (_window.Content is not FrameworkElement root)
            return;

        var layer = AdornerLayer.GetAdornerLayer(root);
        if (layer is null)
            return;

        _adornedRoot = root;
        _adornerLayer = layer;
        _adorner = new FrostAdorner(root, this)
        {
            IsHitTestVisible = false,
            Focusable = false,
            Visibility = _active ? Visibility.Visible : Visibility.Collapsed,
        };
        layer.Add(_adorner);
    }

    void RemoveAdorner()
    {
        if (_adorner is not null && _adornerLayer is not null)
            _adornerLayer.Remove(_adorner);

        _adorner = null;
        _adornerLayer = null;
        _adornedRoot = null;
    }

    void UpdateRenderingHook()
    {
        bool shouldHook = _active && !_reduceMotion && _window is { IsLoaded: true };
        if (shouldHook && !_renderingHooked)
        {
            _lastFrameTime = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnRendering;
            _renderingHooked = true;
        }
        else if (!shouldHook && _renderingHooked)
        {
            UnhookRendering();
        }
    }

    void UnhookRendering()
    {
        if (!_renderingHooked)
            return;
        CompositionTarget.Rendering -= OnRendering;
        _renderingHooked = false;
    }

    void OnRendering(object? sender, EventArgs e)
    {
        if (!_active || _window is null || !_window.IsVisible || _window.WindowState == WindowState.Minimized)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrameTime, 0.0, 0.05);
        _lastFrameTime = now;

        bool busy = false;

        // Hover states & icicle growth.
        for (int i = _hovers.Count - 1; i >= 0; i--)
        {
            var h = _hovers[i];
            if (!h.Element.IsVisible || !h.Element.IsLoaded)
            {
                _hovers.RemoveAt(i);
                busy = true;
                continue;
            }

            h.Age += dt;
            if (h.Entering)
            {
                if (h.Opacity < 1.0)
                {
                    h.Opacity = Math.Min(1.0, h.Opacity + dt * 8.5);
                    busy = true;
                }
                if (h.SheenProgress < 1.0)
                {
                    h.SheenProgress = Math.Min(1.0, h.SheenProgress + dt * 2.4);
                    busy = true;
                }
                if (h.IcicleGrow < 1.0)
                {
                    h.IcicleGrow = Math.Min(1.0, h.IcicleGrow + dt * 4.5);
                    busy = true;
                }
            }
            else
            {
                h.Opacity = Math.Max(0.0, h.Opacity - dt * 5.8);
                h.IcicleGrow = Math.Max(0.0, h.IcicleGrow - dt * 6.0);
                busy = true;
                if (h.Opacity <= 0.01)
                    _hovers.RemoveAt(i);
            }
        }

        // Fairy-light damped pendulum spring physics.
        for (int i = 0; i < MaxBulbStates; i++)
        {
            ref var b = ref _bulbs[i];
            if (Math.Abs(b.SwayX) > 0.02 || Math.Abs(b.SwayVel) > 0.05 || b.GlowBoost > 0.01)
            {
                double accel = -b.SwayX * 42.0 - b.SwayVel * 4.5;
                b.SwayVel += accel * dt;
                b.SwayX = Math.Clamp(b.SwayX + b.SwayVel * dt, -9.0, 9.0);
                b.GlowBoost = Math.Max(0.0, b.GlowBoost - dt * 1.4);
                busy = true;
            }
            else
            {
                b.SwayX = 0;
                b.SwayVel = 0;
                b.GlowBoost = 0;
            }
        }

        // Card snow-cap fluff decay.
        for (int i = 0; i < _cards.Count; i++)
        {
            if (_cards[i].Fluff > 0.01)
            {
                _cards[i].Fluff = Math.Max(0.0, _cards[i].Fluff - dt * 2.4);
                busy = true;
            }
        }

        // Click frost shockwave ripples.
        for (int i = 0; i < MaxRipples; i++)
        {
            ref var r = ref _ripples[i];
            if (!r.Active)
                continue;
            r.Age += dt;
            if (r.Age >= r.Duration)
                r.Active = false;
            else
                busy = true;
        }

        // Snow-cap fluff & click burst particles.
        for (int i = 0; i < MaxParticles; i++)
        {
            ref var p = ref _particles[i];
            if (!p.Active)
                continue;
            p.Age += dt;
            if (p.Age >= p.Life)
            {
                p.Active = false;
                continue;
            }
            p.Vy += 68.0 * dt;
            p.Vx *= Math.Max(0.0, 1.0 - dt * 2.1);
            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            busy = true;
        }

        // Full 60 fps while animating/interacting; smooth ~20 Hz for idle fairy-light chase & twinkle.
        if (busy || now - _lastTwinkleRedraw >= 0.05)
        {
            _lastTwinkleRedraw = now;
            if (_dirtyCards)
                RefreshCards();
            _adorner?.InvalidateVisual();
        }
    }

    void RefreshCards()
    {
        _dirtyCards = false;
        _cards.Clear();

        if (_adornedRoot is null || _window is null || !_window.IsVisible)
            return;

        double rootWidth = _adornedRoot.ActualWidth;
        double rootHeight = _adornedRoot.ActualHeight;
        if (rootWidth < 60 || rootHeight < 60)
            return;

        var seenRects = new List<Rect>(28);

        TryAddNamedCard(_statusStrip, seenRects, isStatusStrip: true, isCompact: false, isSidebarCard: false);
        TryAddNamedCard(_branchChip, seenRects, isStatusStrip: false, isCompact: true, isSidebarCard: false);
        TryAddNamedCard(_modeSwitch, seenRects, isStatusStrip: false, isCompact: true, isSidebarCard: true);

        if (_window.FindName("ExileUpdateBar") is Border exileBar)
            TryAddNamedCard(exileBar, seenRects, isStatusStrip: false, isCompact: false, isSidebarCard: false);
        if (_window.FindName("UpdateBar") is Border updateBar)
            TryAddNamedCard(updateBar, seenRects, isStatusStrip: false, isCompact: false, isSidebarCard: false);

        const int maxCards = 24;
        WalkForCards(_adornedRoot, rootWidth, rootHeight, seenRects, maxCards);
    }

    void TryAddNamedCard(Border? border, List<Rect> seenRects, bool isStatusStrip, bool isCompact, bool isSidebarCard)
    {
        if (border is null || !border.IsVisible || !border.IsLoaded || border.Opacity < 0.2)
            return;
        if (_adornedRoot is null || !_adornedRoot.IsAncestorOf(border))
            return;

        if (!TryGetBounds(border, _adornedRoot, out var rect))
            return;

        if (isCompact)
        {
            if (rect.Width < 44 || rect.Height < 20)
                return;
        }
        else if (isStatusStrip)
        {
            if (rect.Width < 80 || rect.Height < 18)
                return;
        }
        else
        {
            if (rect.Width < 100 || rect.Height < 28)
                return;
        }

        double seed = ComputeSeed(border, rect);
        var scrollers = CollectAncestorScrollers(border);
        _cards.Add(new SnowCard(border, border.CornerRadius, seed, isSidebarCard, isStatusStrip, isCompact, scrollers));
        if (!isStatusStrip)
            seenRects.Add(rect);
    }

    void WalkForCards(DependencyObject node, double rootWidth, double rootHeight, List<Rect> seenRects, int maxCards)
    {
        if (_cards.Count >= maxCards || _adornedRoot is null)
            return;

        if (node is UIElement ui && !ui.IsVisible)
            return;

        if (node is Border border &&
            !ReferenceEquals(border, _statusStrip) &&
            !ReferenceEquals(border, _branchChip) &&
            !ReferenceEquals(border, _modeSwitch) &&
            border.Name is not ("ExileUpdateBar" or "UpdateBar"))
        {
            if (IsEligibleCardBorder(border, rootWidth, rootHeight, out var rect) &&
                !OverlapsTopEdge(rect, seenRects))
            {
                bool isSidebar = _sidebarBorder is not null && _sidebarBorder.IsAncestorOf(border);
                double seed = ComputeSeed(border, rect);
                var scrollers = CollectAncestorScrollers(border);
                _cards.Add(new SnowCard(border, border.CornerRadius, seed, isSidebar, isStatusStrip: false, isCompact: false, scrollers));
                seenRects.Add(rect);
                if (_cards.Count >= maxCards)
                    return;
            }
        }

        if (node is ButtonBase or TextBox or PasswordBox or ComboBox or ScrollBar or Slider or ProgressBar or MenuItem or ToolTip)
            return;

        if (_sectionsList is not null && ReferenceEquals(node, _sectionsList))
            return;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            WalkForCards(VisualTreeHelper.GetChild(node, i), rootWidth, rootHeight, seenRects, maxCards);
            if (_cards.Count >= maxCards)
                return;
        }
    }

    bool IsEligibleCardBorder(Border border, double rootWidth, double rootHeight, out Rect rect)
    {
        rect = default;
        if (!border.IsVisible || !border.IsLoaded || border.Opacity < 0.2)
            return false;

        double w = border.ActualWidth;
        double h = border.ActualHeight;
        if (w < 100 || h < 28)
            return false;

        if (h > rootHeight * 0.85 && w >= 180)
            return false;
        if (w > rootWidth * 0.92 && h > rootHeight * 0.8)
            return false;

        if (border.TemplatedParent is ListBoxItem or ComboBoxItem or TabItem or GridViewColumnHeader or ListViewItem)
            return false;

        bool isGroupBoxPanel = border.TemplatedParent is GroupBox;
        bool hasRoundedTop = border.CornerRadius.TopLeft >= 3 && border.CornerRadius.TopRight >= 3;
        bool hasTopBorder = border.BorderThickness.Top >= 0.8 && border.BorderBrush is not null &&
                            !(border.BorderBrush is SolidColorBrush sb && sb.Color.A < 20);
        bool hasVisibleFill = border.Background is not null &&
                              !(border.Background is SolidColorBrush fb && fb.Color.A < 20);

        bool eligible = isGroupBoxPanel ||
                        (hasRoundedTop && (hasTopBorder || hasVisibleFill)) ||
                        (hasTopBorder && h >= 44 && w >= 140);
        if (!eligible || _adornedRoot is null)
            return false;

        if (!TryGetBounds(border, _adornedRoot, out rect))
            return false;

        if (rect.Top < 2 && rect.Height <= 64 && rect.Width > 300)
            return false;

        return true;
    }

    static bool OverlapsTopEdge(Rect candidate, List<Rect> existing)
    {
        for (int i = 0; i < existing.Count; i++)
        {
            var r = existing[i];
            if (Math.Abs(r.Top - candidate.Top) > 10)
                continue;
            double overlapX = Math.Min(r.Right, candidate.Right) - Math.Max(r.Left, candidate.Left);
            double minWidth = Math.Min(r.Width, candidate.Width);
            if (minWidth > 1 && overlapX / minWidth > 0.55)
                return true;
        }
        return false;
    }

    List<FrameworkElement> CollectAncestorScrollers(FrameworkElement element)
    {
        List<FrameworkElement>? scrollers = null;
        DependencyObject? current = VisualTreeHelper.GetParent(element);
        while (current is not null && current != _adornedRoot)
        {
            if (current is ScrollViewer sv)
            {
                scrollers ??= [];
                FrameworkElement clipHost = sv.Template?.FindName("PART_ScrollContentPresenter", sv) as FrameworkElement ?? sv;
                scrollers.Add(clipHost);
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return scrollers ?? [];
    }

    static double ComputeSeed(FrameworkElement el, Rect rect)
    {
        int hash = 17;
        if (!string.IsNullOrEmpty(el.Name))
            hash = hash * 31 + el.Name.GetHashCode(StringComparison.Ordinal);
        else
            hash = hash * 31 + el.GetType().Name.GetHashCode(StringComparison.Ordinal);
        hash = hash * 31 + (int)Math.Round(rect.Left / 12.0);
        hash = hash * 31 + (int)Math.Round(rect.Top / 12.0);
        return (Math.Abs(hash) % 997) / 997.0;
    }

    static bool TryGetBounds(FrameworkElement element, Visual ancestor, out Rect rect)
    {
        rect = default;
        if (!element.IsVisible || !element.IsLoaded || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;

        try
        {
            if (!ancestor.IsAncestorOf(element) && !ReferenceEquals(ancestor, element))
                return false;
            var transform = element.TransformToAncestor(ancestor);
            rect = transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return rect.Width > 0 && rect.Height > 0 &&
                   !double.IsNaN(rect.Left) && !double.IsNaN(rect.Top) &&
                   !double.IsInfinity(rect.Left) && !double.IsInfinity(rect.Top);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    void Render(DrawingContext dc)
    {
        if (!_active || _adornedRoot is null)
            return;

        double rootW = _adornedRoot.ActualWidth;
        double rootH = _adornedRoot.ActualHeight;
        if (rootW <= 0 || rootH <= 0)
            return;

        double time = _clock.Elapsed.TotalSeconds;
        var rootBounds = new Rect(0, 0, rootW, rootH);

        // 1. Snow caps on cards & interactive swaying fairy lights on StatusStrip.
        for (int i = 0; i < _cards.Count; i++)
        {
            var card = _cards[i];
            if (!TryGetBounds(card.Element, _adornedRoot, out var rect))
                continue;

            var clipRect = rootBounds;
            bool clippedOut = false;
            for (int s = 0; s < card.ClipHosts.Count; s++)
            {
                if (!TryGetBounds(card.ClipHosts[s], _adornedRoot, out var scrollerRect))
                    continue;
                clipRect.Intersect(scrollerRect);
                if (clipRect.IsEmpty || clipRect.Width < 2 || clipRect.Height < 2)
                {
                    clippedOut = true;
                    break;
                }
            }
            if (clippedOut)
                continue;

            var capBounds = new Rect(rect.Left - 5, rect.Top - 10, rect.Width + 10, 26);
            if (!capBounds.IntersectsWith(clipRect))
                continue;

            dc.PushClip(new RectangleGeometry(clipRect));
            if (card.IsStatusStrip)
                DrawHeaderGarlandAndLights(dc, rect, time);
            else
                DrawCardSnowCap(dc, card, rect, time);
            dc.Pop();
        }

        // 2. Icy button hover overlays with growing icicles and warm gold + icy cyan glints.
        for (int i = 0; i < _hovers.Count; i++)
        {
            var hover = _hovers[i];
            if (hover.Opacity <= 0.01)
                continue;
            if (!TryGetBounds(hover.Element, _adornedRoot, out var rect))
                continue;

            var clipRect = rootBounds;
            DependencyObject? parent = VisualTreeHelper.GetParent(hover.Element);
            bool hidden = false;
            while (parent is not null && parent != _adornedRoot)
            {
                if (parent is ScrollViewer sv)
                {
                    FrameworkElement clipHost = sv.Template?.FindName("PART_ScrollContentPresenter", sv) as FrameworkElement ?? sv;
                    if (TryGetBounds(clipHost, _adornedRoot, out var svRect))
                    {
                        clipRect.Intersect(svRect);
                        if (clipRect.IsEmpty)
                        {
                            hidden = true;
                            break;
                        }
                    }
                }
                parent = VisualTreeHelper.GetParent(parent);
            }
            if (hidden)
                continue;

            var expanded = clipRect;
            expanded.Inflate(8, 12);
            expanded.Intersect(rootBounds);
            if (!expanded.IntersectsWith(rect))
                continue;

            dc.PushClip(new RectangleGeometry(expanded));
            DrawButtonFrost(dc, hover, rect, time);
            dc.Pop();
        }

        // 3. Expanding crystalline frost ripples on click.
        for (int i = 0; i < MaxRipples; i++)
        {
            ref var r = ref _ripples[i];
            if (!r.Active)
                continue;

            double t = r.Age / r.Duration;
            double ease = 1.0 - Math.Pow(1.0 - t, 3.0);
            double radius = 4.0 + r.MaxRadius * ease;
            double alpha = (1.0 - t) * (1.0 - t);

            dc.PushOpacity(alpha);
            dc.DrawEllipse(null, _palette.RippleIcePen, new Point(r.X, r.Y), radius, radius);
            if (t < 0.72)
                dc.DrawEllipse(null, _palette.RippleGoldPen, new Point(r.X, r.Y), radius * 0.68, radius * 0.68);
            dc.Pop();
        }

        // 4. Snow-cap fluff & click burst particles.
        for (int i = 0; i < MaxParticles; i++)
        {
            ref var p = ref _particles[i];
            if (!p.Active)
                continue;

            double t = p.Age / p.Life;
            double alpha = (1.0 - t) * 0.85;
            if (alpha <= 0.02)
                continue;

            if (p.IsStar)
            {
                DrawStarGlint(dc, p.X, p.Y, p.Size * (1.15 - t * 0.45), alpha, darkSurface: _palette.IsDark, gold: p.IsGold);
            }
            else
            {
                dc.PushOpacity(alpha);
                Brush brush = p.IsGold ? _palette.ParticleGold : _palette.IsDark ? _palette.GlintDark : _palette.GlintLight;
                dc.DrawEllipse(brush, null, new Point(p.X, p.Y), p.Size * 0.55, p.Size * 0.55);
                dc.Pop();
            }
        }
    }

    void DrawCardSnowCap(DrawingContext dc, SnowCard card, Rect rect, double time)
    {
        double w = rect.Width;
        double corner = Math.Min(Math.Max(card.Radius.TopLeft, card.Radius.TopRight), Math.Min(10, w * 0.15));
        double capHeight = card.IsCompact ? 4.6 : 6.2;
        bool useDarkBackdrop = card.IsSidebarCard ? _palette.SidebarIsDark : _palette.IsDark;

        card.EnsureGeometry(w, corner, capHeight, card.IsCompact);
        if (card.SnowGeometry is null)
            return;

        double fluffLift = card.Fluff * 1.4;
        dc.PushTransform(new TranslateTransform(rect.Left, rect.Top - fluffLift * 0.4));

        // Soft cool shadow directly beneath the snow drift so it rests organically on the box top.
        dc.PushTransform(new TranslateTransform(0, 1.8 + fluffLift * 0.25));
        dc.DrawGeometry(useDarkBackdrop ? _palette.SnowShadowDark : _palette.SnowShadowLight, null, card.SnowGeometry);
        dc.Pop();

        Brush fill = useDarkBackdrop ? _palette.SnowFillDark : _palette.SnowFillLight;
        Pen? outline = useDarkBackdrop ? _palette.SnowOutlineDark : _palette.SnowOutlineLight;
        dc.DrawGeometry(fill, outline, card.SnowGeometry);

        if (card.CrestGeometry is not null)
            dc.DrawGeometry(null, card.Fluff > 0.05 ? _palette.SnowFluffCrestPen : _palette.SnowHighlightPen, card.CrestGeometry);

        if (card.Icicles is { Length: > 0 })
        {
            Brush icicleFill = useDarkBackdrop ? _palette.IcicleFillDark : _palette.IcicleFillLight;
            Pen iciclePen = useDarkBackdrop ? _palette.IciclePenDark : _palette.IciclePenLight;
            for (int i = 0; i < card.Icicles.Length; i++)
            {
                var ic = card.Icicles[i];
                DrawIcicle(dc, ic.X, ic.Y, ic.HalfWidth, ic.Length, icicleFill, iciclePen);
            }
        }

        int glintCount = card.IsCompact ? 1 : Math.Clamp((int)(w / 140.0), 1, 4);
        for (int g = 0; g < glintCount; g++)
        {
            double frac = (g + 0.35 + (card.Seed * 0.43 + g * 0.29) % 0.4) / glintCount;
            double gx = Math.Clamp(frac * w, 12, w - 12);
            double gy = -capHeight * (0.45 + 0.25 * Math.Sin(card.Seed * 19.0 + g * 2.1));
            double twinkle = _reduceMotion
                ? 0.55
                : 0.35 + 0.65 * Math.Pow(0.5 + 0.5 * Math.Sin(time * 2.1 + card.Seed * 17.0 + g * 2.6), 3.0) + card.Fluff * 0.35;
            if (twinkle > 0.35)
                DrawStarGlint(dc, gx, gy, 1.8 + Math.Min(1.3, twinkle) * 1.4, Math.Min(1.0, twinkle) * (useDarkBackdrop ? 0.92 : 0.78), useDarkBackdrop, gold: g % 2 == 1);
        }

        dc.Pop();
    }

    void DrawHeaderGarlandAndLights(DrawingContext dc, Rect rect, double time)
    {
        double left = rect.Left;
        double top = rect.Top;
        double width = rect.Width;
        if (width < 40)
            return;

        dc.DrawLine(_palette.GarlandGlowPen, new Point(left, top + 0.8), new Point(left + width, top + 0.8));
        dc.DrawLine(_palette.GarlandWirePen, new Point(left, top + 0.5), new Point(left + width, top + 0.5));

        const double tuftSpacing = 62.0;
        for (double x = 28; x < width - 24; x += tuftSpacing)
        {
            dc.DrawEllipse(_palette.IsDark ? _palette.SnowFillDark : _palette.SnowFillLight,
                _palette.IsDark ? _palette.SnowOutlineDark : _palette.SnowOutlineLight,
                new Point(left + x, top + 0.6), 6.5, 2.2);
        }

        const double spacing = 54.0;
        int bulbCount = Math.Min(MaxBulbStates, Math.Max(2, (int)(width / spacing)));
        double step = width / bulbCount;

        var wire = new StreamGeometry();
        using (var ctx = wire.Open())
        {
            ctx.BeginFigure(new Point(left, top + 1.0), false, false);
            for (int i = 0; i < bulbCount; i++)
            {
                double x0 = left + i * step;
                double x1 = x0 + step;
                double midX = (x0 + x1) * 0.5;
                ctx.QuadraticBezierTo(new Point(midX, top + 5.6), new Point(x1, top + 1.0), true, true);
            }
        }
        wire.Freeze();
        dc.DrawGeometry(null, _palette.CordPen, wire);

        for (int i = 0; i < bulbCount; i++)
        {
            double swayX = _reduceMotion ? 0.0 : _bulbs[i].SwayX;
            double glowBoost = _reduceMotion ? 0.0 : _bulbs[i].GlowBoost;

            double bx = left + (i + 0.5) * step + swayX;
            double by = top + 3.8 + Math.Abs(swayX) * 0.14;
            int colorIdx = i % _palette.BulbHalos.Length;
            double phase = SnowBulbPhases[i % SnowBulbPhases.Length] + i * 0.37;
            // Gentle holiday chase wave blended with individual twinkle.
            double chase = _reduceMotion ? 0.78 : 0.42 + 0.34 * Math.Sin(time * 2.15 - i * 0.65) + 0.24 * Math.Sin(time * (1.45 + (i % 3) * 0.28) + phase);
            double twinkle = Math.Clamp(chase + glowBoost * 0.55, 0.18, 1.35);

            double haloScale = 1.0 + glowBoost * 0.45;
            double haloOpacity = Math.Min(1.0, (0.28 + twinkle * 0.44) * (_palette.IsDark ? 1.0 : 0.76));
            double coreOpacity = Math.Min(1.0, 0.68 + twinkle * 0.32);

            dc.PushOpacity(haloOpacity);
            dc.DrawEllipse(_palette.BulbHalos[colorIdx], null, new Point(bx, by), 7.2 * haloScale, 6.2 * haloScale);
            dc.Pop();

            dc.PushOpacity(coreOpacity);
            dc.DrawEllipse(_palette.BulbCores[colorIdx], null, new Point(bx, by), 2.15, 2.55);
            dc.DrawEllipse(Brushes.White, null, new Point(bx - 0.5, by - 0.8), 0.75, 0.85);
            dc.Pop();
        }
    }

    void DrawButtonFrost(DrawingContext dc, HoverState hover, Rect rect, double time)
    {
        double opacity = hover.Opacity;
        if (opacity <= 0.01 || rect.Width < 12 || rect.Height < 12)
            return;

        bool darkSurface = hover.DarkSurface;
        double r = Math.Min(hover.CornerRadius, Math.Min(rect.Width, rect.Height) * 0.5);

        dc.PushOpacity(opacity);

        var outer = rect;
        outer.Inflate(1.2, 1.2);
        if (!hover.IsCloseButton)
            dc.DrawRoundedRectangle(null, darkSurface ? _palette.ButtonHaloDark : _palette.ButtonHaloLight, outer, r + 1, r + 1);

        var glazeRect = rect;
        glazeRect.Inflate(-0.5, -0.5);
        Brush glaze = hover.IsCloseButton
            ? _palette.ButtonGlazeClose
            : darkSurface ? _palette.ButtonGlazeDark : _palette.ButtonGlazeLight;
        dc.DrawRoundedRectangle(glaze, null, glazeRect, r, r);

        double sheenPos = _reduceMotion ? 0.38 : hover.SheenProgress;
        if (sheenPos is > 0.01 and < 0.99 && !hover.IsCloseButton)
        {
            dc.PushClip(new RectangleGeometry(rect, r, r));
            double bandWidth = Math.Max(18, rect.Width * 0.32);
            double x = rect.Left - bandWidth + sheenPos * (rect.Width + bandWidth * 2.0);
            var sheen = new StreamGeometry();
            using (var ctx = sheen.Open())
            {
                double slant = rect.Height * 0.45;
                ctx.BeginFigure(new Point(x + slant, rect.Top), true, true);
                ctx.LineTo(new Point(x + slant + bandWidth, rect.Top), true, false);
                ctx.LineTo(new Point(x + bandWidth, rect.Bottom), true, false);
                ctx.LineTo(new Point(x, rect.Bottom), true, false);
            }
            sheen.Freeze();
            dc.DrawGeometry(darkSurface ? _palette.SheenDark : _palette.SheenLight, null, sheen);
            dc.Pop();
        }

        Pen borderPen = hover.IsCloseButton
            ? _palette.ButtonBorderClose
            : darkSurface ? _palette.ButtonBorderDark : _palette.ButtonBorderLight;
        dc.DrawRoundedRectangle(null, borderPen, rect, r, r);

        if (!hover.IsSmall && rect.Width >= 24 && rect.Height >= 20)
        {
            var inner = rect;
            inner.Inflate(-1.1, -1.1);
            dc.DrawRoundedRectangle(null, _palette.ButtonInnerRim, inner, Math.Max(0, r - 1), Math.Max(0, r - 1));
        }

        DrawCornerFrost(dc, rect, darkSurface);

        // Opposite-corner pulsing glints: crisp ice cyan top-left & warm champagne gold bottom-right.
        double pulse = _reduceMotion ? 0.88 : 0.72 + 0.28 * Math.Sin(time * 3.8 + hover.Age * 2.4);
        double glintSize = hover.IsSmall ? 3.4 : 4.7;
        DrawStarGlint(dc, rect.Left + 2.0, rect.Top + 2.0, glintSize * pulse, 0.94, darkSurface, gold: false);
        DrawStarGlint(dc, rect.Right - 2.0, rect.Bottom - 2.0, glintSize * 0.86 * pulse, 0.86, darkSurface, gold: true);

        // Smoothly growing miniature hanging icicles on larger buttons.
        if (!hover.IsSmall && rect.Width >= 56 && rect.Height >= 24 && hover.IcicleGrow > 0.05)
        {
            Brush icicleFill = darkSurface ? _palette.IcicleFillDark : _palette.IcicleFillLight;
            Pen iciclePen = darkSurface ? _palette.IciclePenDark : _palette.IciclePenLight;
            double grow = 1.0 - Math.Pow(1.0 - hover.IcicleGrow, 2.5);

            int count = rect.Width >= 130 ? 4 : rect.Width >= 85 ? 3 : 2;
            for (int i = 0; i < count; i++)
            {
                double frac = count switch
                {
                    2 => i == 0 ? 0.22 : 0.76,
                    3 => i switch { 0 => 0.16, 1 => 0.52, _ => 0.84 },
                    _ => i switch { 0 => 0.12, 1 => 0.36, 2 => 0.64, _ => 0.88 },
                };
                double ix = rect.Left + rect.Width * frac;
                double ilen = (i % 2 == 0 ? 6.2 : 4.2) * grow;
                double ihw = i % 2 == 0 ? 2.1 : 1.6;
                DrawIcicle(dc, ix, rect.Bottom - 0.5, ihw, ilen, icicleFill, iciclePen);
            }
        }

        dc.Pop();
    }

    void DrawCornerFrost(DrawingContext dc, Rect rect, bool darkSurface)
    {
        Pen p = darkSurface ? _palette.CornerNotchDark : _palette.CornerNotchLight;
        double len = Math.Min(6.5, Math.Min(rect.Width, rect.Height) * 0.24);
        if (len < 2.5)
            return;

        dc.DrawLine(p, new Point(rect.Right - len, rect.Top + 1.0), new Point(rect.Right - 1.0, rect.Top + len));
        dc.DrawLine(p, new Point(rect.Left + 1.0, rect.Bottom - len), new Point(rect.Left + len, rect.Bottom - 1.0));
    }

    static void DrawIcicle(DrawingContext dc, double x, double y, double halfWidth, double length, Brush fill, Pen pen)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x - halfWidth, y), true, true);
            ctx.LineTo(new Point(x + halfWidth, y), true, false);
            ctx.LineTo(new Point(x, y + length), true, false);
        }
        g.Freeze();
        dc.DrawGeometry(fill, pen, g);
    }

    void DrawStarGlint(DrawingContext dc, double x, double y, double radius, double opacity, bool darkSurface, bool gold)
    {
        Brush brush = gold
            ? darkSurface ? _palette.GlintGoldDark : _palette.GlintGoldLight
            : darkSurface ? _palette.GlintDark : _palette.GlintLight;
        dc.PushOpacity(opacity);
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(radius, radius));
        dc.DrawGeometry(brush, null, StarGlintGeometry);
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    static Geometry BuildStarGlintGeometry()
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(0, -1.0), true, true);
            ctx.LineTo(new Point(0.22, -0.22), true, false);
            ctx.LineTo(new Point(1.0, 0), true, false);
            ctx.LineTo(new Point(0.22, 0.22), true, false);
            ctx.LineTo(new Point(0, 1.0), true, false);
            ctx.LineTo(new Point(-0.22, 0.22), true, false);
            ctx.LineTo(new Point(-1.0, 0), true, false);
            ctx.LineTo(new Point(-0.22, -0.22), true, false);
        }
        g.Freeze();
        return g;
    }

    struct FrostParticle
    {
        public bool Active;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Size;
        public double Age;
        public double Life;
        public bool IsGold;
        public bool IsStar;
    }

    struct ClickRipple
    {
        public bool Active;
        public double X;
        public double Y;
        public double Age;
        public double Duration;
        public double MaxRadius;
    }

    struct BulbPhysics
    {
        public double SwayX;
        public double SwayVel;
        public double GlowBoost;
    }

    sealed class FrostAdorner(UIElement adornedElement, ChristmasFrostOverlay owner) : Adorner(adornedElement)
    {
        protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) => null!;
        protected override GeometryHitTestResult HitTestCore(GeometryHitTestParameters hitTestParameters) => null!;

        protected override void OnRender(DrawingContext drawingContext)
        {
            owner.Render(drawingContext);
        }
    }

    sealed class HoverState(FrameworkElement element, bool darkSurface, bool isSmall, bool isCloseButton, double cornerRadius)
    {
        public FrameworkElement Element { get; } = element;
        public bool DarkSurface { get; } = darkSurface;
        public bool IsSmall { get; } = isSmall;
        public bool IsCloseButton { get; } = isCloseButton;
        public double CornerRadius { get; } = cornerRadius;
        public bool Entering { get; set; }
        public double Opacity { get; set; }
        public double SheenProgress { get; set; }
        public double IcicleGrow { get; set; }
        public double Age { get; set; }
    }

    readonly record struct CardIcicle(double X, double Y, double HalfWidth, double Length);

    sealed class SnowCard(
        FrameworkElement element,
        CornerRadius radius,
        double seed,
        bool isSidebarCard,
        bool isStatusStrip,
        bool isCompact,
        List<FrameworkElement> clipHosts)
    {
        double _cachedWidth = -1;
        public FrameworkElement Element { get; } = element;
        public CornerRadius Radius { get; } = radius;
        public double Seed { get; } = seed;
        public bool IsSidebarCard { get; } = isSidebarCard;
        public bool IsStatusStrip { get; } = isStatusStrip;
        public bool IsCompact { get; } = isCompact;
        public List<FrameworkElement> ClipHosts { get; } = clipHosts;
        public double Fluff { get; set; }
        public Geometry? SnowGeometry { get; private set; }
        public Geometry? CrestGeometry { get; private set; }
        public CardIcicle[]? Icicles { get; private set; }

        public void EnsureGeometry(double width, double corner, double capHeight, bool compact)
        {
            if (Math.Abs(_cachedWidth - width) < 0.75 && SnowGeometry is not null)
                return;

            _cachedWidth = width;

            double overhang = compact ? 1.8 : 2.8;
            double bottomRightY = compact ? 1.8 : 2.6;
            double leftX = -overhang;
            double rightX = width + overhang;

            int humps = compact ? Math.Clamp((int)(width / 34.0), 3, 5) : Math.Clamp((int)(width / 46.0), 4, 11);
            double span = width - corner * 0.4;
            double seg = span / humps;
            double startX = corner * 0.2;

            var body = new StreamGeometry();
            var crest = new StreamGeometry();
            using (var ctx = body.Open())
            using (var cctx = crest.Open())
            {
                double startY = bottomRightY * 0.5 + 1.2;
                ctx.BeginFigure(new Point(leftX, startY), true, true);
                ctx.QuadraticBezierTo(new Point(leftX - 0.8, -capHeight * 0.35), new Point(startX, -capHeight * 0.72), true, true);
                cctx.BeginFigure(new Point(startX, -capHeight * 0.72), false, false);

                for (int i = 0; i < humps; i++)
                {
                    double x0 = startX + i * seg;
                    double x1 = x0 + seg;
                    double mid = (x0 + x1) * 0.5;
                    double wave = 0.75 + 0.42 * Math.Sin(Seed * 23.0 + i * 1.95);
                    double peakY = -capHeight * wave;
                    double endWave = 0.55 + 0.22 * Math.Cos(Seed * 17.0 + (i + 1) * 2.15);
                    double endY = i == humps - 1 ? -capHeight * 0.70 : -capHeight * endWave;

                    ctx.QuadraticBezierTo(new Point(mid, peakY - capHeight * 0.28), new Point(x1, endY), true, true);
                    cctx.QuadraticBezierTo(new Point(mid, peakY - capHeight * 0.28), new Point(x1, endY), true, true);
                }

                ctx.QuadraticBezierTo(new Point(rightX + 0.8, -capHeight * 0.35), new Point(rightX, startY), true, true);
                ctx.QuadraticBezierTo(new Point(rightX - 1.5, bottomRightY + 1.4), new Point(width - corner, bottomRightY + 0.5), true, true);

                int underSegs = Math.Max(2, humps - 1);
                double uStart = width - corner;
                double uSpan = Math.Max(10, width - corner * 2.0);
                double uStep = uSpan / underSegs;
                for (int i = 0; i < underSegs; i++)
                {
                    double ux = uStart - (i + 1) * uStep;
                    double umid = uStart - (i + 0.5) * uStep;
                    double drip = (0.8 + 1.8 * Math.Abs(Math.Sin(Seed * 31.0 + i * 2.4))) * (compact ? 0.65 : 1.0);
                    ctx.QuadraticBezierTo(new Point(umid, bottomRightY + drip), new Point(ux, bottomRightY * 0.65), true, true);
                }

                ctx.QuadraticBezierTo(new Point(leftX + 1.5, bottomRightY + 1.2), new Point(leftX, startY), true, true);
            }

            body.Freeze();
            crest.Freeze();
            SnowGeometry = body;
            CrestGeometry = crest;

            if (compact)
            {
                Icicles = width >= 65
                    ? [new CardIcicle(leftX + 4.5, bottomRightY + 0.4, 1.5, 4.4), new CardIcicle(rightX - 5.0, bottomRightY + 0.4, 1.4, 3.8)]
                    : null;
            }
            else
            {
                var list = new List<CardIcicle>(4)
                {
                    new(leftX + 6.5, bottomRightY + 0.4, 2.0, 6.2 + (Seed * 2.8) % 2.4),
                    new(rightX - 7.0, bottomRightY + 0.4, 1.9, 5.4 + ((Seed + 0.37) * 3.1) % 2.8),
                };
                if (width >= 220)
                    list.Add(new CardIcicle(leftX + 14.5, bottomRightY + 0.3, 1.4, 4.1));
                if (width >= 360)
                    list.Add(new CardIcicle(rightX - 15.5, bottomRightY + 0.3, 1.5, 4.6));
                Icicles = [.. list];
            }
        }
    }

    sealed class FrostPalette
    {
        public bool IsDark { get; private init; }
        public bool SidebarIsDark { get; private init; }

        public Brush SnowFillDark { get; private init; } = Brushes.White;
        public Brush SnowFillLight { get; private init; } = Brushes.White;
        public Brush SnowShadowDark { get; private init; } = Brushes.Transparent;
        public Brush SnowShadowLight { get; private init; } = Brushes.Transparent;
        public Pen SnowOutlineDark { get; private init; } = new();
        public Pen SnowOutlineLight { get; private init; } = new();
        public Pen SnowHighlightPen { get; private init; } = new();
        public Pen SnowFluffCrestPen { get; private init; } = new();

        public Brush IcicleFillDark { get; private init; } = Brushes.White;
        public Brush IcicleFillLight { get; private init; } = Brushes.White;
        public Pen IciclePenDark { get; private init; } = new();
        public Pen IciclePenLight { get; private init; } = new();

        public Brush ButtonGlazeDark { get; private init; } = Brushes.Transparent;
        public Brush ButtonGlazeLight { get; private init; } = Brushes.Transparent;
        public Brush ButtonGlazeClose { get; private init; } = Brushes.Transparent;
        public Brush SheenDark { get; private init; } = Brushes.Transparent;
        public Brush SheenLight { get; private init; } = Brushes.Transparent;
        public Pen ButtonBorderDark { get; private init; } = new();
        public Pen ButtonBorderLight { get; private init; } = new();
        public Pen ButtonBorderClose { get; private init; } = new();
        public Pen ButtonHaloDark { get; private init; } = new();
        public Pen ButtonHaloLight { get; private init; } = new();
        public Pen ButtonInnerRim { get; private init; } = new();
        public Pen CornerNotchDark { get; private init; } = new();
        public Pen CornerNotchLight { get; private init; } = new();
        public Brush GlintDark { get; private init; } = Brushes.White;
        public Brush GlintLight { get; private init; } = Brushes.White;
        public Brush GlintGoldDark { get; private init; } = Brushes.Gold;
        public Brush GlintGoldLight { get; private init; } = Brushes.Gold;
        public Brush ParticleGold { get; private init; } = Brushes.Gold;
        public Pen RippleIcePen { get; private init; } = new();
        public Pen RippleGoldPen { get; private init; } = new();

        public Pen GarlandGlowPen { get; private init; } = new();
        public Pen GarlandWirePen { get; private init; } = new();
        public Pen CordPen { get; private init; } = new();
        public Brush[] BulbHalos { get; private init; } = [];
        public Brush[] BulbCores { get; private init; } = [];

        public static FrostPalette Create()
        {
            bool isDark = Theme.IsDark;
            bool sidebarDark = isDark;
            if (Theme.Brush("Shell.Sidebar") is SolidColorBrush sb)
                sidebarDark = (0.2126 * sb.Color.R + 0.7152 * sb.Color.G + 0.0722 * sb.Color.B) < 140;

            static SolidColorBrush Solid(byte a, byte r, byte g, byte b)
            {
                var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
                brush.Freeze();
                return brush;
            }

            static Pen Line(byte a, byte r, byte g, byte b, double thickness)
            {
                var pen = new Pen(Solid(a, r, g, b), thickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round,
                };
                pen.Freeze();
                return pen;
            }

            static LinearGradientBrush VGrad(Color top, Color bottom)
            {
                var brush = new LinearGradientBrush(top, bottom, new Point(0.5, 0), new Point(0.5, 1));
                brush.Freeze();
                return brush;
            }

            static LinearGradientBrush HGrad(GradientStopCollection stops)
            {
                var brush = new LinearGradientBrush(stops, new Point(0, 0.5), new Point(1, 0.5));
                brush.Freeze();
                return brush;
            }

            static RadialGradientBrush Halo(Color center)
            {
                var brush = new RadialGradientBrush(center, Color.FromArgb(0, center.R, center.G, center.B));
                brush.Freeze();
                return brush;
            }

            // Cozy holiday fairy lights harmonizing with Midnight Evergreen & Snowy Alpine: warm gold, berry red, evergreen mint, icy cyan.
            Color[] bulbColors =
            [
                Color.FromRgb(255, 206, 108),
                Color.FromRgb(236, 86, 108),
                Color.FromRgb(92, 212, 152),
                Color.FromRgb(138, 224, 255),
            ];
            var halos = new Brush[bulbColors.Length];
            var cores = new Brush[bulbColors.Length];
            for (int i = 0; i < bulbColors.Length; i++)
            {
                var c = bulbColors[i];
                halos[i] = Halo(Color.FromArgb(isDark ? (byte)185 : (byte)145, c.R, c.G, c.B));
                cores[i] = Solid(245, c.R, c.G, c.B);
            }

            return new FrostPalette
            {
                IsDark = isDark,
                SidebarIsDark = sidebarDark,

                SnowFillDark = VGrad(Color.FromArgb(245, 245, 251, 255), Color.FromArgb(228, 198, 226, 246)),
                SnowFillLight = VGrad(Color.FromArgb(252, 255, 255, 255), Color.FromArgb(242, 212, 230, 240)),
                SnowShadowDark = Solid(95, 6, 24, 22),
                SnowShadowLight = Solid(70, 92, 132, 124),
                SnowOutlineDark = Line(125, 192, 228, 245, 0.75),
                SnowOutlineLight = Line(150, 128, 168, 162, 0.88),
                SnowHighlightPen = Line(220, 255, 255, 255, 0.95),
                SnowFluffCrestPen = Line(245, 255, 245, 205, 1.35),

                IcicleFillDark = VGrad(Color.FromArgb(225, 232, 249, 255), Color.FromArgb(170, 118, 202, 238)),
                IcicleFillLight = VGrad(Color.FromArgb(220, 226, 245, 255), Color.FromArgb(185, 102, 176, 214)),
                IciclePenDark = Line(175, 214, 246, 255, 0.65),
                IciclePenLight = Line(165, 92, 152, 192, 0.75),

                ButtonGlazeDark = VGrad(Color.FromArgb(36, 220, 246, 255), Color.FromArgb(14, 160, 218, 235)),
                ButtonGlazeLight = VGrad(Color.FromArgb(38, 148, 214, 240), Color.FromArgb(16, 220, 244, 255)),
                ButtonGlazeClose = VGrad(Color.FromArgb(26, 255, 235, 240), Color.FromArgb(12, 255, 190, 200)),
                SheenDark = HGrad(
                [
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb(85, 238, 248, 255), 0.5),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
                ]),
                SheenLight = HGrad(
                [
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb(125, 255, 252, 240), 0.5),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
                ]),
                ButtonBorderDark = Line(224, 194, 238, 255, 1.3),
                ButtonBorderLight = Line(205, 58, 148, 192, 1.25),
                ButtonBorderClose = Line(200, 245, 228, 232, 1.15),
                ButtonHaloDark = Line(76, 128, 210, 242, 2.9),
                ButtonHaloLight = Line(68, 118, 192, 222, 2.6),
                ButtonInnerRim = Line(175, 255, 250, 236, 0.85),
                CornerNotchDark = Line(205, 230, 248, 255, 0.95),
                CornerNotchLight = Line(175, 76, 160, 196, 0.95),
                GlintDark = Solid(245, 240, 252, 255),
                GlintLight = Solid(235, 112, 198, 242),
                GlintGoldDark = Solid(245, 248, 210, 120),
                GlintGoldLight = Solid(230, 196, 138, 32),
                ParticleGold = Solid(235, 242, 200, 108),
                RippleIcePen = Line(isDark ? (byte)155 : (byte)135, isDark ? (byte)176 : (byte)64, isDark ? (byte)236 : (byte)162, isDark ? (byte)255 : (byte)204, 1.35),
                RippleGoldPen = Line(isDark ? (byte)130 : (byte)115, isDark ? (byte)238 : (byte)184, isDark ? (byte)196 : (byte)132, isDark ? (byte)96 : (byte)34, 1.0),

                GarlandGlowPen = Line(isDark ? (byte)58 : (byte)45, 148, 222, 242, 3.2),
                GarlandWirePen = Line(isDark ? (byte)165 : (byte)145, isDark ? (byte)204 : (byte)120, isDark ? (byte)236 : (byte)168, isDark ? (byte)246 : (byte)164, 1.0),
                CordPen = Line(isDark ? (byte)112 : (byte)98, isDark ? (byte)138 : (byte)66, isDark ? (byte)180 : (byte)106, isDark ? (byte)174 : (byte)96, 0.85),
                BulbHalos = halos,
                BulbCores = cores,
            };
        }
    }
}
