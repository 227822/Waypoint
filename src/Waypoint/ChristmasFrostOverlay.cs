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
/// Zero-per-tick-redraw, purely visual winter overlay on <see cref="MainWindow"/> built entirely from
/// retained <see cref="DrawingVisual"/> layers inside a single click-through <see cref="Adorner"/>:
/// <list type="bullet">
///   <item><b>Static snow caps</b>: discovered at most once per tab (cached) and capped to top-level cards;
///         invalidated cleanly on inner tab switches, expander toggles, card visibility changes, zoom/palette
///         changes, resize, or scroll of a <see cref="ScrollViewer"/> that actually holds a card.</item>
///   <item><b>Header fairy lights</b>: cord drawn once; each bulb is its own tiny retained <see cref="DrawingVisual"/>
///         animated strictly via <c>Opacity</c> and <c>Offset</c> from <see cref="ChristmasTheme"/>'s unified
///         adaptive VSync <see cref="StepFrame"/> loop (zero <c>RenderOpen()</c> per frame).</item>
///   <item><b>Hover frost, click ripples &amp; fluff particles</b>: small pre-allocated retained visual pools animated
///         strictly via <c>Offset</c>, <c>Opacity</c>, and <c>ScaleTransform</c> from the same unified
///         adaptive VSync <see cref="StepFrame"/> loop (60 FPS active / 30 FPS idle, zero timers, zero
///         <c>PushOpacity</c> or <c>PushClip</c> per frame).</item>
/// </list>
/// </summary>
public sealed class ChristmasFrostOverlay
{
    const int MaxHoverSlots = 3;
    const int MaxRippleSlots = 4;
    const int MaxParticleSlots = 20;
    const int MaxBulbSlots = 48;
    const int MaxCardsPerTab = 6;

    static readonly Vector ParkedOffset = new(-500, -500);
    static readonly double[] SnowBulbPhases = [0.0, 1.3, 2.7, 4.1, 5.2, 0.8, 2.1, 3.6];

    MainWindow? _window;
    FrameworkElement? _adornedRoot;
    AdornerLayer? _adornerLayer;
    FrostAdorner? _adorner;
    Panel? _tabHostPanel;
    ListBox? _sectionsList;
    Border? _sidebarBorder;
    Border? _statusStrip;
    Border? _branchChip;
    Border? _modeSwitch;

    DrawingVisual? _staticCardsVisual;
    DrawingVisual? _garlandCordVisual;
    readonly BulbSlot[] _bulbs = new BulbSlot[MaxBulbSlots];
    readonly HoverSlot[] _hoverSlots = new HoverSlot[MaxHoverSlots];
    readonly RippleSlot[] _ripples = new RippleSlot[MaxRippleSlots];
    readonly ParticleSlot[] _particles = new ParticleSlot[MaxParticleSlots];

    readonly RoutedEventHandler _mouseEnterHandler;
    readonly RoutedEventHandler _mouseLeaveHandler;
    readonly MouseButtonEventHandler _mouseUpHandler;
    readonly RoutedEventHandler _buttonClickHandler;
    readonly ScrollChangedEventHandler _scrollChangedHandler;
    readonly SelectionChangedEventHandler _selectionChangedHandler;
    readonly RoutedEventHandler _expanderToggledHandler;

    readonly Dictionary<FrameworkElement, List<SnowCard>> _tabCardsCache = [];
    readonly List<SnowCard> _activeCards = [];
    readonly List<SnowCard> _chromeCards = [];
    readonly List<FrameworkElement> _trackedCardElements = [];
    readonly HashSet<ScrollViewer> _activeScrollViewers = [];

    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Random _rng = new(20261225);

    static bool MotionReduced => Theme.Current.ReduceMotion || !SystemParameters.ClientAreaAnimation;

    bool _active;
    bool _chromeDiscovered;
    bool _scrollRedrawPending;
    bool _postClickSyncPending;
    bool _layoutSyncHooked;
    bool _reduceMotion;
    bool _bakedIsDark;
    Color _bakedSidebarColor;
    double _bakedZoom = -1;
    public bool HasActiveInteraction { get; private set; }
    int _rippleCursor;
    int _particleCursor;
    int _activeBulbCount;
    double _elapsed;
    double _lastFluffTime;
    bool _hasStripRect;
    Rect _cachedStripRect;
    double _cachedGarlandWidth = -1;
    double _cachedGarlandLeft = -1;
    double _cachedGarlandTop = -1;
    FrameworkElement? _lastHoverTarget;

    FrostPalette? _palette;

