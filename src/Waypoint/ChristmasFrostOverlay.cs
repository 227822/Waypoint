using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Waypoint;

/// <summary>
/// Lightweight, purely visual winter overlay on <see cref="MainWindow"/> split into 3 retained
/// <see cref="DrawingVisual"/> layers inside a single click-through <see cref="Adorner"/>:
/// <list type="bullet">
///   <item><b>Static snow caps</b>: rebuilt ONLY on coalesced scroll/resize/tab/discovery/palette change.</item>
///   <item><b>Header fairy lights</b>: pre-baked glow sprites + cached cord geometry, ticked gently at ~9 FPS
///         on <see cref="DispatcherPriority.Background"/> when idle.</item>
///   <item><b>Transient FX</b>: active icy button hover, click frost ripples, and fluff/sparkle particles,
///         driven by an auto-stopping ~30 FPS <see cref="DispatcherTimer"/> (zero <c>CompositionTarget.Rendering</c> VSYNC spin).</item>
/// </list>
/// </summary>
public sealed class ChristmasFrostOverlay
{
    const int MaxParticles = 64;
    const int MaxRipples = 6;
    const int MaxBulbStates = 64;
    const int AlphaSteps = 4;
    const int RippleAlphaSteps = 8;

    static readonly double[] SnowBulbPhases = [0.0, 1.3, 2.7, 4.1, 5.2, 0.8, 2.1, 3.6];

    MainWindow? _window;
    FrameworkElement? _adornedRoot;
    AdornerLayer? _adornerLayer;
    FrostAdorner? _adorner;
    DrawingVisual? _staticCardsVisual;
    DrawingVisual? _garlandVisual;
    DrawingVisual? _fxVisual;
    ListBox? _sectionsList;
    Border? _sidebarBorder;
    Border? _statusStrip;
    Border? _branchChip;
    Border? _modeSwitch;

    readonly RoutedEventHandler _mouseEnterHandler;
    readonly RoutedEventHandler _mouseLeaveHandler;
    readonly ScrollChangedEventHandler _scrollChangedHandler;
    readonly SelectionChangedEventHandler _selectionChangedHandler;

    readonly List<HoverState> _hovers = [];
    readonly List<SnowCard> _cards = [];
    readonly FrostParticle[] _particles = new FrostParticle[MaxParticles];
    readonly ClickRipple[] _ripples = new ClickRipple[MaxRipples];
    readonly BulbPhysics[] _bulbs = new BulbPhysics[MaxBulbStates];

    readonly DispatcherTimer _discoveryTimer;
    readonly DispatcherTimer _deferredDiscoveryTimer;
    readonly DispatcherTimer _garlandTimer;
    readonly DispatcherTimer _fxTimer;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Random _rng = new(20261225);

    bool _active;
    bool _dirtyCards = true;
    bool _scrollRedrawPending;
    bool _reduceMotion;
    bool _bakedIsDark;
    Color _bakedSidebarColor;
    int _particleCursor;
    int _rippleCursor;
    double _lastFrameTime;
    double _lastGarlandRedraw;
    double _lastFluffTime;
    int _lastCardSignature;
    bool _hasStripRect;
    Rect _cachedStripRect;
    Geometry? _cachedGarlandCord;
    double _cachedGarlandWidth = -1;
    double _cachedGarlandLeft = -1;
    double _cachedGarlandTop = -1;
    int _cachedGarlandBulbs;
    WeakReference<DependencyObject>? _lastHoverSource;
    FrameworkElement? _lastHoverTarget;

    FrostPalette? _palette;

