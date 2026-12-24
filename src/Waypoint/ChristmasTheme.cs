using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Waypoint;

/// <summary>
/// Coordinates Waypoint's toggleable Christmas theme: swaps in <see cref="ChristmasPalette"/> via
/// <see cref="Theme.Apply"/> (restoring the user's exact saved theme when turned off), applies GPU
/// <see cref="BitmapCache"/> on the static sidebar and sections host while active (with ClearType enabled
/// and DPI/zoom scaling), drives ONE unified VSync-locked 60 FPS heartbeat for all retained overlays,
/// and forwards coalesced passive pointer events without swallowing any input.
/// </summary>
public static class ChristmasTheme
{
    const double MinMoveIntervalSec = 0.012; // ~83 Hz cap so 1000 Hz gaming mice don't spam overlays
    const double MinMoveDistanceSq = 16.0;   // 4 px deadzone when moving inside throttle window

    static readonly Stopwatch PointerClock = Stopwatch.StartNew();

    static MainWindow? _window;
    static Grid? _snowOverlayHost;
    static UIElement? _sidebarCacheTarget;
    static UIElement? _sectionsCacheTarget;
    static ChristmasSnowOverlay? _snowOverlay;
    static ChristmasLogoEffect? _logoEffect;
    static ChristmasFrostOverlay? _frostOverlay;
    static MouseEventHandler? _mouseMoveHandler;
    static MouseButtonEventHandler? _mouseDownHandler;
    static MouseEventHandler? _mouseLeaveHandler;
    static Point _lastPointerPos;
    static double _lastPointerTime;
    static double _lastForwardTime;
    static Point _lastForwardPos;
    static bool _hasLastPointer;
    static bool _isEnabled;
    static bool _subscribedToTheme;
    static bool _applyingTheme;
    static bool _renderingHooked;
    static TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    static double _lastFrameSec;
    static double _highRateUntilSec;
    static int _idleFrameSkip;

    /// <summary>Whether the Christmas theme is currently enabled.</summary>
    public static bool IsEnabled => _isEnabled;

    /// <summary>Whether overlays should actually run (enabled and not overridden by Windows High Contrast).</summary>
    static bool OverlaysActive => _isEnabled && !SystemParameters.HighContrast;

    /// <summary>Raised whenever <see cref="IsEnabled"/> changes.</summary>
    public static event EventHandler<bool>? EnabledChanged;

    /// <summary>
    /// Attaches the Christmas overlay layers and passive pointer listeners to <paramref name="window"/>
    /// without altering existing control templates, layout, or input handling.
    /// </summary>
    public static void Attach(MainWindow window, Grid snowOverlayHost, Grid logoHost)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(snowOverlayHost);
        ArgumentNullException.ThrowIfNull(logoHost);

        if (_window is not null)
            Detach(_window);

        _window = window;
        _snowOverlayHost = snowOverlayHost;
        FindCacheTargets(window);

        var snow = new ChristmasSnowOverlay
        {
            IsHitTestVisible = false,
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        snowOverlayHost.Children.Add(snow);
        _snowOverlay = snow;

        var logo = new ChristmasLogoEffect();
        logo.Attach(logoHost);
        _logoEffect = logo;

        var frost = new ChristmasFrostOverlay();
        frost.Attach(window);
        _frostOverlay = frost;

        _mouseMoveHandler = OnPreviewMouseMove;
        _mouseDownHandler = OnPreviewMouseLeftButtonDown;
        _mouseLeaveHandler = OnMouseLeave;
        window.AddHandler(UIElement.PreviewMouseMoveEvent, _mouseMoveHandler, handledEventsToo: true);
        window.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, _mouseDownHandler, handledEventsToo: true);
        window.AddHandler(UIElement.MouseLeaveEvent, _mouseLeaveHandler, handledEventsToo: true);

        if (!_subscribedToTheme)
        {
            Theme.Changed += OnThemeChanged;
            _subscribedToTheme = true;
        }

        window.Closed += OnWindowClosed;
        window.DpiChanged += OnWindowDpiChanged;
        window.Loaded += OnWindowLoaded;

