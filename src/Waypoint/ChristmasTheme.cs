using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Waypoint;

/// <summary>
/// Coordinates Waypoint's toggleable Christmas theme: swaps in <see cref="ChristmasPalette"/> via
/// <see cref="Theme.Apply"/> (restoring the user's exact saved theme when turned off), drives snowfall,
/// frosted sidebar emblem, icy button hover glaze, snow-capped cards, and header fairy lights, and
/// forwards throttled passive pointer events for interactive winter physics without swallowing any input.
/// </summary>
public static class ChristmasTheme
{
    const double MinMoveIntervalSec = 0.012; // ~83 Hz cap so 1000 Hz gaming mice don't spam overlays
    const double MinMoveDistanceSq = 16.0;   // 4 px deadzone when moving inside throttle window

    static readonly Stopwatch PointerClock = Stopwatch.StartNew();

    static MainWindow? _window;
    static Grid? _snowOverlayHost;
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

    /// <summary>Whether the Christmas theme is currently enabled.</summary>
    public static bool IsEnabled => _isEnabled;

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

        if (_isEnabled)
        {
            RefreshPaletteCore();
            SetActiveCore(true);
        }
        else
        {
            SetActiveCore(false);
        }
    }

    /// <summary>Detaches all Christmas overlays from <paramref name="window"/> and releases event hooks.</summary>
    public static void Detach(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (_window is not null && !ReferenceEquals(_window, window))
            return;

        window.Closed -= OnWindowClosed;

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

            if (enabled)
            {
                // SetActiveCore refreshes palettes lazily/idempotently once — avoids double sprite baking!
                SetActiveCore(true);
            }
            else
            {
                SetActiveCore(false);
            }
        });

        EnabledChanged?.Invoke(null, _isEnabled);
    }

    /// <summary>Refreshes cached overlay palettes to match the current light/dark mode and colour scheme.</summary>
    public static void RefreshPalette()
    {
        RunOnUi(RefreshPaletteCore);
    }

    static void OnThemeChanged()
    {
        if (_applyingTheme)
            return;
        RefreshPalette();
    }

    static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isEnabled || _snowOverlay is null || _window is null)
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
        _hasLastPointer = true;

        _snowOverlay.NotifyPointerMove(pos, velocity);
        _frostOverlay?.NotifyPointerMove(pos, velocity, e.OriginalSource as DependencyObject);
    }

    static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isEnabled || _snowOverlay is null)
            return;

        Point pos = e.GetPosition(_snowOverlay);
        _snowOverlay.NotifyClick(pos);
        _frostOverlay?.NotifyClick(pos);
    }

    static void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isEnabled || !ReferenceEquals(e.OriginalSource, _window))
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