    public ChristmasFrostOverlay()
    {
        _mouseEnterHandler = OnPointerEntered;
        _mouseLeaveHandler = OnPointerLeft;
        _scrollChangedHandler = OnScrollChanged;
        _selectionChangedHandler = OnSelectionChanged;

        // Low-frequency check for dynamically toggled cards (e.g. update bars) — skips rebuild if unchanged.
        _discoveryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1800),
        };
        _discoveryTimer.Tick += (_, _) =>
        {
            if (!_active || _window is null || !_window.IsVisible || _window.WindowState == WindowState.Minimized)
                return;
            int sig = ComputeQuickCardSignature();
            if (sig != _lastCardSignature)
            {
                _dirtyCards = true;
                RefreshCardsAndRedrawStatic();
            }
        };

        _deferredDiscoveryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(95),
        };
        _deferredDiscoveryTimer.Tick += (_, _) =>
        {
            _deferredDiscoveryTimer.Stop();
            if (!_active)
                return;
            _dirtyCards = true;
            RefreshCardsAndRedrawStatic();
        };

        // Auto-stopping ~30 FPS FX timer (replaces CompositionTarget.Rendering to eliminate 120–240 Hz VSYNC spin).
        _fxTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _fxTimer.Tick += OnFxTick;

        // Gentle ~9 FPS twinkle timer on Background priority so idle lights never preempt input/layout.
        _garlandTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(110),
        };
        _garlandTimer.Tick += (_, _) =>
        {
            if (!_active || _reduceMotion || _window is null || !_window.IsVisible || _window.WindowState == WindowState.Minimized)
                return;
            if (_fxTimer.IsEnabled || !_hasStripRect)
                return;
            RedrawGarland(_clock.Elapsed.TotalSeconds);
        };
    }

    /// <summary>Attaches event hooks and prepares the overlay lazily (no sprite baking while inactive).</summary>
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
        window.AddHandler(ScrollViewer.ScrollChangedEvent, _scrollChangedHandler, handledEventsToo: true);
        window.AddHandler(Selector.SelectionChangedEvent, _selectionChangedHandler, handledEventsToo: true);

        if (window.IsLoaded)
            EnsureAdorner();
    }

    /// <summary>Unhooks all event handlers, stops timers, and removes the adorner.</summary>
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
            EnsureAdorner();
            EnsurePalette();
            _dirtyCards = true;
            _lastFrameTime = _clock.Elapsed.TotalSeconds;

            if (_adorner is not null)
                _adorner.Visibility = Visibility.Visible;

            if (_window is { IsLoaded: true })
                RefreshCardsAndRedrawStatic();

            _discoveryTimer.Start();
            if (!_reduceMotion)
                _garlandTimer.Start();
        }
        else
        {
            StopActivity();
        }
    }

    /// <summary>Rebuilds cached sprites only when light/dark mode, sidebar luminance, or motion preference changed.</summary>
    public void RefreshPalette()
    {
        if (!_active && _palette is null)
            return;

        bool changed = EnsurePalette();
        if (!changed)
            return;

        if (_reduceMotion)
        {
            StopFxTimer();
            _garlandTimer.Stop();
        }
        else if (_active && _window is { IsLoaded: true } && !_fxTimer.IsEnabled)
        {
            _garlandTimer.Start();
        }

        if (_active && _window is { IsLoaded: true })
        {
            _dirtyCards = true;
            RefreshCardsAndRedrawStatic();
            RedrawFx(_clock.Elapsed.TotalSeconds);
        }
    }

    /// <summary>Returns true if the palette/sprites were newly built or changed.</summary>
    bool EnsurePalette()
    {
        bool isDark = Theme.IsDark;
        bool reduceMotion = Theme.Current.ReduceMotion;
        Color sidebarColor = Theme.Brush("Shell.Sidebar") is SolidColorBrush sb ? sb.Color : (isDark ? Colors.Black : Colors.White);

        bool motionChanged = _reduceMotion != reduceMotion;
        _reduceMotion = reduceMotion;

        if (_palette is not null && _bakedIsDark == isDark && _bakedSidebarColor == sidebarColor)
            return motionChanged;

        _bakedIsDark = isDark;
        _bakedSidebarColor = sidebarColor;
        _palette = FrostPalette.Create(isDark, sidebarColor);
        return true;
    }

    /// <summary>Passively notifies the overlay of pointer movement (backward-compatible 2-arg overload).</summary>
    public void NotifyPointerMove(Point position, Vector velocity) => NotifyPointerMove(position, velocity, null);

    /// <summary>
    /// Single coalesced pointer-move entry point driven by <see cref="ChristmasTheme"/>:
    /// updates cached hover target (skipping tree walks on the same source), nudges nearby fairy lights,
    /// and kicks off delicate snow-cap fluff specks using O(1) cached bounds math.
    /// </summary>
    internal void NotifyPointerMove(Point position, Vector velocity, DependencyObject? originalSource)
    {
        if (!_active)
            return;

        // Hover tracking with cached DependencyObject source so intra-button moves skip visual-tree walks.
        if (originalSource is not null)
        {
            bool sameSource = _lastHoverSource is not null &&
                              _lastHoverSource.TryGetTarget(out var prev) &&
                              ReferenceEquals(prev, originalSource);
            if (!sameSource)
            {
                _lastHoverSource = new WeakReference<DependencyObject>(originalSource);
                var target = FindFrostTarget(originalSource);
                if (!ReferenceEquals(target, _lastHoverTarget))
                {
                    if (_lastHoverTarget is not null && !_lastHoverTarget.IsMouseOver)
                        DeactivateHover(_lastHoverTarget);
                    _lastHoverTarget = target;
                    if (target is not null)
                        ActivateHover(target);
                }
            }
        }

        if (_reduceMotion)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        bool wokeFx = false;

        // Nudge nearby StatusStrip fairy-light bulbs using cached strip rect.
        if (_hasStripRect &&
            position.Y >= _cachedStripRect.Top - 16 && position.Y <= _cachedStripRect.Top + 28 &&
            position.X >= _cachedStripRect.Left - 12 && position.X <= _cachedStripRect.Right + 12)
        {
            int bulbCount = _cachedGarlandBulbs;
            if (bulbCount >= 2)
            {
                double step = _cachedStripRect.Width / bulbCount;
                for (int i = 0; i < bulbCount; i++)
                {
                    double bx = _cachedStripRect.Left + (i + 0.5) * step;
                    double by = _cachedStripRect.Top + 3.8;
                    double dx = position.X - bx;
                    double dy = position.Y - by;
                    double distSq = dx * dx + dy * dy;
                    if (distSq < 42.0 * 42.0)
                    {
                        double falloff = 1.0 - Math.Sqrt(distSq) / 42.0;
                        double push = Math.Clamp(velocity.X * 0.014, -14.0, 14.0) * falloff;
                        _bulbs[i].SwayVel += push;
                        _bulbs[i].GlowBoost = Math.Min(1.0, Math.Max(_bulbs[i].GlowBoost, falloff * 0.95));
                        wokeFx = true;
                    }
                }
            }
        }

        // Sweep across cached card top edges to release delicate snow/gold specks.
        double speedSq = velocity.X * velocity.X + velocity.Y * velocity.Y;
        if (speedSq > 2500.0 && now - _lastFluffTime > 0.07)
        {
            for (int i = 0; i < _cards.Count; i++)
            {
                var card = _cards[i];
                if (card.IsStatusStrip || !card.HasCachedRect)
                    continue;
                var rect = card.CachedRect;
                if (position.X >= rect.Left - 4 && position.X <= rect.Right + 4 &&
                    position.Y >= rect.Top - 12 && position.Y <= rect.Top + 10)
                {
                    _lastFluffTime = now;
                    int puffs = speedSq > 200000.0 ? 3 : 2;
                    for (int p = 0; p < puffs; p++)
                    {
                        double px = position.X + (_rng.NextDouble() - 0.5) * 16.0;
                        double py = rect.Top - _rng.NextDouble() * 3.0;
                        double vx = velocity.X * (0.04 + _rng.NextDouble() * 0.05) + (_rng.NextDouble() - 0.5) * 38.0;
                        double vy = -16.0 - _rng.NextDouble() * 30.0;
                        SpawnParticle(px, py, vx, vy, 3.8 + _rng.NextDouble() * 3.4, 0.50 + _rng.NextDouble() * 0.28,
                            gold: _rng.NextDouble() < 0.28, star: _rng.NextDouble() < 0.35);
                    }
                    wokeFx = true;
                    break;
                }
            }
        }

        if (wokeFx)
            StartFxTimer();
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
            Duration = 0.55,
            MaxRadius = 42.0,
        };

        const int burst = 6;
        for (int i = 0; i < burst; i++)
        {
            double angle = (Math.PI * 2.0 * i / burst) + (_rng.NextDouble() - 0.5) * 0.45;
            double spd = 36.0 + _rng.NextDouble() * 52.0;
            SpawnParticle(
                position.X + Math.Cos(angle) * 3.0,
                position.Y + Math.Sin(angle) * 3.0,
                Math.Cos(angle) * spd,
                Math.Sin(angle) * spd - 8.0,
                4.2 + _rng.NextDouble() * 3.4,
                0.44 + _rng.NextDouble() * 0.22,
                gold: i % 3 == 0,
                star: i % 2 == 0);
        }

        StartFxTimer();
        RedrawFx(_clock.Elapsed.TotalSeconds);
    }

    /// <summary>Passively notifies the overlay that the mouse left the window.</summary>
    public void NotifyPointerLeave()
    {
        _lastHoverSource = null;
        _lastHoverTarget = null;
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
            Kind = (star ? 2 : 0) + (gold ? 1 : 0),
        };
    }

    void StopActivity()
    {
        StopFxTimer();
        _garlandTimer.Stop();
        _discoveryTimer.Stop();
        _deferredDiscoveryTimer.Stop();
        _hovers.Clear();
        _cards.Clear();
        _lastHoverSource = null;
        _lastHoverTarget = null;
        _hasStripRect = false;
        _scrollRedrawPending = false;
        _cachedGarlandCord = null;
        _cachedGarlandWidth = -1;
        Array.Clear(_particles);
        Array.Clear(_ripples);
        Array.Clear(_bulbs);
        _dirtyCards = true;
        _lastCardSignature = 0;

        ClearVisual(_staticCardsVisual);
        ClearVisual(_garlandVisual);
        ClearVisual(_fxVisual);

        if (_adorner is not null)
            _adorner.Visibility = Visibility.Collapsed;
    }

    static void ClearVisual(DrawingVisual? visual)
    {
        if (visual is null)
            return;
        using var dc = visual.RenderOpen();
    }

    void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        EnsureAdorner();
        if (_active)
        {
            EnsurePalette();
            _dirtyCards = true;
            if (_adorner is not null)
                _adorner.Visibility = Visibility.Visible;
            RefreshCardsAndRedrawStatic();
            if (!_reduceMotion && !_fxTimer.IsEnabled)
                _garlandTimer.Start();
        }
    }

    void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_active)
            return;
        _dirtyCards = true;
        ScheduleDeferredDiscovery();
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
        }
    }

    void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_active || _hovers.Count == 0)
            return;
        _hovers.Clear();
        _lastHoverSource = null;
        _lastHoverTarget = null;
        RedrawFx(_clock.Elapsed.TotalSeconds);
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
        else if (!_scrollRedrawPending && _window is not null)
        {
            // Coalesce bursty wheel/drag scroll deltas to one redraw per Background tick.
            _scrollRedrawPending = true;
            _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                _scrollRedrawPending = false;
                if (_active)
                    RedrawStaticCards();
            });
        }
    }

    void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_active)
            return;
        _dirtyCards = true;
        ScheduleDeferredDiscovery();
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
        {
            _lastHoverSource = new WeakReference<DependencyObject>(source);
            _lastHoverTarget = target;
            ActivateHover(target);
        }
    }

    void OnPointerLeft(object sender, RoutedEventArgs e)
    {
        if (!_active || e.OriginalSource is not DependencyObject source)
            return;

        var target = FindFrostTarget(source);
        if (target is not null && !target.IsMouseOver)
        {
            if (ReferenceEquals(_lastHoverTarget, target))
                _lastHoverTarget = null;
            DeactivateHover(target);
        }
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
        EnsurePalette();
        if (_palette is null)
            return;

        for (int i = 0; i < _hovers.Count; i++)
        {
            if (ReferenceEquals(_hovers[i].Element, target))
            {
                var existing = _hovers[i];
                if (!existing.Entering)
                {
                    existing.Entering = true;
                    existing.SheenProgress = _reduceMotion ? 0.38 : 0.0;
                    existing.IcicleGrow = _reduceMotion ? 1.0 : 0.0;
                    if (_reduceMotion)
                        existing.Opacity = 1.0;
                    StartFxTimer();
                    RedrawFx(_clock.Elapsed.TotalSeconds);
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
            corner,
            _adornedRoot is not null ? CollectAncestorScrollers(target) : [])
        {
            Entering = true,
            Opacity = _reduceMotion ? 1.0 : 0.30,
            SheenProgress = _reduceMotion ? 0.38 : 0.0,
            IcicleGrow = _reduceMotion ? 1.0 : 0.0,
        };

        _hovers.Add(state);
        StartFxTimer();
        RedrawFx(_clock.Elapsed.TotalSeconds);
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
                StartFxTimer();
                RedrawFx(_clock.Elapsed.TotalSeconds);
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
        _staticCardsVisual = new DrawingVisual();
        _garlandVisual = new DrawingVisual();
        _fxVisual = new DrawingVisual();
        _adorner = new FrostAdorner(root, _staticCardsVisual, _garlandVisual, _fxVisual)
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
        _staticCardsVisual = null;
        _garlandVisual = null;
        _fxVisual = null;
    }

    void StartFxTimer()
    {
        if (!_active || _reduceMotion || _window is not { IsLoaded: true })
            return;

        if (!_fxTimer.IsEnabled)
        {
            _garlandTimer.Stop();
            _lastFrameTime = _clock.Elapsed.TotalSeconds;
            _fxTimer.Start();
        }
    }

    void StopFxTimer()
    {
        if (!_fxTimer.IsEnabled)
            return;
        _fxTimer.Stop();
        if (_active && !_reduceMotion && _window is { IsLoaded: true })
            _garlandTimer.Start();
    }

    void OnFxTick(object? sender, EventArgs e)
    {
        if (!_active || _window is null || !_window.IsVisible || _window.WindowState == WindowState.Minimized)
        {
            StopFxTimer();
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrameTime, 0.0, 0.06);
        _lastFrameTime = now;

        bool keepRunning = false;
        bool garlandMoved = false;

        // 1. Hover transitions & icicle growth.
        for (int i = _hovers.Count - 1; i >= 0; i--)
        {
            var h = _hovers[i];
            if (!h.Element.IsVisible || !h.Element.IsLoaded)
            {
                _hovers.RemoveAt(i);
                continue;
            }

            h.Age += dt;
            if (h.Entering)
            {
                if (h.Opacity < 1.0)
                {
                    h.Opacity = Math.Min(1.0, h.Opacity + dt * 9.5);
                    keepRunning = true;
                }
                if (h.SheenProgress < 1.0)
                {
                    h.SheenProgress = Math.Min(1.0, h.SheenProgress + dt * 2.8);
                    keepRunning = true;
                }
                if (h.IcicleGrow < 1.0)
                {
                    h.IcicleGrow = Math.Min(1.0, h.IcicleGrow + dt * 5.2);
                    keepRunning = true;
                }
            }
            else
            {
                h.Opacity = Math.Max(0.0, h.Opacity - dt * 7.0);
                h.IcicleGrow = Math.Max(0.0, h.IcicleGrow - dt * 7.0);
                keepRunning = true;
                if (h.Opacity <= 0.01)
                    _hovers.RemoveAt(i);
            }
        }

        // 2. Fairy-light pendulum spring physics.
        for (int i = 0; i < _cachedGarlandBulbs; i++)
        {
            ref var b = ref _bulbs[i];
            if (Math.Abs(b.SwayX) > 0.04 || Math.Abs(b.SwayVel) > 0.09 || b.GlowBoost > 0.03)
            {
                double accel = -b.SwayX * 42.0 - b.SwayVel * 5.0;
                b.SwayVel += accel * dt;
                b.SwayX = Math.Clamp(b.SwayX + b.SwayVel * dt, -9.0, 9.0);
                b.GlowBoost = Math.Max(0.0, b.GlowBoost - dt * 1.6);
                garlandMoved = true;
                keepRunning = true;
            }
            else
            {
                b.SwayX = 0;
                b.SwayVel = 0;
                b.GlowBoost = 0;
            }
        }

        // 3. Click frost ripples.
        for (int i = 0; i < MaxRipples; i++)
        {
            ref var r = ref _ripples[i];
            if (!r.Active)
                continue;
            r.Age += dt;
            if (r.Age >= r.Duration)
                r.Active = false;
            else
                keepRunning = true;
        }

        // 4. Particles.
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
            p.Vx *= Math.Max(0.0, 1.0 - dt * 2.2);
            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            keepRunning = true;
        }

        if (_dirtyCards)
            RefreshCardsAndRedrawStatic();

        RedrawFx(now);
        if (garlandMoved || (_hasStripRect && now - _lastGarlandRedraw >= 0.11))
            RedrawGarland(now);

        if (!keepRunning)
            StopFxTimer();
    }

    int ComputeQuickCardSignature()
    {
        if (_window is null)
            return 0;
        int sig = _cards.Count * 17;
        for (int i = 0; i < _cards.Count; i++)
            sig = sig * 31 + (_cards[i].Element.IsVisible ? 1 : 0);
        if (_window.FindName("ExileUpdateBar") is Border e)
            sig = sig * 31 + (e.IsVisible ? 3 : 2);
        if (_window.FindName("UpdateBar") is Border u)
            sig = sig * 31 + (u.IsVisible ? 5 : 4);
        return sig;
    }

    void RefreshCardsAndRedrawStatic()
    {
        _dirtyCards = false;
        _cards.Clear();
        _hasStripRect = false;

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

        _lastCardSignature = ComputeQuickCardSignature();
        RedrawStaticCards();
        RedrawGarland(_clock.Elapsed.TotalSeconds);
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
        var card = new SnowCard(border, border.CornerRadius, seed, isSidebarCard, isStatusStrip, isCompact, scrollers)
        {
            CachedRect = rect,
            HasCachedRect = true,
        };
        _cards.Add(card);
        if (isStatusStrip)
        {
            _cachedStripRect = rect;
            _hasStripRect = true;
        }
        else
        {
            seenRects.Add(rect);
        }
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
                _cards.Add(new SnowCard(border, border.CornerRadius, seed, isSidebar, isStatusStrip: false, isCompact: false, scrollers)
                {
                    CachedRect = rect,
                    HasCachedRect = true,
                });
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

    void RedrawStaticCards()
    {
        if (_staticCardsVisual is null || _adornedRoot is null || _palette is null)
            return;

        using var dc = _staticCardsVisual.RenderOpen();
        if (!_active)
            return;

        double rootW = _adornedRoot.ActualWidth;
        double rootH = _adornedRoot.ActualHeight;
        if (rootW <= 0 || rootH <= 0)
            return;

        var rootBounds = new Rect(0, 0, rootW, rootH);

        for (int i = 0; i < _cards.Count; i++)
        {
            var card = _cards[i];
            if (!TryGetBounds(card.Element, _adornedRoot, out var rect))
            {
                card.HasCachedRect = false;
                continue;
            }

            card.CachedRect = rect;
            card.HasCachedRect = true;

            if (card.IsStatusStrip)
            {
                _cachedStripRect = rect;
                _hasStripRect = true;
                continue;
            }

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

            bool needsClip = card.ClipHosts.Count > 0;
            if (needsClip)
                dc.PushClip(new RectangleGeometry(clipRect));
            DrawCardSnowCap(dc, card, rect, _palette);
            if (needsClip)
                dc.Pop();
        }
    }

    static void DrawCardSnowCap(DrawingContext dc, SnowCard card, Rect rect, FrostPalette palette)
    {
        double w = rect.Width;
        double corner = Math.Min(Math.Max(card.Radius.TopLeft, card.Radius.TopRight), Math.Min(10, w * 0.15));
        double capHeight = card.IsCompact ? 4.6 : 6.2;
        bool useDarkBackdrop = card.IsSidebarCard ? palette.SidebarIsDark : palette.IsDark;

        card.EnsureGeometry(w, corner, capHeight, card.IsCompact);
        if (card.SnowGeometry is null)
            return;

        dc.PushTransform(new TranslateTransform(rect.Left, rect.Top));

        dc.PushTransform(new TranslateTransform(0, 1.8));
        dc.DrawGeometry(useDarkBackdrop ? palette.SnowShadowDark : palette.SnowShadowLight, null, card.SnowGeometry);
        dc.Pop();

        Brush fill = useDarkBackdrop ? palette.SnowFillDark : palette.SnowFillLight;
        Pen outline = useDarkBackdrop ? palette.SnowOutlineDark : palette.SnowOutlineLight;
        dc.DrawGeometry(fill, outline, card.SnowGeometry);

        if (card.CrestGeometry is not null)
            dc.DrawGeometry(null, palette.SnowHighlightPen, card.CrestGeometry);

        if (card.IciclesGeometry is not null)
        {
            Brush icicleFill = useDarkBackdrop ? palette.IcicleFillDark : palette.IcicleFillLight;
            Pen iciclePen = useDarkBackdrop ? palette.IciclePenDark : palette.IciclePenLight;
            dc.DrawGeometry(icicleFill, iciclePen, card.IciclesGeometry);
        }

        int glintCount = card.IsCompact ? 1 : Math.Clamp((int)(w / 160.0), 1, 3);
        for (int g = 0; g < glintCount; g++)
        {
            double frac = (g + 0.35 + (card.Seed * 0.43 + g * 0.29) % 0.4) / glintCount;
            double gx = Math.Clamp(frac * w, 12, w - 12);
            double gy = -capHeight * (0.45 + 0.25 * Math.Sin(card.Seed * 19.0 + g * 2.1));
            var sprite = palette.ParticleSprites[(g % 2 == 1 ? 3 : 2)][2];
            dc.DrawImage(sprite, new Rect(gx - 3.6, gy - 3.6, 7.2, 7.2));
        }

        dc.Pop();
    }

    void RedrawGarland(double time)
    {
        if (_garlandVisual is null || _palette is null)
            return;

        _lastGarlandRedraw = time;
        using var dc = _garlandVisual.RenderOpen();
        if (!_active || !_hasStripRect || _cachedStripRect.Width < 40)
            return;

        double left = _cachedStripRect.Left;
        double top = _cachedStripRect.Top;
        double width = _cachedStripRect.Width;

        dc.DrawLine(_palette.GarlandGlowPen, new Point(left, top + 0.8), new Point(left + width, top + 0.8));
        dc.DrawLine(_palette.GarlandWirePen, new Point(left, top + 0.5), new Point(left + width, top + 0.5));

        const double spacing = 54.0;
        int bulbCount = Math.Min(MaxBulbStates, Math.Max(2, (int)(width / spacing)));
        double step = width / bulbCount;
        _cachedGarlandBulbs = bulbCount;

        if (_cachedGarlandCord is null ||
            Math.Abs(_cachedGarlandWidth - width) > 0.5 ||
            Math.Abs(_cachedGarlandLeft - left) > 0.5 ||
            Math.Abs(_cachedGarlandTop - top) > 0.5)
        {
            _cachedGarlandWidth = width;
            _cachedGarlandLeft = left;
            _cachedGarlandTop = top;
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
            _cachedGarlandCord = wire;
        }

        dc.DrawGeometry(null, _palette.CordPen, _cachedGarlandCord);

        for (int i = 0; i < bulbCount; i++)
        {
            double swayX = _reduceMotion ? 0.0 : _bulbs[i].SwayX;
            double glowBoost = _reduceMotion ? 0.0 : _bulbs[i].GlowBoost;

            double bx = left + (i + 0.5) * step + swayX;
            double by = top + 3.8 + Math.Abs(swayX) * 0.14;
            int colorIdx = i % _palette.BulbHaloSprites.Length;
            double phase = SnowBulbPhases[i % SnowBulbPhases.Length] + i * 0.37;
            double chase = _reduceMotion
                ? 0.72
                : 0.40 + 0.36 * Math.Sin(time * 2.15 - i * 0.65) + 0.24 * Math.Sin(time * (1.45 + (i % 3) * 0.28) + phase);
            double norm = Math.Clamp(chase * 0.78 + glowBoost * 0.55, 0.0, 1.0);
            int bucket = Math.Min(AlphaSteps - 1, (int)(norm * AlphaSteps));

            double hs = 8.0 + glowBoost * 3.5;
            dc.DrawImage(_palette.BulbHaloSprites[colorIdx][bucket], new Rect(bx - hs, by - hs * 0.85, hs * 2.0, hs * 1.7));
            dc.DrawEllipse(_palette.BulbCoreBrushes[colorIdx][bucket], null, new Point(bx, by), 2.1, 2.5);
            dc.DrawEllipse(Brushes.White, null, new Point(bx - 0.5, by - 0.8), 0.7, 0.8);
        }
    }

    void RedrawFx(double time)
    {
        if (_fxVisual is null || _adornedRoot is null || _palette is null)
            return;

        using var dc = _fxVisual.RenderOpen();
        if (!_active)
            return;

        for (int i = 0; i < _hovers.Count; i++)
        {
            var hover = _hovers[i];
            if (hover.Opacity <= 0.01)
                continue;
            if (!TryGetBounds(hover.Element, _adornedRoot, out var rect))
                continue;

            bool needsClip = hover.ClipHosts.Count > 0;
            if (needsClip)
            {
                var clipRect = new Rect(0, 0, _adornedRoot.ActualWidth, _adornedRoot.ActualHeight);
                bool hidden = false;
                for (int s = 0; s < hover.ClipHosts.Count; s++)
                {
                    if (TryGetBounds(hover.ClipHosts[s], _adornedRoot, out var svRect))
                    {
                        clipRect.Intersect(svRect);
                        if (clipRect.IsEmpty)
                        {
                            hidden = true;
                            break;
                        }
                    }
                }
                if (hidden)
                    continue;
                clipRect.Inflate(8, 12);
                dc.PushClip(new RectangleGeometry(clipRect));
            }

            DrawButtonFrost(dc, hover, rect, time, _palette);

            if (needsClip)
                dc.Pop();
        }

        for (int i = 0; i < MaxRipples; i++)
        {
            ref var r = ref _ripples[i];
            if (!r.Active)
                continue;

            double t = r.Age / r.Duration;
            double ease = 1.0 - Math.Pow(1.0 - t, 3.0);
            double radius = 4.0 + r.MaxRadius * ease;
            int penIdx = Math.Clamp((int)((1.0 - t) * RippleAlphaSteps), 0, RippleAlphaSteps - 1);

            dc.DrawEllipse(null, _palette.RippleIcePens[penIdx], new Point(r.X, r.Y), radius, radius);
            if (t < 0.72)
                dc.DrawEllipse(null, _palette.RippleGoldPens[penIdx], new Point(r.X, r.Y), radius * 0.68, radius * 0.68);
        }

        for (int i = 0; i < MaxParticles; i++)
        {
            ref var p = ref _particles[i];
            if (!p.Active)
                continue;

            double t = p.Age / p.Life;
            int bucket = Math.Clamp((int)((1.0 - t) * AlphaSteps), 0, AlphaSteps - 1);
            double half = p.Size * (1.05 - t * 0.35) * 0.5;
            dc.DrawImage(_palette.ParticleSprites[p.Kind][bucket], new Rect(p.X - half, p.Y - half, half * 2.0, half * 2.0));
        }
    }

    void DrawButtonFrost(DrawingContext dc, HoverState hover, Rect rect, double time, FrostPalette palette)
    {
        double opacity = hover.Opacity;
        if (opacity <= 0.01 || rect.Width < 12 || rect.Height < 12)
            return;

        bool darkSurface = hover.DarkSurface;
        double r = Math.Min(hover.CornerRadius, Math.Min(rect.Width, rect.Height) * 0.5);
        bool pushOp = opacity < 0.96;

        if (pushOp)
            dc.PushOpacity(opacity);

        var outer = rect;
        outer.Inflate(1.2, 1.2);
        if (!hover.IsCloseButton)
            dc.DrawRoundedRectangle(null, darkSurface ? palette.ButtonHaloDark : palette.ButtonHaloLight, outer, r + 1, r + 1);

        var glazeRect = rect;
        glazeRect.Inflate(-0.5, -0.5);
        Brush glaze = hover.IsCloseButton
            ? palette.ButtonGlazeClose
            : darkSurface ? palette.ButtonGlazeDark : palette.ButtonGlazeLight;
        dc.DrawRoundedRectangle(glaze, null, glazeRect, r, r);

        double sheenPos = _reduceMotion ? 0.38 : hover.SheenProgress;
        if (sheenPos is > 0.02 and < 0.98 && !hover.IsCloseButton)
        {
            dc.PushClip(new RectangleGeometry(rect, r, r));
            double bandWidth = Math.Max(18, rect.Width * 0.32);
            double x = rect.Left - bandWidth + sheenPos * (rect.Width + bandWidth * 2.0);
            double slant = rect.Height * 0.45;
            var sheen = new StreamGeometry();
            using (var ctx = sheen.Open())
            {
                ctx.BeginFigure(new Point(x + slant, rect.Top), true, true);
                ctx.LineTo(new Point(x + slant + bandWidth, rect.Top), true, false);
                ctx.LineTo(new Point(x + bandWidth, rect.Bottom), true, false);
                ctx.LineTo(new Point(x, rect.Bottom), true, false);
            }
            sheen.Freeze();
            dc.DrawGeometry(darkSurface ? palette.SheenDark : palette.SheenLight, null, sheen);
            dc.Pop();
        }

        Pen borderPen = hover.IsCloseButton
            ? palette.ButtonBorderClose
            : darkSurface ? palette.ButtonBorderDark : palette.ButtonBorderLight;
        dc.DrawRoundedRectangle(null, borderPen, rect, r, r);

        if (!hover.IsSmall && rect.Width >= 24 && rect.Height >= 20)
        {
            var inner = rect;
            inner.Inflate(-1.1, -1.1);
            dc.DrawRoundedRectangle(null, palette.ButtonInnerRim, inner, Math.Max(0, r - 1), Math.Max(0, r - 1));
        }

        Pen cp = darkSurface ? palette.CornerNotchDark : palette.CornerNotchLight;
        double len = Math.Min(6.5, Math.Min(rect.Width, rect.Height) * 0.24);
        if (len >= 2.5)
        {
            dc.DrawLine(cp, new Point(rect.Right - len, rect.Top + 1.0), new Point(rect.Right - 1.0, rect.Top + len));
            dc.DrawLine(cp, new Point(rect.Left + 1.0, rect.Bottom - len), new Point(rect.Left + len, rect.Bottom - 1.0));
        }

        double pulse = _reduceMotion ? 0.9 : 0.78 + 0.22 * Math.Sin(time * 3.8 + hover.Age * 2.4);
        double gs = (hover.IsSmall ? 5.0 : 6.5) * pulse;
        dc.DrawImage(palette.ParticleSprites[2][3], new Rect(rect.Left + 2.0 - gs, rect.Top + 2.0 - gs, gs * 2.0, gs * 2.0));
        double gs2 = gs * 0.88;
        dc.DrawImage(palette.ParticleSprites[3][3], new Rect(rect.Right - 2.0 - gs2, rect.Bottom - 2.0 - gs2, gs2 * 2.0, gs2 * 2.0));

        if (!hover.IsSmall && rect.Width >= 56 && rect.Height >= 24 && hover.IcicleGrow > 0.06)
        {
            Brush icicleFill = darkSurface ? palette.IcicleFillDark : palette.IcicleFillLight;
            Pen iciclePen = darkSurface ? palette.IciclePenDark : palette.IciclePenLight;
            double grow = 1.0 - Math.Pow(1.0 - hover.IcicleGrow, 2.5);
            var icicles = hover.GetOrBuildIciclesGeometry(rect, grow);
            dc.DrawGeometry(icicleFill, iciclePen, icicles);
        }

        if (pushOp)
            dc.Pop();
    }

    static BitmapSource BakeGlowSprite(int size, Color color, byte peakAlpha, double power)
    {
        var wb = new WriteableBitmap(size, size, 96, 96, PixelFormats.Pbgra32, null);
        int stride = size * 4;
        byte[] pixels = new byte[stride * size];
        double center = (size - 1) * 0.5;
        double invRadius = 1.0 / center;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = (x - center) * invRadius;
                double dy = (y - center) * invRadius;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d >= 1.0)
                    continue;
                byte a = (byte)Math.Round(peakAlpha * Math.Pow(1.0 - d, power));
                if (a == 0)
                    continue;
                double pm = a / 255.0;
                int idx = y * stride + x * 4;
                pixels[idx + 0] = (byte)Math.Round(color.B * pm);
                pixels[idx + 1] = (byte)Math.Round(color.G * pm);
                pixels[idx + 2] = (byte)Math.Round(color.R * pm);
                pixels[idx + 3] = a;
            }
        }
        wb.WritePixels(new Int32Rect(0, 0, size, size), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    static BitmapSource BakeStarSprite(int size, Color color, byte peakAlpha)
    {
        var wb = new WriteableBitmap(size, size, 96, 96, PixelFormats.Pbgra32, null);
        int stride = size * 4;
        byte[] pixels = new byte[stride * size];
        double center = (size - 1) * 0.5;
        double invRadius = 1.0 / center;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = Math.Abs(x - center) * invRadius;
                double dy = Math.Abs(y - center) * invRadius;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d >= 1.0)
                    continue;
                double spikeX = Math.Exp(-dy * 9.0) * (1.0 - dx);
                double spikeY = Math.Exp(-dx * 9.0) * (1.0 - dy);
                double core = Math.Pow(Math.Max(0.0, 1.0 - d * 1.35), 2.5);
                double intensity = Math.Clamp(Math.Max(Math.Max(spikeX, spikeY), core), 0.0, 1.0);
                byte a = (byte)Math.Round(peakAlpha * intensity);
                if (a == 0)
                    continue;
                double pm = a / 255.0;
                int idx = y * stride + x * 4;
                pixels[idx + 0] = (byte)Math.Round(color.B * pm);
                pixels[idx + 1] = (byte)Math.Round(color.G * pm);
                pixels[idx + 2] = (byte)Math.Round(color.R * pm);
                pixels[idx + 3] = a;
            }
        }
        wb.WritePixels(new Int32Rect(0, 0, size, size), pixels, stride, 0);
        wb.Freeze();
        return wb;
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
        public int Kind;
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

    sealed class FrostAdorner : Adorner
    {
        readonly Visual[] _visuals;

        public FrostAdorner(UIElement adornedElement, DrawingVisual staticCards, DrawingVisual garland, DrawingVisual fx)
            : base(adornedElement)
        {
            _visuals = [staticCards, garland, fx];
            for (int i = 0; i < _visuals.Length; i++)
                AddVisualChild(_visuals[i]);
        }

        protected override int VisualChildrenCount => _visuals.Length;
        protected override Visual GetVisualChild(int index) => _visuals[index];
        protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) => null!;
        protected override GeometryHitTestResult HitTestCore(GeometryHitTestParameters hitTestParameters) => null!;
    }

    sealed class HoverState(
        FrameworkElement element,
        bool darkSurface,
        bool isSmall,
        bool isCloseButton,
        double cornerRadius,
        List<FrameworkElement> clipHosts)
    {
        Geometry? _cachedIcicles;
        Rect _cachedRect;
        double _cachedGrow = -1;

        public FrameworkElement Element { get; } = element;
        public bool DarkSurface { get; } = darkSurface;
        public bool IsSmall { get; } = isSmall;
        public bool IsCloseButton { get; } = isCloseButton;
        public double CornerRadius { get; } = cornerRadius;
        public List<FrameworkElement> ClipHosts { get; } = clipHosts;
        public bool Entering { get; set; }
        public double Opacity { get; set; }
        public double SheenProgress { get; set; }
        public double IcicleGrow { get; set; }
        public double Age { get; set; }

        public Geometry GetOrBuildIciclesGeometry(Rect rect, double grow)
        {
            if (_cachedIcicles is not null &&
                _cachedRect == rect &&
                Math.Abs(_cachedGrow - grow) < 0.02)
                return _cachedIcicles;

            _cachedRect = rect;
            _cachedGrow = grow;
            int count = rect.Width >= 130 ? 4 : rect.Width >= 85 ? 3 : 2;
            var icicles = new StreamGeometry();
            using (var ctx = icicles.Open())
            {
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
                    double iy = rect.Bottom - 0.5;
                    ctx.BeginFigure(new Point(ix - ihw, iy), true, true);
                    ctx.LineTo(new Point(ix + ihw, iy), true, false);
                    ctx.LineTo(new Point(ix, iy + ilen), true, false);
                }
            }
            icicles.Freeze();
            _cachedIcicles = icicles;
            return icicles;
        }
    }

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
        public Rect CachedRect { get; set; }
        public bool HasCachedRect { get; set; }
        public Geometry? SnowGeometry { get; private set; }
        public Geometry? CrestGeometry { get; private set; }
        public Geometry? IciclesGeometry { get; private set; }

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

            var ic = new StreamGeometry();
            bool hasIcicles = false;
            using (var ictx = ic.Open())
            {
                void AddIcicle(double x, double y, double hw, double len)
                {
                    ictx.BeginFigure(new Point(x - hw, y), true, true);
                    ictx.LineTo(new Point(x + hw, y), true, false);
                    ictx.LineTo(new Point(x, y + len), true, false);
                    hasIcicles = true;
                }

                if (compact)
                {
                    if (width >= 65)
                    {
                        AddIcicle(leftX + 4.5, bottomRightY + 0.4, 1.5, 4.4);
                        AddIcicle(rightX - 5.0, bottomRightY + 0.4, 1.4, 3.8);
                    }
                }
                else
                {
                    AddIcicle(leftX + 6.5, bottomRightY + 0.4, 2.0, 6.2 + (Seed * 2.8) % 2.4);
                    AddIcicle(rightX - 7.0, bottomRightY + 0.4, 1.9, 5.4 + ((Seed + 0.37) * 3.1) % 2.8);
                    if (width >= 220)
                        AddIcicle(leftX + 14.5, bottomRightY + 0.3, 1.4, 4.1);
                    if (width >= 360)
                        AddIcicle(rightX - 15.5, bottomRightY + 0.3, 1.5, 4.6);
                }
            }
            if (hasIcicles)
            {
                ic.Freeze();
                IciclesGeometry = ic;
            }
            else
            {
                IciclesGeometry = null;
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

        public Pen[] RippleIcePens { get; private init; } = [];
        public Pen[] RippleGoldPens { get; private init; } = [];
        public BitmapSource[][] ParticleSprites { get; private init; } = [];

        public Pen GarlandGlowPen { get; private init; } = new();
        public Pen GarlandWirePen { get; private init; } = new();
        public Pen CordPen { get; private init; } = new();
        public BitmapSource[][] BulbHaloSprites { get; private init; } = [];
        public Brush[][] BulbCoreBrushes { get; private init; } = [];

        public static FrostPalette Create(bool isDark, Color sidebarColor)
        {
            bool sidebarDark = (0.2126 * sidebarColor.R + 0.7152 * sidebarColor.G + 0.0722 * sidebarColor.B) < 140;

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

            Color[] bulbColors =
            [
                Color.FromRgb(255, 206, 108),
                Color.FromRgb(236, 86, 108),
                Color.FromRgb(92, 212, 152),
                Color.FromRgb(138, 224, 255),
            ];
            var bulbHalos = new BitmapSource[bulbColors.Length][];
            var bulbCores = new Brush[bulbColors.Length][];
            for (int c = 0; c < bulbColors.Length; c++)
            {
                bulbHalos[c] = new BitmapSource[AlphaSteps];
                bulbCores[c] = new Brush[AlphaSteps];
                for (int s = 0; s < AlphaSteps; s++)
                {
                    double frac = (s + 1.0) / AlphaSteps;
                    byte ha = (byte)Math.Round((isDark ? 165 : 130) * (0.35 + 0.65 * frac));
                    byte ca = (byte)Math.Round(165 + 85 * frac);
                    bulbHalos[c][s] = BakeGlowSprite(20, bulbColors[c], ha, 2.0);
                    bulbCores[c][s] = Solid(ca, bulbColors[c].R, bulbColors[c].G, bulbColors[c].B);
                }
            }

            Color iceColor = isDark ? Color.FromRgb(226, 246, 255) : Color.FromRgb(98, 186, 232);
            Color goldColor = isDark ? Color.FromRgb(248, 212, 120) : Color.FromRgb(198, 140, 34);
            var particleSprites = new BitmapSource[4][];
            for (int k = 0; k < 4; k++)
                particleSprites[k] = new BitmapSource[AlphaSteps];
            for (int s = 0; s < AlphaSteps; s++)
            {
                byte a = (byte)Math.Round(55 + (s + 1.0) / AlphaSteps * 185);
                particleSprites[0][s] = BakeGlowSprite(12, iceColor, a, 1.5);
                particleSprites[1][s] = BakeGlowSprite(12, goldColor, a, 1.5);
                particleSprites[2][s] = BakeStarSprite(16, iceColor, a);
                particleSprites[3][s] = BakeStarSprite(16, goldColor, a);
            }

            var rippleIce = new Pen[RippleAlphaSteps];
            var rippleGold = new Pen[RippleAlphaSteps];
            for (int s = 0; s < RippleAlphaSteps; s++)
            {
                double frac = (s + 1.0) / RippleAlphaSteps;
                rippleIce[s] = Line((byte)Math.Round((isDark ? 155 : 135) * frac),
                    isDark ? (byte)176 : (byte)64, isDark ? (byte)236 : (byte)162, isDark ? (byte)255 : (byte)204, 1.35);
                rippleGold[s] = Line((byte)Math.Round((isDark ? 130 : 115) * frac),
                    isDark ? (byte)238 : (byte)184, isDark ? (byte)196 : (byte)132, isDark ? (byte)96 : (byte)34, 1.0);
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

                RippleIcePens = rippleIce,
                RippleGoldPens = rippleGold,
                ParticleSprites = particleSprites,

                GarlandGlowPen = Line(isDark ? (byte)58 : (byte)45, 148, 222, 242, 3.2),
                GarlandWirePen = Line(isDark ? (byte)165 : (byte)145, isDark ? (byte)204 : (byte)120, isDark ? (byte)236 : (byte)168, isDark ? (byte)246 : (byte)164, 1.0),
                CordPen = Line(isDark ? (byte)112 : (byte)98, isDark ? (byte)138 : (byte)66, isDark ? (byte)180 : (byte)106, isDark ? (byte)174 : (byte)96, 0.85),
                BulbHaloSprites = bulbHalos,
                BulbCoreBrushes = bulbCores,
            };
        }
    }
}
