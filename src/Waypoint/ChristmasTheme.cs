using System.Windows;
using System.Windows.Controls;

namespace Waypoint;

/// <summary>
/// Coordinates Waypoint's purely visual, toggleable Christmas overlay effects (window-wide snowfall,
/// frosted sidebar emblem, icy button hover glaze, snow-capped cards, and header fairy lights).
/// Never modifies <see cref="AppearanceSettings"/> or replaces <c>Shell.*</c> resources.
/// </summary>
public static class ChristmasTheme
{
    static MainWindow? _window;
    static Grid? _snowOverlayHost;
    static ChristmasSnowOverlay? _snowOverlay;
    static ChristmasLogoEffect? _logoEffect;
    static ChristmasFrostOverlay? _frostOverlay;
    static bool _isEnabled;
    static bool _subscribedToTheme;

    /// <summary>Whether the Christmas visual overlay is currently enabled.</summary>
    public static bool IsEnabled => _isEnabled;

    /// <summary>Raised whenever <see cref="IsEnabled"/> changes.</summary>
    public static event EventHandler<bool>? EnabledChanged;

    /// <summary>
    /// Attaches the Christmas overlay layers to <paramref name="window"/> without altering existing
    /// control templates, layout, input handling, or theme resources.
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

    /// <summary>Toggles the Christmas visual overlay on or off and returns the new state.</summary>
    public static bool Toggle()
    {
        SetEnabled(!_isEnabled);
        return _isEnabled;
    }

    /// <summary>Enables or disables the Christmas visual overlay with zero idle overhead when disabled.</summary>
    public static void SetEnabled(bool enabled)
    {
        if (_isEnabled == enabled)
            return;

        _isEnabled = enabled;

        RunOnUi(() =>
        {
            if (enabled)
            {
                RefreshPaletteCore();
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

    static void OnThemeChanged() => RefreshPalette();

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