    public ChristmasFrostOverlay()
    {
        _mouseEnterHandler = OnPointerEntered;
        _mouseLeaveHandler = OnPointerLeft;
        _mouseUpHandler = OnPreviewMouseLeftButtonUp;
        _buttonClickHandler = OnButtonClicked;
        _scrollChangedHandler = OnScrollChanged;
        _selectionChangedHandler = OnSelectionChanged;
        _expanderToggledHandler = OnExpanderToggled;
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
        _tabHostPanel = FindTabHostPanel();

        window.Loaded += OnWindowLoaded;
        window.SizeChanged += OnWindowSizeChanged;
        window.StateChanged += OnWindowStateChanged;
        window.Deactivated += OnWindowDeactivated;
        window.AddHandler(UIElement.MouseEnterEvent, _mouseEnterHandler, handledEventsToo: true);
        window.AddHandler(UIElement.MouseLeaveEvent, _mouseLeaveHandler, handledEventsToo: true);
        window.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, _mouseUpHandler, handledEventsToo: true);
        window.AddHandler(ButtonBase.ClickEvent, _buttonClickHandler, handledEventsToo: true);
        window.AddHandler(ScrollViewer.ScrollChangedEvent, _scrollChangedHandler, handledEventsToo: true);
        window.AddHandler(Selector.SelectionChangedEvent, _selectionChangedHandler, handledEventsToo: true);
        window.AddHandler(Expander.ExpandedEvent, _expanderToggledHandler, handledEventsToo: true);
        window.AddHandler(Expander.CollapsedEvent, _expanderToggledHandler, handledEventsToo: true);
        if (_statusStrip is not null)
            _statusStrip.IsVisibleChanged += OnStatusStripVisibilityChanged;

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
            window.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent, _mouseUpHandler);
            window.RemoveHandler(ButtonBase.ClickEvent, _buttonClickHandler);
            window.RemoveHandler(ScrollViewer.ScrollChangedEvent, _scrollChangedHandler);
            window.RemoveHandler(Selector.SelectionChangedEvent, _selectionChangedHandler);
            window.RemoveHandler(Expander.ExpandedEvent, _expanderToggledHandler);
            window.RemoveHandler(Expander.CollapsedEvent, _expanderToggledHandler);
        }
        if (_statusStrip is not null)
            _statusStrip.IsVisibleChanged -= OnStatusStripVisibilityChanged;

        RemoveAdorner();

        _tabCardsCache.Clear();
        _chromeCards.Clear();
        _chromeDiscovered = false;
        _tabHostPanel = null;
        _sectionsList = null;
        _sidebarBorder = null;
        _statusStrip = null;
        _branchChip = null;
        _modeSwitch = null;
        _window = null;
    }

    /// <summary>Activates or deactivates rendering with zero idle overhead when inactive.</summary>
    public void SetActive(bool active)
    {
        if (_active == active)
            return;

        _active = active;

        if (active)
        {
            EnsureAdorner();
            EnsurePalette();

            if (_adorner is not null)
                _adorner.Visibility = Visibility.Visible;

            if (_window is { IsLoaded: true })
            {
                ApplyActiveTabCards(forceRediscover: false);
                RebuildGarlandLayout();
                UpdateBulbVisuals(_elapsed, 0.0, applyPhysics: false);
            }
        }
        else
        {
            StopActivity();
        }
    }

    /// <summary>Rebuilds cached sprites and pre-drawn pools when mode, sidebar colour, motion, or text zoom changed.</summary>
    public void RefreshPalette()
    {
        if (!_active && _palette is null)
            return;

        bool prevReduce = _reduceMotion;
        double zoom = Theme.Zoom;
        bool zoomChanged = Math.Abs(_bakedZoom - zoom) > 0.001;
        bool paletteChanged = EnsurePalette();

        if (!paletteChanged && !zoomChanged)
            return;

        _bakedZoom = zoom;

        if (_reduceMotion && !prevReduce)
            ClearTransientEffects();

        if (_active && _window is { IsLoaded: true })
        {
            if (paletteChanged)
                PopulateStaticPoolVisuals();

            if (zoomChanged)
            {
                _tabCardsCache.Clear();
                _cachedGarlandWidth = -1;
                ClearHoverSlots();
                _lastHoverTarget = null;
            }

            ApplyActiveTabCards(forceRediscover: zoomChanged);
            RebuildGarlandLayout();
            UpdateBulbVisuals(_elapsed, 0.0, applyPhysics: false);

            if (zoomChanged)
            {
                // Resnap snow caps and fairy lights once the new LayoutTransform zoom pass completes.
                HookLayoutSync();
                _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (!_active)
                        return;
                    _tabCardsCache.Clear();
                    _cachedGarlandWidth = -1;
                    ApplyActiveTabCards(forceRediscover: true);
                    RebuildGarlandLayout();
                    UpdateBulbVisuals(_elapsed, 0.0, applyPhysics: false);
                });
            }
            else
            {
                ClearHoverSlots();
            }
        }
    }

    bool EnsurePalette()
    {
        bool isDark = Theme.IsDark;
        bool reduceMotion = MotionReduced;
        Color sidebarColor = Theme.Brush("Shell.Sidebar") is SolidColorBrush sb
            ? sb.Color
            : (isDark ? Colors.Black : Colors.White);

        bool motionChanged = _reduceMotion != reduceMotion;
        _reduceMotion = reduceMotion;
        _bakedZoom = Theme.Zoom;

        if (_palette is not null && _bakedIsDark == isDark && _bakedSidebarColor == sidebarColor)
            return motionChanged;

        _bakedIsDark = isDark;
        _bakedSidebarColor = sidebarColor;
        _palette = FrostPalette.Create(isDark, sidebarColor);
        PopulateStaticPoolVisuals();
        return true;
    }

    void ClearTransientEffects()
    {
        HasActiveInteraction = false;
        ClearHoverSlots();
        _lastHoverTarget = null;

        for (int i = 0; i < MaxRippleSlots; i++)
        {
            _ripples[i].Active = false;
            if (_ripples[i].Visual is { } v)
            {
                v.Opacity = 0;
                v.Offset = ParkedOffset;
            }
        }

        for (int i = 0; i < MaxParticleSlots; i++)
        {
            _particles[i].Active = false;
            if (_particles[i].Visual is { } v)
            {
                v.Opacity = 0;
                v.Offset = ParkedOffset;
            }
        }
    }

    /// <summary>Passively notifies the overlay of pointer movement (backward-compatible 2-arg overload).</summary>
    public void NotifyPointerMove(Point position, Vector velocity) => NotifyPointerMove(position, velocity, null);

    /// <summary>
    /// Single coalesced pointer-move entry point driven by <see cref="ChristmasTheme"/>.
    /// Skips visual-tree walks whenever the current hovered target still has <c>IsMouseOver == true</c>.
    /// </summary>
    internal void NotifyPointerMove(Point position, Vector velocity, DependencyObject? originalSource)
    {
        if (!_active)
            return;

        // O(1) hover fast-path: moving across PackIcon/TextBlock/Border inside the same control skips tree walks!
        if (_lastHoverTarget is not null && !_lastHoverTarget.IsMouseOver)
        {
            DeactivateHover(_lastHoverTarget);
            _lastHoverTarget = null;
        }

        if (_lastHoverTarget is null && originalSource is not null)
        {
            var target = FindFrostTarget(originalSource);
            if (target is not null)
            {
                _lastHoverTarget = target;
                ActivateHover(target);
            }
        }

        if (_reduceMotion)
            return;

        double now = _clock.Elapsed.TotalSeconds;

        // Nudge nearby StatusStrip fairy-light bulbs (pure float math).
        if (_hasStripRect && _activeBulbCount >= 2 &&
            position.Y >= _cachedStripRect.Top - 16 && position.Y <= _cachedStripRect.Top + 28 &&
            position.X >= _cachedStripRect.Left - 12 && position.X <= _cachedStripRect.Right + 12)
        {
            double step = _cachedStripRect.Width / _activeBulbCount;
            for (int i = 0; i < _activeBulbCount; i++)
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
                    HasActiveInteraction = true;
                }
            }
        }

        // Sweep across cached card top edges to puff a couple retained sparkle specks.
        double speedSq = velocity.X * velocity.X + velocity.Y * velocity.Y;
        if (speedSq > 3600.0 && now - _lastFluffTime > 0.11)
        {
            for (int i = 0; i < _activeCards.Count; i++)
            {
                var card = _activeCards[i];
                if (!card.HasCachedRect)
                    continue;
                var rect = card.CachedRect;
                if (position.X >= rect.Left - 4 && position.X <= rect.Right + 4 &&
                    position.Y >= rect.Top - 12 && position.Y <= rect.Top + 10)
                {
                    _lastFluffTime = now;
                    for (int p = 0; p < 2; p++)
                    {
                        double px = position.X + (_rng.NextDouble() - 0.5) * 16.0;
                        double py = rect.Top - _rng.NextDouble() * 3.0;
                        double vx = velocity.X * (0.04 + _rng.NextDouble() * 0.04) + (_rng.NextDouble() - 0.5) * 34.0;
                        double vy = -16.0 - _rng.NextDouble() * 26.0;
                        SpawnParticle(px, py, vx, vy, 0.50 + _rng.NextDouble() * 0.25);
                    }
                    break;
                }
            }
        }
    }

    /// <summary>Passively triggers a retained expanding frost ripple and tiny sparkle burst at the click point.</summary>
    public void NotifyClick(Point position)
    {
        if (!_active || _reduceMotion || _palette is null)
            return;

        ref var r = ref _ripples[_rippleCursor];
        _rippleCursor = (_rippleCursor + 1) % MaxRippleSlots;
        r.Active = true;
        r.Age = 0.0;
        r.Duration = 0.52;
        if (r.Visual is not null && r.Scale is not null)
        {
            r.Visual.Offset = new Vector(position.X, position.Y);
            r.Visual.Opacity = 0.9;
            r.Scale.ScaleX = 0.1;
            r.Scale.ScaleY = 0.1;
        }
        HasActiveInteraction = true;

        for (int i = 0; i < 4; i++)
        {
            double angle = (Math.PI * 0.5 * i) + (_rng.NextDouble() - 0.5) * 0.55;
            double spd = 34.0 + _rng.NextDouble() * 44.0;
            SpawnParticle(
                position.X + Math.Cos(angle) * 3.0,
                position.Y + Math.Sin(angle) * 3.0,
                Math.Cos(angle) * spd,
                Math.Sin(angle) * spd - 6.0,
                0.42 + _rng.NextDouble() * 0.22);
        }
    }

    /// <summary>Passively notifies the overlay that the mouse left the window.</summary>
    public void NotifyPointerLeave()
    {
        if (_lastHoverTarget is not null)
        {
            DeactivateHover(_lastHoverTarget);
            _lastHoverTarget = null;
        }
    }

    void SpawnParticle(double x, double y, double vx, double vy, double maxLife)
    {
        ref var p = ref _particles[_particleCursor];
        _particleCursor = (_particleCursor + 1) % MaxParticleSlots;
        p.Active = true;
        p.X = x;
        p.Y = y;
        p.Vx = vx;
        p.Vy = vy;
        p.Age = 0.0;
        p.Life = maxLife;
        if (p.Visual is not null)
        {
            p.Visual.Offset = new Vector(x, y);
            p.Visual.Opacity = 0.85;
        }
        HasActiveInteraction = true;
    }

    void StopActivity()
    {
        UnhookLayoutSync();
        UnsubscribeTrackedCards();
        _activeCards.Clear();
        _activeScrollViewers.Clear();
        _lastHoverTarget = null;
        _scrollRedrawPending = false;
        _postClickSyncPending = false;
        _hasStripRect = false;
        _cachedGarlandWidth = -1;
        _activeBulbCount = 0;

        ClearVisual(_staticCardsVisual);
        ClearVisual(_garlandCordVisual);
        ClearHoverSlots();

        for (int i = 0; i < MaxBulbSlots; i++)
        {
            _bulbs[i].SwayX = 0;
            _bulbs[i].SwayVel = 0;
            _bulbs[i].GlowBoost = 0;
            if (_bulbs[i].Visual is { } v)
            {
                v.Opacity = 0;
                v.Offset = ParkedOffset;
            }
        }

        for (int i = 0; i < MaxRippleSlots; i++)
        {
            _ripples[i].Active = false;
            if (_ripples[i].Visual is { } v)
            {
                v.Opacity = 0;
                v.Offset = ParkedOffset;
            }
        }

        for (int i = 0; i < MaxParticleSlots; i++)
        {
            _particles[i].Active = false;
            if (_particles[i].Visual is { } v)
            {
                v.Opacity = 0;
                v.Offset = ParkedOffset;
            }
        }

        if (_adorner is not null)
            _adorner.Visibility = Visibility.Collapsed;
    }

    void ClearHoverSlots()
    {
        for (int i = 0; i < MaxHoverSlots; i++)
        {
            var slot = _hoverSlots[i];
            if (slot is null)
                continue;
            slot.Target = null;
            slot.Entering = false;
            slot.Opacity = 0;
            slot.Container.Opacity = 0;
            slot.Container.Offset = ParkedOffset;
            slot.Container.Clip = null;
            slot.SheenVisual.Opacity = 0;
            ClearVisual(slot.FrameVisual);
        }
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
            if (_adorner is not null)
                _adorner.Visibility = Visibility.Visible;
            ApplyActiveTabCards(forceRediscover: false);
            RebuildGarlandLayout();
            UpdateBulbVisuals(_elapsed, 0.0, applyPhysics: false);
        }
    }

    void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_active)
            return;
        ClearHoverSlots();
        _lastHoverTarget = null;
        RedrawStaticCards();
        RebuildGarlandLayout();
    }

    void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (!_active)
            return;
        if (_window?.WindowState != WindowState.Minimized)
        {
            RedrawStaticCards();
            RebuildGarlandLayout();
        }
    }

    void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_active)
            return;
        _lastHoverTarget = null;
        ClearHoverSlots();
    }

    void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_active || _activeScrollViewers.Count == 0)
            return;

        // Ignore scroll events from ScrollViewers that don't actually hold a snow-capped card!
        if (e.OriginalSource is ScrollViewer sv && !_activeScrollViewers.Contains(sv))
            return;

        if (!_scrollRedrawPending && _window is not null)
        {
            _scrollRedrawPending = true;
            _window.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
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

        // Outer left sidebar Sections switch: instant cached same-frame snow caps.
        if (_sectionsList is not null && ReferenceEquals(e.Source, _sectionsList))
        {
            _lastHoverTarget = null;
            ClearHoverSlots();

            var tabView = GetActiveTabView();
            if (tabView is not null && _tabCardsCache.ContainsKey(tabView) && tabView.IsArrangeValid && tabView.ActualWidth > 0)
            {
                UnhookLayoutSync();
                ApplyActiveTabCards(forceRediscover: false);
                return;
            }

            if (tabView is not null && tabView.ActualWidth > 0)
            {
                UnhookLayoutSync();
                ApplyActiveTabCards(forceRediscover: false);
            }
            else
            {
                HookLayoutSync();
            }
            return;
        }

        // Inner TabControl switch (e.g. Mods My Mods / Browse, ModPage Overview / Commands / Settings / Versions):
        // invalidate the active outer tab's cache and immediately clear stale caps, then re-discover after layout.
        if (e.Source is TabControl)
        {
            InvalidateActiveTabAndSync();
        }
    }

    void OnStatusStripVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_active)
            return;

        _cachedGarlandWidth = -1;
        RebuildGarlandLayout();
        if (e.NewValue is true)
            HookLayoutSync();
    }

    void OnExpanderToggled(object sender, RoutedEventArgs e)
    {
        if (!_active)
            return;
        InvalidateActiveTabAndSync();
    }

    void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => SchedulePostClickCardSync();

    void OnButtonClicked(object sender, RoutedEventArgs e) => SchedulePostClickCardSync();

    void SchedulePostClickCardSync()
    {
        if (!_active || _postClickSyncPending || _window is null)
            return;

        // One coalesced post-click check catches visibility swaps (e.g. ModPage open/close via mouse, keyboard, or UIA).
        _postClickSyncPending = true;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _postClickSyncPending = false;
            if (!_active || _adornedRoot is null)
                return;
            SyncActiveTabIfChanged();
        });
    }

    void InvalidateActiveTabAndSync()
    {
        var tabView = GetActiveTabView();
        if (tabView is not null)
            _tabCardsCache.Remove(tabView);

        // Immediately drop non-chrome cards so vanished inner-tab caps never linger for even one frame.
        UnsubscribeTrackedCards();
        _activeCards.Clear();
        _activeCards.AddRange(_chromeCards);
        _activeScrollViewers.Clear();
        RedrawStaticCards();

        HookLayoutSync();
    }

    void SyncActiveTabIfChanged()
    {
        if (_adornedRoot is null)
            return;

        var tabView = GetActiveTabView();
        if (tabView is null || !tabView.IsVisible || tabView.ActualWidth <= 0)
            return;

        var discovered = new List<SnowCard>(MaxCardsPerTab);
        var seenRects = new List<Rect>(MaxCardsPerTab);
        WalkTabForCards(tabView, tabView.ActualWidth, tabView.ActualHeight, discovered, seenRects);

        int chromeCount = _chromeCards.Count;
        int currentCount = Math.Max(0, _activeCards.Count - chromeCount);
        bool changed = discovered.Count != currentCount;

        if (!changed)
        {
            for (int i = 0; i < discovered.Count; i++)
            {
                var cur = _activeCards[chromeCount + i];
                var next = discovered[i];
                if (!ReferenceEquals(cur.Element, next.Element) || !cur.Element.IsVisible)
                {
                    changed = true;
                    break;
                }
                if (!cur.HasCachedRect || !TryGetBounds(next.Element, _adornedRoot, out var nextRect) ||
                    Math.Abs(nextRect.Left - cur.CachedRect.Left) > 1.0 ||
                    Math.Abs(nextRect.Top - cur.CachedRect.Top) > 1.0 ||
                    Math.Abs(nextRect.Width - cur.CachedRect.Width) > 1.0)
                {
                    changed = true;
                    break;
                }
            }
        }

        if (!changed)
            return;

        _tabCardsCache[tabView] = discovered;
        ReplaceActiveCards(discovered);
        RedrawStaticCards();
        RebuildGarlandLayout();
    }

    void OnActiveCardVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_active || e.NewValue is true)
            return;
        InvalidateActiveTabAndSync();
    }

    void UnsubscribeTrackedCards()
    {
        for (int i = 0; i < _trackedCardElements.Count; i++)
            _trackedCardElements[i].IsVisibleChanged -= OnActiveCardVisibilityChanged;
        _trackedCardElements.Clear();
    }

    void ReplaceActiveCards(List<SnowCard> tabCards)
    {
        UnsubscribeTrackedCards();
        _activeCards.Clear();
        _activeCards.AddRange(_chromeCards);
        _activeScrollViewers.Clear();

        for (int i = 0; i < tabCards.Count; i++)
        {
            var card = tabCards[i];
            _activeCards.Add(card);
            card.Element.IsVisibleChanged += OnActiveCardVisibilityChanged;
            _trackedCardElements.Add(card.Element);
            for (int s = 0; s < card.ScrollViewers.Count; s++)
                _activeScrollViewers.Add(card.ScrollViewers[s]);
        }
    }

    void HookLayoutSync()
    {
        if (_layoutSyncHooked || _window is null)
            return;
        _layoutSyncHooked = true;
        _window.LayoutUpdated += OnOneShotLayoutSync;
    }

    void UnhookLayoutSync()
    {
        if (!_layoutSyncHooked || _window is null)
            return;
        _layoutSyncHooked = false;
        _window.LayoutUpdated -= OnOneShotLayoutSync;
    }

    void OnOneShotLayoutSync(object? sender, EventArgs e)
    {
        var tabView = GetActiveTabView();
        if (!_active)
        {
            UnhookLayoutSync();
            return;
        }
        if (tabView is null || tabView.ActualWidth <= 0)
            return;

        UnhookLayoutSync();
        ApplyActiveTabCards(forceRediscover: true);
    }

    void OnPointerEntered(object sender, RoutedEventArgs e)
    {
        if (!_active || e.OriginalSource is not DependencyObject source)
            return;

        var target = FindFrostTarget(source);
        if (target is not null)
        {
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
        if (_palette is null || _adornedRoot is null)
            return;

        // Reuse existing slot if already attached to this target.
        HoverSlot? chosen = null;
        for (int i = 0; i < MaxHoverSlots; i++)
        {
            var slot = _hoverSlots[i];
            if (slot is null)
                continue;
            if (ReferenceEquals(slot.Target, target))
            {
                slot.Entering = true;
                slot.SheenProgress = _reduceMotion ? 1.0 : 0.0;
                slot.SheenVisual.Opacity = _reduceMotion ? 0.0 : 1.0;
                if (_reduceMotion)
                {
                    slot.Opacity = 1.0;
                    slot.Container.Opacity = 1.0;
                }
                return;
            }
            if (slot.Target is null && chosen is null)
                chosen = slot;
        }

        // Otherwise evict the faintest slot.
        if (chosen is null)
        {
            chosen = _hoverSlots[0];
            for (int i = 1; i < MaxHoverSlots; i++)
            {
                if (_hoverSlots[i].Opacity < chosen.Opacity)
                    chosen = _hoverSlots[i];
            }
        }

        if (!TryGetBounds(target, _adornedRoot, out var rect))
            return;

        bool isSidebar = _sidebarBorder is not null && _sidebarBorder.IsAncestorOf(target);
        bool isCaption = target is Button b &&
                         (b.Name is "MinimizeWindowButton" or "MaximizeWindowButton" or "CloseWindowButton");
        bool isClose = target is Button cb && cb.Name == "CloseWindowButton";
        bool isSmall = isCaption || rect.Width < 46 || rect.Height < 24;
        double corner = 4.0;
        if (target is Button btn && rect.Width <= 34 && rect.Height <= 34 && !isCaption)
            corner = rect.Width * 0.5;
        else if (isCaption)
            corner = 0.0;

        bool darkSurface = isSidebar ? _palette.SidebarIsDark : _palette.IsDark;
        DrawRetainedHoverFrame(chosen, rect.Width, rect.Height, corner, darkSurface, isSmall, isClose, _palette);

        // Position Container ONCE (zero TransformToAncestor per tick!).
        chosen.Container.Offset = new Vector(rect.Left, rect.Top);
        chosen.Container.Clip = ComputeLocalScrollClip(target, rect);
        chosen.Target = target;
        chosen.Width = rect.Width;
        chosen.Height = rect.Height;
        chosen.Entering = true;
        chosen.Opacity = _reduceMotion ? 1.0 : 0.35;
        chosen.Container.Opacity = chosen.Opacity;
        chosen.SheenProgress = _reduceMotion ? 1.0 : 0.0;
        chosen.SheenVisual.Opacity = _reduceMotion || isClose ? 0.0 : 1.0;
        chosen.SheenVisual.Offset = new Vector(-Math.Max(22.0, rect.Width * 0.32), 0);
        if (!_reduceMotion)
            HasActiveInteraction = true;
    }

    void DeactivateHover(FrameworkElement target)
    {
        for (int i = 0; i < MaxHoverSlots; i++)
        {
            var slot = _hoverSlots[i];
            if (slot is null || !ReferenceEquals(slot.Target, target))
                continue;

            if (_reduceMotion)
            {
                slot.Target = null;
                slot.Entering = false;
                slot.Opacity = 0;
                slot.Container.Opacity = 0;
                slot.Container.Offset = ParkedOffset;
            }
            else
            {
                slot.Entering = false;
                HasActiveInteraction = true;
            }
            break;
        }
    }

    Geometry? ComputeLocalScrollClip(FrameworkElement target, Rect targetBounds)
    {
        if (_adornedRoot is null)
            return null;

        Rect clip = new(0, 0, _adornedRoot.ActualWidth, _adornedRoot.ActualHeight);
        bool hasScroller = false;
        DependencyObject? parent = VisualTreeHelper.GetParent(target);
        while (parent is not null && parent != _adornedRoot)
        {
            if (parent is ScrollViewer sv)
            {
                FrameworkElement clipHost = sv.Template?.FindName("PART_ScrollContentPresenter", sv) as FrameworkElement ?? sv;
                if (TryGetBounds(clipHost, _adornedRoot, out var svRect))
                {
                    clip.Intersect(svRect);
                    hasScroller = true;
                }
            }
            parent = VisualTreeHelper.GetParent(parent);
        }
        if (!hasScroller || clip.IsEmpty)
            return null;

        clip.Inflate(8, 12);
        var local = new Rect(clip.Left - targetBounds.Left, clip.Top - targetBounds.Top, clip.Width, clip.Height);
        var geom = new RectangleGeometry(local);
        geom.Freeze();
        return geom;
    }

    static void DrawRetainedHoverFrame(
        HoverSlot slot, double w, double h, double corner, bool darkSurface, bool isSmall, bool isClose, FrostPalette palette)
    {
        double r = Math.Min(corner, Math.Min(w, h) * 0.5);
        var rect = new Rect(0, 0, w, h);

        using (var dc = slot.FrameVisual.RenderOpen())
        {
            var outer = rect;
            outer.Inflate(1.2, 1.2);
            if (!isClose)
                dc.DrawRoundedRectangle(null, darkSurface ? palette.ButtonHaloDark : palette.ButtonHaloLight, outer, r + 1, r + 1);

            var glazeRect = rect;
            glazeRect.Inflate(-0.5, -0.5);
            Brush glaze = isClose
                ? palette.ButtonGlazeClose
                : darkSurface ? palette.ButtonGlazeDark : palette.ButtonGlazeLight;
            dc.DrawRoundedRectangle(glaze, null, glazeRect, r, r);

            Pen borderPen = isClose
                ? palette.ButtonBorderClose
                : darkSurface ? palette.ButtonBorderDark : palette.ButtonBorderLight;
            dc.DrawRoundedRectangle(null, borderPen, rect, r, r);

            if (!isSmall && w >= 24 && h >= 20)
            {
                var inner = rect;
                inner.Inflate(-1.1, -1.1);
                dc.DrawRoundedRectangle(null, palette.ButtonInnerRim, inner, Math.Max(0, r - 1), Math.Max(0, r - 1));
            }

            Pen cp = darkSurface ? palette.CornerNotchDark : palette.CornerNotchLight;
            double len = Math.Min(6.5, Math.Min(w, h) * 0.24);
            if (len >= 2.5)
            {
                dc.DrawLine(cp, new Point(w - len, 1.0), new Point(w - 1.0, len));
                dc.DrawLine(cp, new Point(1.0, h - len), new Point(len, h - 1.0));
            }

            double gs = isSmall ? 5.0 : 6.2;
            dc.DrawImage(palette.IceStarSprite, new Rect(2.0 - gs, 2.0 - gs, gs * 2.0, gs * 2.0));
            double gs2 = gs * 0.86;
            dc.DrawImage(palette.GoldStarSprite, new Rect(w - 2.0 - gs2, h - 2.0 - gs2, gs2 * 2.0, gs2 * 2.0));

            if (!isSmall && w >= 56 && h >= 24)
            {
                Brush icicleFill = darkSurface ? palette.IcicleFillDark : palette.IcicleFillLight;
                Pen iciclePen = darkSurface ? palette.IciclePenDark : palette.IciclePenLight;
                int count = w >= 130 ? 4 : w >= 85 ? 3 : 2;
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
                        double ix = w * frac;
                        double ilen = i % 2 == 0 ? 6.0 : 4.0;
                        double ihw = i % 2 == 0 ? 2.0 : 1.5;
                        double iy = h - 0.5;
                        ctx.BeginFigure(new Point(ix - ihw, iy), true, true);
                        ctx.LineTo(new Point(ix + ihw, iy), true, false);
                        ctx.LineTo(new Point(ix, iy + ilen), true, false);
                    }
                }
                icicles.Freeze();
                dc.DrawGeometry(icicleFill, iciclePen, icicles);
            }
        }

        // Pre-draw sheen band ONCE inside SheenClipHost (swept purely via SheenVisual.Offset!).
        var clip = new RectangleGeometry(rect, r, r);
        clip.Freeze();
        slot.SheenClipHost.Clip = clip;

        using (var sdc = slot.SheenVisual.RenderOpen())
        {
            if (!isClose)
            {
                double bandWidth = Math.Max(22.0, w * 0.32);
                double slant = h * 0.45;
                var sheen = new StreamGeometry();
                using (var ctx = sheen.Open())
                {
                    ctx.BeginFigure(new Point(slant, 0), true, true);
                    ctx.LineTo(new Point(slant + bandWidth, 0), true, false);
                    ctx.LineTo(new Point(bandWidth, h), true, false);
                    ctx.LineTo(new Point(0, h), true, false);
                }
                sheen.Freeze();
                sdc.DrawGeometry(darkSurface ? palette.SheenDark : palette.SheenLight, null, sheen);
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
        _garlandCordVisual = new DrawingVisual();

        var visuals = new List<Visual>(2 + MaxBulbSlots + MaxHoverSlots + MaxRippleSlots + MaxParticleSlots)
        {
            _staticCardsVisual,
            _garlandCordVisual,
        };

        for (int i = 0; i < MaxBulbSlots; i++)
        {
            var v = new DrawingVisual { Opacity = 0, Offset = ParkedOffset };
            _bulbs[i].Visual = v;
            visuals.Add(v);
        }

        for (int i = 0; i < MaxHoverSlots; i++)
        {
            var slot = new HoverSlot();
            _hoverSlots[i] = slot;
            visuals.Add(slot.Container);
        }

        for (int i = 0; i < MaxRippleSlots; i++)
        {
            var scale = new ScaleTransform(0.1, 0.1);
            var v = new DrawingVisual { Opacity = 0, Offset = ParkedOffset, Transform = scale };
            _ripples[i].Visual = v;
            _ripples[i].Scale = scale;
            visuals.Add(v);
        }

        for (int i = 0; i < MaxParticleSlots; i++)
        {
            var v = new DrawingVisual { Opacity = 0, Offset = ParkedOffset };
            _particles[i].Visual = v;
            visuals.Add(v);
        }

        _adorner = new FrostAdorner(root, visuals)
        {
            IsHitTestVisible = false,
            Focusable = false,
            Visibility = _active ? Visibility.Visible : Visibility.Collapsed,
        };
        layer.Add(_adorner);

        if (_palette is not null)
            PopulateStaticPoolVisuals();
    }

    void PopulateStaticPoolVisuals()
    {
        if (_palette is null)
            return;

        // Pre-draw concentric frost ripple visuals centered at (0, 0).
        for (int i = 0; i < MaxRippleSlots; i++)
        {
            if (_ripples[i].Visual is not { } v)
                continue;
            using var dc = v.RenderOpen();
            dc.DrawEllipse(null, _palette.RippleIcePen, new Point(0, 0), 42.0, 42.0);
            dc.DrawEllipse(null, _palette.RippleGoldPen, new Point(0, 0), 28.5, 28.5);
        }

        // Pre-draw sparkle/snow speck particle visuals centered at (0, 0).
        for (int i = 0; i < MaxParticleSlots; i++)
        {
            if (_particles[i].Visual is not { } v)
                continue;
            using var dc = v.RenderOpen();
            bool gold = i % 3 == 0;
            bool star = i % 2 == 0;
            BitmapSource sprite = star
                ? (gold ? _palette.GoldStarSprite : _palette.IceStarSprite)
                : (gold ? _palette.GoldDotSprite : _palette.IceDotSprite);
            double half = star ? 4.8 : 3.2;
            dc.DrawImage(sprite, new Rect(-half, -half, half * 2.0, half * 2.0));
        }

        // Pre-draw fairy-light bulb visuals centered at (0, 0).
        for (int i = 0; i < MaxBulbSlots; i++)
        {
            if (_bulbs[i].Visual is not { } v)
                continue;
            int colorIdx = i % _palette.BulbHaloSprites.Length;
            using var dc = v.RenderOpen();
            dc.DrawImage(_palette.BulbHaloSprites[colorIdx], new Rect(-8.5, -7.2, 17.0, 14.4));
            dc.DrawEllipse(_palette.BulbCoreBrushes[colorIdx], null, new Point(0, 0), 2.1, 2.5);
            dc.DrawEllipse(Brushes.White, null, new Point(-0.5, -0.8), 0.7, 0.8);
        }
    }

    void RemoveAdorner()
    {
        if (_adorner is not null && _adornerLayer is not null)
            _adornerLayer.Remove(_adorner);

        _adorner = null;
        _adornerLayer = null;
        _adornedRoot = null;
        _staticCardsVisual = null;
        _garlandCordVisual = null;
    }

    /// <summary>Advances all retained hover, fairy-light, ripple, and particle visuals by <paramref name="dtSeconds"/>.</summary>
    internal void StepFrame(double dtSeconds)
    {
        if (!_active || _reduceMotion)
            return;

        double dt = Math.Clamp(dtSeconds, 0.001, 0.05);
        _elapsed += dt;
        bool anyActive = false;

        // 1. Retained hover slots: animate ONLY Opacity & Sheen Offset (ZERO RenderOpen!).
        for (int i = 0; i < MaxHoverSlots; i++)
        {
            var slot = _hoverSlots[i];
            if (slot is null || slot.Target is null)
                continue;

            if (!slot.Target.IsVisible || !slot.Target.IsLoaded)
            {
                slot.Target = null;
                slot.Opacity = 0;
                slot.Container.Opacity = 0;
                slot.Container.Offset = ParkedOffset;
                continue;
            }

            if (slot.Entering)
            {
                if (slot.Opacity < 1.0)
                {
                    slot.Opacity = Math.Min(1.0, slot.Opacity + dt * 9.0);
                    slot.Container.Opacity = slot.Opacity;
                    anyActive = true;
                }
                if (slot.SheenProgress < 1.0)
                {
                    slot.SheenProgress = Math.Min(1.0, slot.SheenProgress + dt * 2.5);
                    double bandW = Math.Max(22.0, slot.Width * 0.32);
                    double sx = -bandW + slot.SheenProgress * (slot.Width + bandW * 2.0);
                    slot.SheenVisual.Offset = new Vector(sx, 0);
                    if (slot.SheenProgress >= 1.0)
                        slot.SheenVisual.Opacity = 0.0;
                    else
                        anyActive = true;
                }
            }
            else
            {
                slot.Opacity = Math.Max(0.0, slot.Opacity - dt * 6.5);
                slot.Container.Opacity = slot.Opacity;
                if (slot.Opacity <= 0.01)
                {
                    slot.Target = null;
                    slot.Container.Offset = ParkedOffset;
                }
                else
                {
                    anyActive = true;
                }
            }
        }

        // 2. Smooth VSync fairy-light twinkle & damped pendulum sway (Opacity/Offset only).
        if (UpdateBulbVisuals(_elapsed, dt, applyPhysics: true))
            anyActive = true;

        // 3. Retained click ripples (ScaleTransform + Opacity only).
        for (int i = 0; i < MaxRippleSlots; i++)
        {
            ref var r = ref _ripples[i];
            if (!r.Active)
                continue;
            r.Age += dt;
            if (r.Age >= r.Duration)
            {
                r.Active = false;
                if (r.Visual is { } v)
                {
                    v.Opacity = 0;
                    v.Offset = ParkedOffset;
                }
            }
            else
            {
                double t = r.Age / r.Duration;
                double ease = 1.0 - Math.Pow(1.0 - t, 3.0);
                double s = 0.1 + 0.9 * ease;
                if (r.Scale is { } sc)
                {
                    sc.ScaleX = s;
                    sc.ScaleY = s;
                }
                if (r.Visual is { } v)
                    v.Opacity = (1.0 - t) * (1.0 - t) * 0.9;
                anyActive = true;
            }
        }

        // 4. Retained fluff/sparkle particles (Offset + Opacity only).
        for (int i = 0; i < MaxParticleSlots; i++)
        {
            ref var p = ref _particles[i];
            if (!p.Active)
                continue;
            p.Age += dt;
            if (p.Age >= p.Life)
            {
                p.Active = false;
                if (p.Visual is { } v)
                {
                    v.Opacity = 0;
                    v.Offset = ParkedOffset;
                }
            }
            else
            {
                p.Vy += 68.0 * dt;
                p.Vx *= Math.Max(0.0, 1.0 - dt * 2.2);
                p.X += p.Vx * dt;
                p.Y += p.Vy * dt;
                if (p.Visual is { } v)
                {
                    v.Offset = new Vector(p.X, p.Y);
                    v.Opacity = (1.0 - p.Age / p.Life) * 0.85;
                }
                anyActive = true;
            }
        }

        HasActiveInteraction = anyActive;
    }

    bool UpdateBulbVisuals(double time, double dt, bool applyPhysics)
    {
        if (!_hasStripRect || _activeBulbCount == 0)
            return false;

        bool anyPhysics = false;
        for (int i = 0; i < _activeBulbCount; i++)
        {
            ref var b = ref _bulbs[i];
            bool moved = false;

            if (applyPhysics && (Math.Abs(b.SwayX) > 0.03 || Math.Abs(b.SwayVel) > 0.06 || b.GlowBoost > 0.02))
            {
                double accel = -b.SwayX * 42.0 - b.SwayVel * 5.0;
                b.SwayVel += accel * dt;
                b.SwayX = Math.Clamp(b.SwayX + b.SwayVel * dt, -9.0, 9.0);
                b.GlowBoost = Math.Max(0.0, b.GlowBoost - dt * 1.6);
                moved = true;
                anyPhysics = true;
            }
            else if (applyPhysics)
            {
                b.SwayX = 0;
                b.SwayVel = 0;
                b.GlowBoost = 0;
            }

            if (b.Visual is not { } v)
                continue;

            if (moved)
            {
                double nextX = b.BaseX + b.SwayX;
                double nextY = b.BaseY + Math.Abs(b.SwayX) * 0.14;
                if (Math.Abs(nextX - b.LastX) > 0.15 || Math.Abs(nextY - b.LastY) > 0.15)
                {
                    b.LastX = nextX;
                    b.LastY = nextY;
                    v.Offset = new Vector(nextX, nextY);
                }
            }

            double phase = SnowBulbPhases[i % SnowBulbPhases.Length] + i * 0.37;
            double chase = _reduceMotion
                ? 0.78
                : 0.45 + 0.32 * Math.Sin(time * 2.15 - i * 0.65) + 0.22 * Math.Sin(time * (1.45 + (i % 3) * 0.28) + phase);
            double nextOpacity = Math.Clamp(chase + b.GlowBoost * 0.5, 0.25, 1.0);
            if (Math.Abs(nextOpacity - b.LastOpacity) > 0.03)
            {
                b.LastOpacity = nextOpacity;
                v.Opacity = nextOpacity;
            }
        }
        return anyPhysics;
    }

    Panel? FindTabHostPanel()
    {
        if (_window?.FindName("StatusStrip") is FrameworkElement strip &&
            strip.Parent is DockPanel dock)
        {
            foreach (UIElement child in dock.Children)
            {
                if (child is Grid g && g.Children.Count > 3 && !ReferenceEquals(g, _window.Content))
                    return g;
            }
        }
        return null;
    }

    FrameworkElement? GetActiveTabView()
    {
        if (_tabHostPanel is null)
            return null;
        for (int i = 0; i < _tabHostPanel.Children.Count; i++)
        {
            if (_tabHostPanel.Children[i] is FrameworkElement fe && fe.Visibility == Visibility.Visible)
                return fe;
        }
        return null;
    }

    void ApplyActiveTabCards(bool forceRediscover)
    {
        if (_adornedRoot is null || _window is null || !_window.IsVisible)
            return;

        if (!_chromeDiscovered)
        {
            _chromeDiscovered = true;
            _chromeCards.Clear();
            TryAddChromeCard(_branchChip, isCompact: true, isSidebarCard: false);
            TryAddChromeCard(_modeSwitch, isCompact: true, isSidebarCard: true);
        }

        var tabView = GetActiveTabView();
        if (tabView is not null)
        {
            if (forceRediscover || !_tabCardsCache.TryGetValue(tabView, out var cached) || cached.Count == 0)
            {
                cached = [];
                var seenRects = new List<Rect>(MaxCardsPerTab);
                WalkTabForCards(tabView, tabView.ActualWidth, tabView.ActualHeight, cached, seenRects);
                if (cached.Count > 0 || tabView.IsLoaded)
                {
                    _tabCardsCache[tabView] = cached;
                }
                else
                {
                    void OnTabLoaded(object s, RoutedEventArgs e)
                    {
                        tabView.Loaded -= OnTabLoaded;
                        if (_active && ReferenceEquals(GetActiveTabView(), tabView))
                            ApplyActiveTabCards(forceRediscover: true);
                    }
                    tabView.Loaded += OnTabLoaded;
                }
            }

            ReplaceActiveCards(cached);
        }
        else
        {
            ReplaceActiveCards([]);
        }

        RedrawStaticCards();
        RebuildGarlandLayout();
    }

    void TryAddChromeCard(Border? border, bool isCompact, bool isSidebarCard)
    {
        if (border is null || _adornedRoot is null)
            return;
        double seed = ComputeSeed(border);
        _chromeCards.Add(new SnowCard(border, border.CornerRadius, seed, isSidebarCard, isCompact, [], []));
    }

    void WalkTabForCards(
        DependencyObject node, double tabW, double tabH, List<SnowCard> output, List<Rect> seenRects)
    {
        if (output.Count >= MaxCardsPerTab || _adornedRoot is null)
            return;

        if (node is UIElement ui && !ui.IsVisible)
            return;

        if (node is Border border && border.TemplatedParent is GroupBox &&
            border.ActualWidth >= 100 && border.ActualHeight >= 28 &&
            TryGetBounds(border, _adornedRoot, out var rect) &&
            !OverlapsTopEdge(rect, seenRects))
        {
            var (hosts, scrollers) = CollectAncestorScrollers(border);
            output.Add(new SnowCard(border, border.CornerRadius, ComputeSeed(border), isSidebarCard: false, isCompact: false, hosts, scrollers));
            seenRects.Add(rect);
            return;
        }

        if (node is Border cardBorder &&
            cardBorder.CornerRadius.TopLeft >= 4 && cardBorder.CornerRadius.TopRight >= 4 &&
            cardBorder.BorderThickness.Top >= 0.8 &&
            cardBorder.ActualWidth >= 140 && cardBorder.ActualHeight >= 40 &&
            !(tabW > 0 && cardBorder.ActualWidth > tabW * 0.94 && tabH > 0 && cardBorder.ActualHeight > tabH * 0.88) &&
            cardBorder.TemplatedParent is null &&
            TryGetBounds(cardBorder, _adornedRoot, out var cRect) &&
            !OverlapsTopEdge(cRect, seenRects))
        {
            var (hosts, scrollers) = CollectAncestorScrollers(cardBorder);
            output.Add(new SnowCard(cardBorder, cardBorder.CornerRadius, ComputeSeed(cardBorder), isSidebarCard: false, isCompact: false, hosts, scrollers));
            seenRects.Add(cRect);
            return;
        }

        // Never descend into heavy row/item lists or input controls!
        if (node is ListBox or ListView or DataGrid or ItemsControl or ButtonBase or TextBox or PasswordBox or ComboBox or ScrollBar or Slider or ProgressBar or MenuItem or ToolTip)
            return;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            WalkTabForCards(VisualTreeHelper.GetChild(node, i), tabW, tabH, output, seenRects);
            if (output.Count >= MaxCardsPerTab)
                return;
        }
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

    (List<FrameworkElement> Hosts, List<ScrollViewer> Scrollers) CollectAncestorScrollers(FrameworkElement element)
    {
        List<FrameworkElement>? hosts = null;
        List<ScrollViewer>? scrollers = null;
        DependencyObject? current = VisualTreeHelper.GetParent(element);
        while (current is not null && current != _adornedRoot)
        {
            if (current is ScrollViewer sv)
            {
                hosts ??= [];
                scrollers ??= [];
                hosts.Add(sv.Template?.FindName("PART_ScrollContentPresenter", sv) as FrameworkElement ?? sv);
                scrollers.Add(sv);
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return (hosts ?? [], scrollers ?? []);
    }

    static double ComputeSeed(FrameworkElement el)
    {
        int hash = 17;
        hash = hash * 31 + (!string.IsNullOrEmpty(el.Name)
            ? el.Name.GetHashCode(StringComparison.Ordinal)
            : el.GetType().Name.GetHashCode(StringComparison.Ordinal));
        hash = hash * 31 + (int)Math.Round(el.ActualWidth / 16.0);
        return (Math.Abs(hash) % 997) / 997.0;
    }

    static bool TryGetBounds(FrameworkElement element, Visual ancestor, out Rect rect)
    {
        rect = default;
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;
        if (PresentationSource.FromVisual(element) is null)
            return false;

        try
        {
            if (!ancestor.IsAncestorOf(element) && !ReferenceEquals(ancestor, element))
                return false;
            rect = element.TransformToAncestor(ancestor)
                .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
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

        for (int i = 0; i < _activeCards.Count; i++)
        {
            var card = _activeCards[i];
            if (!card.Element.IsVisible || PresentationSource.FromVisual(card.Element) is null ||
                !TryGetBounds(card.Element, _adornedRoot, out var rect) ||
                rect.Width < 20 || rect.Height < 16)
            {
                card.HasCachedRect = false;
                continue;
            }

            card.CachedRect = rect;
            card.HasCachedRect = true;

            var clipRect = rootBounds;
            bool clippedOut = false;
            for (int s = 0; s < card.ClipHosts.Count; s++)
            {
                if (!TryGetBounds(card.ClipHosts[s], _adornedRoot, out var scrollerRect))
                    continue;
                clipRect.Intersect(scrollerRect);
                if (clipRect.IsEmpty || clipRect.Width <= 0 || clipRect.Height <= 0)
                {
                    clippedOut = true;
                    break;
                }
            }
            if (clippedOut)
                continue;

            var capBounds = new Rect(rect.X, rect.Y - 8, rect.Width, 16);
            if (!clipRect.IntersectsWith(capBounds))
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
            dc.DrawGeometry(useDarkBackdrop ? palette.IcicleFillDark : palette.IcicleFillLight,
                useDarkBackdrop ? palette.IciclePenDark : palette.IciclePenLight, card.IciclesGeometry);

        double gx = w * (0.28 + (card.Seed * 0.44));
        double gy = -capHeight * 0.52;
        dc.DrawImage(palette.IceStarSprite, new Rect(gx - 3.6, gy - 3.6, 7.2, 7.2));

        dc.Pop();
    }

    void RebuildGarlandLayout()
    {
        if (_garlandCordVisual is null || _adornedRoot is null || _palette is null || _statusStrip is null)
            return;

        if (!_statusStrip.IsVisible || !TryGetBounds(_statusStrip, _adornedRoot, out var rect) || rect.Width < 40)
        {
            _hasStripRect = false;
            _activeBulbCount = 0;
            _cachedGarlandWidth = -1;
            ClearVisual(_garlandCordVisual);
            for (int i = 0; i < MaxBulbSlots; i++)
            {
                _bulbs[i].SwayX = 0;
                _bulbs[i].SwayVel = 0;
                _bulbs[i].GlowBoost = 0;
                _bulbs[i].LastOpacity = 0;
                if (_bulbs[i].Visual is { } v)
                {
                    v.Opacity = 0;
                    v.Offset = ParkedOffset;
                }
            }
            return;
        }

        _cachedStripRect = rect;
        _hasStripRect = true;

        bool sizeChanged = Math.Abs(_cachedGarlandWidth - rect.Width) > 0.5 ||
                           Math.Abs(_cachedGarlandLeft - rect.Left) > 0.5 ||
                           Math.Abs(_cachedGarlandTop - rect.Top) > 0.5;
        if (!sizeChanged && _activeBulbCount > 0)
            return;

        _cachedGarlandWidth = rect.Width;
        _cachedGarlandLeft = rect.Left;
        _cachedGarlandTop = rect.Top;

        const double spacing = 54.0;
        int bulbCount = Math.Min(MaxBulbSlots, Math.Max(2, (int)(rect.Width / spacing)));
        double step = rect.Width / bulbCount;
        _activeBulbCount = bulbCount;

        using (var dc = _garlandCordVisual.RenderOpen())
        {
            dc.DrawLine(_palette.GarlandGlowPen, new Point(rect.Left, rect.Top + 0.8), new Point(rect.Right, rect.Top + 0.8));
            dc.DrawLine(_palette.GarlandWirePen, new Point(rect.Left, rect.Top + 0.5), new Point(rect.Right, rect.Top + 0.5));

            var wire = new StreamGeometry();
            using (var ctx = wire.Open())
            {
                ctx.BeginFigure(new Point(rect.Left, rect.Top + 1.0), false, false);
                for (int i = 0; i < bulbCount; i++)
                {
                    double x0 = rect.Left + i * step;
                    double x1 = x0 + step;
                    ctx.QuadraticBezierTo(new Point((x0 + x1) * 0.5, rect.Top + 5.6), new Point(x1, rect.Top + 1.0), true, true);
                }
            }
            wire.Freeze();
            dc.DrawGeometry(null, _palette.CordPen, wire);
        }

        for (int i = 0; i < MaxBulbSlots; i++)
        {
            ref var b = ref _bulbs[i];
            if (b.Visual is not { } v)
                continue;
            if (i < bulbCount)
            {
                b.BaseX = rect.Left + (i + 0.5) * step;
                b.BaseY = rect.Top + 3.8;
                b.LastX = b.BaseX;
                b.LastY = b.BaseY;
                v.Offset = new Vector(b.BaseX, b.BaseY);
                b.LastOpacity = 0.78;
                v.Opacity = 0.78;
            }
            else
            {
                b.LastOpacity = 0;
                v.Opacity = 0;
                v.Offset = ParkedOffset;
            }
        }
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
                byte a = (byte)Math.Round(peakAlpha * Math.Clamp(Math.Max(Math.Max(spikeX, spikeY), core), 0.0, 1.0));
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

    struct BulbSlot
    {
        public DrawingVisual? Visual;
        public double BaseX;
        public double BaseY;
        public double LastX;
        public double LastY;
        public double SwayX;
        public double SwayVel;
        public double GlowBoost;
        public double LastOpacity;
    }

    struct RippleSlot
    {
        public DrawingVisual? Visual;
        public ScaleTransform? Scale;
        public bool Active;
        public double Age;
        public double Duration;
    }

    struct ParticleSlot
    {
        public DrawingVisual? Visual;
        public bool Active;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Age;
        public double Life;
    }

    sealed class HoverSlot
    {
        public DrawingVisual Container { get; } = new() { Opacity = 0, Offset = ParkedOffset };
        public DrawingVisual FrameVisual { get; } = new();
        public ContainerVisual SheenClipHost { get; } = new();
        public DrawingVisual SheenVisual { get; } = new() { Opacity = 0 };
        public FrameworkElement? Target { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Entering { get; set; }
        public double Opacity { get; set; }
        public double SheenProgress { get; set; }

        public HoverSlot()
        {
            SheenClipHost.Children.Add(SheenVisual);
            Container.Children.Add(FrameVisual);
            Container.Children.Add(SheenClipHost);
        }
    }

    sealed class FrostAdorner : Adorner
    {
        readonly Visual[] _visuals;

        public FrostAdorner(UIElement adornedElement, List<Visual> visuals) : base(adornedElement)
        {
            _visuals = [.. visuals];
            for (int i = 0; i < _visuals.Length; i++)
                AddVisualChild(_visuals[i]);
        }

        protected override int VisualChildrenCount => _visuals.Length;
        protected override Visual GetVisualChild(int index) => _visuals[index];
        protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) => null!;
        protected override GeometryHitTestResult HitTestCore(GeometryHitTestParameters hitTestParameters) => null!;
    }

    sealed class SnowCard(
        FrameworkElement element,
        CornerRadius radius,
        double seed,
        bool isSidebarCard,
        bool isCompact,
        List<FrameworkElement> clipHosts,
        List<ScrollViewer> scrollViewers)
    {
        double _cachedWidth = -1;
        public FrameworkElement Element { get; } = element;
        public CornerRadius Radius { get; } = radius;
        public double Seed { get; } = seed;
        public bool IsSidebarCard { get; } = isSidebarCard;
        public bool IsCompact { get; } = isCompact;
        public List<FrameworkElement> ClipHosts { get; } = clipHosts;
        public List<ScrollViewer> ScrollViewers { get; } = scrollViewers;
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

        public Pen RippleIcePen { get; private init; } = new();
        public Pen RippleGoldPen { get; private init; } = new();
        public BitmapSource IceDotSprite { get; private init; } = null!;
        public BitmapSource GoldDotSprite { get; private init; } = null!;
        public BitmapSource IceStarSprite { get; private init; } = null!;
        public BitmapSource GoldStarSprite { get; private init; } = null!;

        public Pen GarlandGlowPen { get; private init; } = new();
        public Pen GarlandWirePen { get; private init; } = new();
        public Pen CordPen { get; private init; } = new();
        public BitmapSource[] BulbHaloSprites { get; private init; } = [];
        public Brush[] BulbCoreBrushes { get; private init; } = [];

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
            var bulbHalos = new BitmapSource[bulbColors.Length];
            var bulbCores = new Brush[bulbColors.Length];
            for (int c = 0; c < bulbColors.Length; c++)
            {
                bulbHalos[c] = BakeGlowSprite(20, bulbColors[c], isDark ? (byte)165 : (byte)135, 2.0);
                bulbCores[c] = Solid(242, bulbColors[c].R, bulbColors[c].G, bulbColors[c].B);
            }

            Color iceColor = isDark ? Color.FromRgb(226, 246, 255) : Color.FromRgb(98, 186, 232);
            Color goldColor = isDark ? Color.FromRgb(248, 212, 120) : Color.FromRgb(198, 140, 34);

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

                RippleIcePen = Line(isDark ? (byte)155 : (byte)135, isDark ? (byte)176 : (byte)64, isDark ? (byte)236 : (byte)162, isDark ? (byte)255 : (byte)204, 1.35),
                RippleGoldPen = Line(isDark ? (byte)130 : (byte)115, isDark ? (byte)238 : (byte)184, isDark ? (byte)196 : (byte)132, isDark ? (byte)96 : (byte)34, 1.0),
                IceDotSprite = BakeGlowSprite(12, iceColor, 225, 1.5),
                GoldDotSprite = BakeGlowSprite(12, goldColor, 225, 1.5),
                IceStarSprite = BakeStarSprite(16, iceColor, 235),
                GoldStarSprite = BakeStarSprite(16, goldColor, 230),

                GarlandGlowPen = Line(isDark ? (byte)58 : (byte)45, 148, 222, 242, 3.2),
                GarlandWirePen = Line(isDark ? (byte)165 : (byte)145, isDark ? (byte)204 : (byte)120, isDark ? (byte)236 : (byte)168, isDark ? (byte)246 : (byte)164, 1.0),
                CordPen = Line(isDark ? (byte)112 : (byte)98, isDark ? (byte)138 : (byte)66, isDark ? (byte)180 : (byte)106, isDark ? (byte)174 : (byte)96, 0.85),
                BulbHaloSprites = bulbHalos,
                BulbCoreBrushes = bulbCores,
            };
        }
    }
}