        bool active = OverlaysActive;
        ApplyContentCache(active);
        if (active)
            RefreshPaletteCore();
        SetActiveCore(active);
        UpdateRenderingLoop();
    }

    /// <summary>Detaches all Christmas overlays from <paramref name="window"/> and releases event hooks.</summary>
    public static void Detach(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (_window is not null && !ReferenceEquals(_window, window))
            return;

        UnhookRenderingLoop();

        window.Closed -= OnWindowClosed;
        window.DpiChanged -= OnWindowDpiChanged;
        window.Loaded -= OnWindowLoaded;
        ApplyContentCache(false);

        if (_mouseMoveHandler is not null)
            window.RemoveHandler(UIElement.PreviewMouseMoveEvent, _mouseMoveHandler);
        if (_mouseDownHandler is not null)
            window.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, _mouseDownHandler);
        if (_mouseLeaveHandler is not null)
            window.RemoveHandler(UIElement.MouseLeaveEvent, _mouseLeaveHandler);

        _mouseMoveHandler = null;
        _mouseDownHandler = null;
        _mouseLeaveHandler = null;
        _hasLastPointer = false;

        if (_subscribedToTheme)
        {
            Theme.Changed -= OnThemeChanged;
            _subscribedToTheme = false;
        }

        SetActiveCore(false);

        _frostOverlay?.Detach();
        _frostOverlay = null;

        _logoEffect?.Detach();
        _logoEffect = null;

        if (_snowOverlay is not null && _snowOverlayHost is not null)
            _snowOverlayHost.Children.Remove(_snowOverlay);
        _snowOverlay = null;

        _sidebarCacheTarget = null;
        _sectionsCacheTarget = null;
        _snowOverlayHost = null;
        _window = null;
    }

    /// <summary>Toggles the Christmas theme on or off and returns the new state.</summary>
    public static bool Toggle()
    {
        SetEnabled(!_isEnabled);
        return _isEnabled;
    }

    /// <summary>Enables or disables the Christmas theme, swapping the full holiday palette and overlays cleanly.</summary>
    public static void SetEnabled(bool enabled)
    {
        if (_isEnabled == enabled)
            return;

        _isEnabled = enabled;
        _hasLastPointer = false;

        RunOnUi(() =>
        {
            if (!_applyingTheme)
            {
                _applyingTheme = true;
                try
                {
                    Theme.Apply(Theme.Current);
                }
                finally
                {
                    _applyingTheme = false;
                }
            }

            bool active = OverlaysActive;
            if (active)
            {
                ApplyContentCache(true);
                // SetActiveCore refreshes palettes lazily/idempotently once — avoids double sprite baking!
                SetActiveCore(true);
            }
            else
            {
                SetActiveCore(false);
                ApplyContentCache(false);
            }

            UpdateRenderingLoop();
        });

        EnabledChanged?.Invoke(null, _isEnabled);
    }

    /// <summary>Refreshes cached overlay palettes to match the current light/dark mode, zoom, High Contrast, and scheme.</summary>
    public static void RefreshPalette()
    {
        RunOnUi(SyncOverlayStateAndPalette);
    }

    static void SyncOverlayStateAndPalette()
    {
        bool active = OverlaysActive;
        if (!active)
        {
            SetActiveCore(false);
            ApplyContentCache(false);
            UpdateRenderingLoop();
            return;
        }

        ApplyContentCache(true);
        SetActiveCore(true);
        RefreshPaletteCore();
        UpdateRenderingLoop();
    }

    static void UpdateRenderingLoop()
    {
        bool shouldRun = OverlaysActive &&
                         _window is { IsLoaded: true } &&
                         !Theme.Current.ReduceMotion &&
                         SystemParameters.ClientAreaAnimation;

        if (shouldRun && !_renderingHooked)
        {
            _lastRenderingTime = TimeSpan.MinValue;
            _lastFrameSec = PointerClock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnRendering;
            _renderingHooked = true;
        }
        else if (!shouldRun && _renderingHooked)
        {
            UnhookRenderingLoop();
        }
    }

    static void UnhookRenderingLoop()
    {
        if (!_renderingHooked)
            return;
        CompositionTarget.Rendering -= OnRendering;
        _renderingHooked = false;
        _lastRenderingTime = TimeSpan.MinValue;
    }

    static void OnRendering(object? sender, EventArgs e)
    {
        if (!OverlaysActive || _window is null || !_window.IsVisible || _window.WindowState == WindowState.Minimized)
            return;

        // Guard against duplicate CompositionTarget.Rendering notifications for the same frame.
        if (e is RenderingEventArgs rea)
        {
            if (rea.RenderingTime == _lastRenderingTime)
                return;
            _lastRenderingTime = rea.RenderingTime;
        }

        double now = PointerClock.Elapsed.TotalSeconds;
        // Adaptive VSync: locked 60 FPS while active/interacting, exact VSync-locked 30 FPS at idle (zero jitter!).
        bool highRate = now < _highRateUntilSec || _frostOverlay?.HasActiveInteraction == true;
        if (!highRate)
        {
            _idleFrameSkip ^= 1;
            if (_idleFrameSkip == 1)
                return;
        }
        else
        {
            _idleFrameSkip = 0;
        }

        double dt = Math.Clamp(now - _lastFrameSec, 0.001, 0.05);
        _lastFrameSec = now;

        _snowOverlay?.StepFrame(dt);
        _frostOverlay?.StepFrame(dt);
        _logoEffect?.StepFrame(dt);
    }

    static void OnThemeChanged()
    {
        if (_applyingTheme)
            return;
        RefreshPalette();
    }

    static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (OverlaysActive)
            ApplyContentCache(true);
        UpdateRenderingLoop();
    }

    static void OnWindowDpiChanged(object sender, DpiChangedEventArgs e)
    {
        if (OverlaysActive)
            ApplyContentCache(true);
    }

    static void FindCacheTargets(MainWindow window)
    {
        _sidebarCacheTarget = null;
        _sectionsCacheTarget = null;

        if (window.FindName("WindowLayout") is not Grid layout)
            return;

        foreach (UIElement child in layout.Children)
        {
            if (_sidebarCacheTarget is null && child is Border && Grid.GetColumn(child) == 0)
            {
                // Cache Sections ListBox below LogoHost so LogoHost's 5s glare sweep never busts the sidebar cache!
                _sidebarCacheTarget = window.FindName("Sections") as UIElement ?? child;
            }
            else if (_sectionsCacheTarget is null && child is DockPanel dock && Grid.GetColumn(child) == 1)
            {
                foreach (UIElement dockChild in dock.Children)
                {
                    if (dockChild is Grid sections && sections.Children.Count > 5)
                    {
                        _sectionsCacheTarget = sections;
                        break;
                    }
                }
            }
        }
    }

    static void ApplyContentCache(bool enabled)
    {
        if (!enabled || _window is null)
        {
            if (_sidebarCacheTarget is not null)
                _sidebarCacheTarget.CacheMode = null;
            if (_sectionsCacheTarget is not null)
                _sectionsCacheTarget.CacheMode = null;
            return;
        }

        if (_sidebarCacheTarget is null || _sectionsCacheTarget is null)
            FindCacheTargets(_window);

        var dpi = VisualTreeHelper.GetDpi(_window);
        double scale = Math.Max(1.0, Math.Max(dpi.DpiScaleX, dpi.DpiScaleY) * Theme.Zoom);

        static void UpdateCache(UIElement? target, double renderScale)
        {
            if (target is null)
                return;
            if (target.CacheMode is BitmapCache existing)
            {
                if (Math.Abs(existing.RenderAtScale - renderScale) > 0.01)
                    existing.RenderAtScale = renderScale;
                if (!existing.EnableClearType)
                    existing.EnableClearType = true;
                if (!existing.SnapsToDevicePixels)
                    existing.SnapsToDevicePixels = true;
            }
            else
            {
                target.CacheMode = new BitmapCache(renderScale)
                {
                    EnableClearType = true,
                    SnapsToDevicePixels = true,
                };
            }
        }

        UpdateCache(_sidebarCacheTarget, scale);
        UpdateCache(_sectionsCacheTarget, scale);
    }

    static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!OverlaysActive || _snowOverlay is null || _window is null)
            return;

        double now = PointerClock.Elapsed.TotalSeconds;
        Point pos = e.GetPosition(_snowOverlay);

        // Coalesce high-frequency pointer events with zero allocations.
        if (_hasLastPointer && now - _lastForwardTime < MinMoveIntervalSec)
        {
            double fdx = pos.X - _lastForwardPos.X;
            double fdy = pos.Y - _lastForwardPos.Y;
            if (fdx * fdx + fdy * fdy < MinMoveDistanceSq)
                return;
        }

        Vector velocity = default;
        if (_hasLastPointer)
        {
            double dt = now - _lastPointerTime;
            if (dt > 0.002 && dt < 0.25)
            {
                double vx = Math.Clamp((pos.X - _lastPointerPos.X) / dt, -2400.0, 2400.0);
                double vy = Math.Clamp((pos.Y - _lastPointerPos.Y) / dt, -2400.0, 2400.0);
                velocity = new Vector(vx, vy);
            }
        }

        _lastPointerPos = pos;
        _lastPointerTime = now;
        _lastForwardPos = pos;
        _lastForwardTime = now;
        _highRateUntilSec = now + 0.75;
        _hasLastPointer = true;

        _snowOverlay.NotifyPointerMove(pos, velocity);
        _frostOverlay?.NotifyPointerMove(pos, velocity, e.OriginalSource as DependencyObject);
    }

    static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!OverlaysActive || _snowOverlay is null)
            return;

        _highRateUntilSec = PointerClock.Elapsed.TotalSeconds + 0.75;
        Point pos = e.GetPosition(_snowOverlay);
        _snowOverlay.NotifyClick(pos);
        _frostOverlay?.NotifyClick(pos);
    }

    static void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (!OverlaysActive || !ReferenceEquals(e.OriginalSource, _window))
            return;

        _hasLastPointer = false;
        _snowOverlay?.NotifyPointerLeave();
        _frostOverlay?.NotifyPointerLeave();
    }

    static void OnWindowClosed(object? sender, EventArgs e)
    {
        if (sender is MainWindow window)
            Detach(window);
    }

    static void RefreshPaletteCore()
    {
        _snowOverlay?.RefreshPalette();
        _logoEffect?.RefreshPalette();
        _frostOverlay?.RefreshPalette();
    }

    static void SetActiveCore(bool active)
    {
        _snowOverlay?.SetActive(active);
        _logoEffect?.SetActive(active);
        _frostOverlay?.SetActive(active);
    }

    static void RunOnUi(Action action)
    {
        var window = _window;
        if (window is null || window.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        window.Dispatcher.BeginInvoke(action);
    }
}
