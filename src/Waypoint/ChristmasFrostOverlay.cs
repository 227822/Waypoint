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
/// icy frost glaze/sheen/icicles on hovered buttons, puffy snow caps on visible cards properly clipped to
/// ancestor <see cref="ScrollViewer"/> viewports, and a subtle frosted fairy-light trim along <c>StatusStrip</c>.
/// </summary>
public sealed class ChristmasFrostOverlay
{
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
    readonly DispatcherTimer _discoveryTimer;
    readonly DispatcherTimer _deferredDiscoveryTimer;
    readonly Stopwatch _clock = Stopwatch.StartNew();

    bool _active;
    bool _renderingHooked;
    bool _dirtyCards = true;
    bool _reduceMotion;
    double _lastFrameTime;
    double _lastTwinkleRedraw;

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

    void StopActivity()
    {
        UnhookRendering();
        _discoveryTimer.Stop();
        _deferredDiscoveryTimer.Stop();
        _hovers.Clear();
        _cards.Clear();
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

        // Only keep the active target plus at most two fading items.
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
            Opacity = _reduceMotion ? 1.0 : 0.2,
            SheenProgress = _reduceMotion ? 0.38 : 0.0,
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
                {
                    _hovers.RemoveAt(i);
                }
                else
                {
                    _hovers[i].Entering = false;
                }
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
        {
            _adornerLayer.Remove(_adorner);
        }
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

        bool animatingHover = false;
        for (int i = _hovers.Count - 1; i >= 0; i--)
        {
            var h = _hovers[i];
            if (!h.Element.IsVisible || !h.Element.IsLoaded)
            {
                _hovers.RemoveAt(i);
                animatingHover = true;
                continue;
            }

            h.Age += dt;
            if (h.Entering)
            {
                if (h.Opacity < 1.0)
                {
                    h.Opacity = Math.Min(1.0, h.Opacity + dt * 7.5);
                    animatingHover = true;
                }
                if (h.SheenProgress < 1.0)
                {
                    h.SheenProgress = Math.Min(1.0, h.SheenProgress + dt * 1.75);
                    animatingHover = true;
                }
                // Keep shimmering softly on hovered buttons.
                if (h.SheenProgress >= 1.0 && now - _lastTwinkleRedraw >= 0.065)
                {
                    animatingHover = true;
                }
            }
            else
            {
                h.Opacity = Math.Max(0.0, h.Opacity - dt * 5.8);
                animatingHover = true;
                if (h.Opacity <= 0.01)
                    _hovers.RemoveAt(i);
            }
        }

        // Full 60 fps while hovering/animating; gentle ~15 Hz for fairy-light twinkle when idle.
        if (animatingHover || now - _lastTwinkleRedraw >= 0.065)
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

        // Curated chrome cards first.
        TryAddNamedCard(_statusStrip, seenRects, isStatusStrip: true, isCompact: false, isSidebarCard: false);
        TryAddNamedCard(_branchChip, seenRects, isStatusStrip: false, isCompact: true, isSidebarCard: false);
        TryAddNamedCard(_modeSwitch, seenRects, isStatusStrip: false, isCompact: true, isSidebarCard: true);

        if (_window.FindName("ExileUpdateBar") is Border exileBar)
            TryAddNamedCard(exileBar, seenRects, isStatusStrip: false, isCompact: false, isSidebarCard: false);
        if (_window.FindName("UpdateBar") is Border updateBar)
            TryAddNamedCard(updateBar, seenRects, isStatusStrip: false, isCompact: false, isSidebarCard: false);

        // Walk visible subtree for card-like Borders and GroupBox panels.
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

        // Skip descending into controls whose internal borders should never get snow caps.
        if (node is ButtonBase or TextBox or PasswordBox or ComboBox or ScrollBar or Slider or ProgressBar or MenuItem or ToolTip)
            return;

        if (_sectionsList is not null && ReferenceEquals(node, _sectionsList))
            return;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            WalkForCards(child, rootWidth, rootHeight, seenRects, maxCards);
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

        // Skip huge chrome containers (sidebar background, main header bar, full-window wrappers).
        if (h > rootHeight * 0.85 && w >= 180)
            return false;
        if (w > rootWidth * 0.92 && h > rootHeight * 0.8)
            return false;

        // Skip borders that live inside rows or headers.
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

        // Skip the top window header strip itself (y == 0).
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

        // 1. Snow caps on cards & subtle header fairy lights on StatusStrip.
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

            // Quick reject outside clip band (snow overhangs up to 8 px above top and 14 px below).
            var capBounds = new Rect(rect.Left - 5, rect.Top - 9, rect.Width + 10, 24);
            if (!capBounds.IntersectsWith(clipRect))
                continue;

            dc.PushClip(new RectangleGeometry(clipRect));
            if (card.IsStatusStrip)
                DrawHeaderGarlandAndLights(dc, rect, time);
            else
                DrawCardSnowCap(dc, card, rect, time);
            dc.Pop();
        }

        // 2. Icy button hover overlays.
        for (int i = 0; i < _hovers.Count; i++)
        {
            var hover = _hovers[i];
            if (hover.Opacity <= 0.01)
                continue;
            if (!TryGetBounds(hover.Element, _adornedRoot, out var rect))
                continue;

            // Clip hovered element cleanly to any ancestor ScrollViewer so scrolled buttons stay crisp.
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

        dc.PushTransform(new TranslateTransform(rect.Left, rect.Top));

        // Soft cool shadow directly beneath the snow drift so it rests organically on the box top.
        dc.PushTransform(new TranslateTransform(0, 1.8));
        dc.DrawGeometry(useDarkBackdrop ? _palette.SnowShadowDark : _palette.SnowShadowLight, null, card.SnowGeometry);
        dc.Pop();

        // Main puffy snow body + crisp rim outline (stronger blue-slate edge on light surfaces).
        Brush fill = useDarkBackdrop ? _palette.SnowFillDark : _palette.SnowFillLight;
        Pen? outline = useDarkBackdrop ? _palette.SnowOutlineDark : _palette.SnowOutlineLight;
        dc.DrawGeometry(fill, outline, card.SnowGeometry);

        // Bright upper crest specular stroke.
        if (card.CrestGeometry is not null)
            dc.DrawGeometry(null, _palette.SnowHighlightPen, card.CrestGeometry);

        // Tiny hanging corner icicles on non-compact cards (or 2 delicate micro icicles on BranchChip/ModeSwitch).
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

        // Subtle sparkling snow glints.
        int glintCount = card.IsCompact ? 1 : Math.Clamp((int)(w / 140.0), 1, 4);
        for (int g = 0; g < glintCount; g++)
        {
            double frac = (g + 0.35 + (card.Seed * 0.43 + g * 0.29) % 0.4) / glintCount;
            double gx = Math.Clamp(frac * w, 12, w - 12);
            double gy = -capHeight * (0.45 + 0.25 * Math.Sin(card.Seed * 19.0 + g * 2.1));
            double twinkle = _reduceMotion
                ? 0.55
                : 0.35 + 0.65 * Math.Pow(0.5 + 0.5 * Math.Sin(time * 2.1 + card.Seed * 17.0 + g * 2.6), 3.0);
            if (twinkle > 0.35)
                DrawStarGlint(dc, gx, gy, 1.8 + twinkle * 1.4, twinkle * (useDarkBackdrop ? 0.9 : 0.75), useDarkBackdrop);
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

        // Delicate frosted icy hairline along the very top of StatusStrip.
        dc.DrawLine(_palette.GarlandGlowPen, new Point(left, top + 0.8), new Point(left + width, top + 0.8));
        dc.DrawLine(_palette.GarlandWirePen, new Point(left, top + 0.5), new Point(left + width, top + 0.5));

        // Subtle periodic frost tufts along the hairline.
        double tuftSpacing = 62.0;
        for (double x = 28; x < width - 24; x += tuftSpacing)
        {
            dc.DrawEllipse(_palette.IsDark ? _palette.SnowFillDark : _palette.SnowFillLight,
                _palette.IsDark ? _palette.SnowOutlineDark : _palette.SnowOutlineLight,
                new Point(left + x, top + 0.6), 6.5, 2.2);
        }

        // Fairy lights on a gentle scalloped cord tucked softly beneath the header edge.
        double spacing = 54.0;
        int bulbCount = Math.Max(2, (int)(width / spacing));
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
            double bx = left + (i + 0.5) * step;
            double by = top + 3.8;
            int colorIdx = i % _palette.BulbHalos.Length;
            double phase = SnowBulbPhases[i % SnowBulbPhases.Length] + i * 0.37;
            double twinkle = _reduceMotion
                ? 0.78
                : 0.50 + 0.50 * Math.Sin(time * (1.35 + (i % 3) * 0.28) + phase);

            double haloOpacity = (0.28 + twinkle * 0.48) * (_palette.IsDark ? 1.0 : 0.72);
            double coreOpacity = 0.65 + twinkle * 0.35;

            dc.PushOpacity(haloOpacity);
            dc.DrawEllipse(_palette.BulbHalos[colorIdx], null, new Point(bx, by), 7.2, 6.2);
            dc.Pop();

            dc.PushOpacity(coreOpacity);
            dc.DrawEllipse(_palette.BulbCores[colorIdx], null, new Point(bx, by), 2.1, 2.5);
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

        // Soft outer icy halo.
        var outer = rect;
        outer.Inflate(1.2, 1.2);
        if (!hover.IsCloseButton)
            dc.DrawRoundedRectangle(null, darkSurface ? _palette.ButtonHaloDark : _palette.ButtonHaloLight, outer, r + 1, r + 1);

        // Subtle frosted glaze keeping button text razor sharp.
        var glazeRect = rect;
        glazeRect.Inflate(-0.5, -0.5);
        Brush glaze = hover.IsCloseButton
            ? _palette.ButtonGlazeClose
            : darkSurface ? _palette.ButtonGlazeDark : _palette.ButtonGlazeLight;
        dc.DrawRoundedRectangle(glaze, null, glazeRect, r, r);

        // Animated diagonal specular ice sheen sweep clipped to the button rounded rect.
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

        // Crisp crystalline border + inner white frost highlight.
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

        // Delicate frost notches on top-right & bottom-left corners.
        DrawCornerFrost(dc, rect, darkSurface);

        // Tiny opposite-corner star glints.
        double pulse = _reduceMotion ? 0.85 : 0.72 + 0.28 * Math.Sin(time * 3.4 + hover.Age * 2.0);
        double glintSize = hover.IsSmall ? 3.2 : 4.4;
        DrawStarGlint(dc, rect.Left + 2.0, rect.Top + 2.0, glintSize * pulse, 0.92, darkSurface);
        DrawStarGlint(dc, rect.Right - 2.0, rect.Bottom - 2.0, glintSize * 0.82 * pulse, 0.78, darkSurface);

        // Miniature hanging icicles on larger buttons (skip tiny caption/icon buttons to stay crisp).
        if (!hover.IsSmall && rect.Width >= 56 && rect.Height >= 24)
        {
            Brush icicleFill = darkSurface ? _palette.IcicleFillDark : _palette.IcicleFillLight;
            Pen iciclePen = darkSurface ? _palette.IciclePenDark : _palette.IciclePenLight;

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
                double ilen = i % 2 == 0 ? 5.8 : 4.0;
                double ihw = i % 2 == 0 ? 2.1 : 1.6;
                DrawIcicle(dc, ix, rect.Bottom - 0.5, ihw, ilen, icicleFill, iciclePen);
            }
        }

        dc.Pop();
    }

    void DrawCornerFrost(DrawingContext dc, Rect rect, bool darkSurface)
    {
        Pen p = darkSurface ? _palette.CornerNotchDark : _palette.CornerNotchLight;
        double len = Math.Min(6.0, Math.Min(rect.Width, rect.Height) * 0.24);
        if (len < 2.5)
            return;

        // Top-right corner crystalline angle.
        dc.DrawLine(p, new Point(rect.Right - len, rect.Top + 1.0), new Point(rect.Right - 1.0, rect.Top + len));
        // Bottom-left corner crystalline angle.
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

    void DrawStarGlint(DrawingContext dc, double x, double y, double radius, double opacity, bool darkSurface)
    {
        dc.PushOpacity(opacity);
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(radius, radius));
        dc.DrawGeometry(darkSurface ? _palette.GlintDark : _palette.GlintLight, null, StarGlintGeometry);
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

                // Right corner soft overhang rounding back across the top edge.
                ctx.QuadraticBezierTo(new Point(rightX + 0.8, -capHeight * 0.35), new Point(rightX, startY), true, true);
                ctx.QuadraticBezierTo(new Point(rightX - 1.5, bottomRightY + 1.4), new Point(width - corner, bottomRightY + 0.5), true, true);

                // Gently scalloped underside clinging across the box's top edge.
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

            // Delicate corner icicles along outer bottom overhangs.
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

            // Cozy refined holiday fairy lights: warm gold, berry red, evergreen mint, icy cyan.
            Color[] bulbColors =
            [
                Color.FromRgb(255, 208, 112),
                Color.FromRgb(240, 96, 118),
                Color.FromRgb(94, 214, 155),
                Color.FromRgb(132, 224, 255),
            ];
            var halos = new Brush[bulbColors.Length];
            var cores = new Brush[bulbColors.Length];
            for (int i = 0; i < bulbColors.Length; i++)
            {
                var c = bulbColors[i];
                halos[i] = Halo(Color.FromArgb(isDark ? (byte)175 : (byte)145, c.R, c.G, c.B));
                cores[i] = Solid(245, c.R, c.G, c.B);
            }

            return new FrostPalette
            {
                IsDark = isDark,
                SidebarIsDark = sidebarDark,

                SnowFillDark = VGrad(Color.FromArgb(245, 245, 251, 255), Color.FromArgb(228, 198, 226, 250)),
                SnowFillLight = VGrad(Color.FromArgb(252, 255, 255, 255), Color.FromArgb(242, 212, 231, 248)),
                SnowShadowDark = Solid(95, 8, 26, 48),
                SnowShadowLight = Solid(76, 98, 138, 178),
                SnowOutlineDark = Line(125, 190, 226, 255, 0.75),
                SnowOutlineLight = Line(155, 132, 174, 212, 0.90),
                SnowHighlightPen = Line(220, 255, 255, 255, 0.95),

                IcicleFillDark = VGrad(Color.FromArgb(225, 232, 249, 255), Color.FromArgb(170, 118, 202, 242)),
                IcicleFillLight = VGrad(Color.FromArgb(220, 226, 245, 255), Color.FromArgb(185, 102, 176, 224)),
                IciclePenDark = Line(175, 214, 246, 255, 0.65),
                IciclePenLight = Line(165, 92, 152, 204, 0.75),

                ButtonGlazeDark = VGrad(Color.FromArgb(34, 214, 244, 255), Color.FromArgb(14, 138, 208, 250)),
                ButtonGlazeLight = VGrad(Color.FromArgb(40, 140, 208, 248), Color.FromArgb(16, 216, 242, 255)),
                ButtonGlazeClose = VGrad(Color.FromArgb(24, 255, 235, 240), Color.FromArgb(12, 255, 190, 200)),
                SheenDark = HGrad(
                [
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb(72, 230, 248, 255), 0.5),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
                ]),
                SheenLight = HGrad(
                [
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb(115, 255, 255, 255), 0.5),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
                ]),
                ButtonBorderDark = Line(218, 186, 238, 255, 1.25),
                ButtonBorderLight = Line(200, 62, 154, 212, 1.25),
                ButtonBorderClose = Line(195, 245, 228, 232, 1.15),
                ButtonHaloDark = Line(72, 118, 208, 255, 2.8),
                ButtonHaloLight = Line(66, 116, 196, 242, 2.6),
                ButtonInnerRim = Line(165, 255, 255, 255, 0.85),
                CornerNotchDark = Line(190, 222, 248, 255, 0.9),
                CornerNotchLight = Line(165, 76, 162, 218, 0.9),
                GlintDark = Solid(245, 240, 252, 255),
                GlintLight = Solid(235, 112, 198, 248),

                GarlandGlowPen = Line(isDark ? (byte)58 : (byte)45, 148, 222, 255, 3.2),
                GarlandWirePen = Line(isDark ? (byte)165 : (byte)145, isDark ? (byte)204 : (byte)128, isDark ? (byte)238 : (byte)176, isDark ? (byte)255 : (byte)216, 1.0),
                CordPen = Line(isDark ? (byte)105 : (byte)95, isDark ? (byte)145 : (byte)76, isDark ? (byte)190 : (byte)112, isDark ? (byte)218 : (byte)142, 0.85),
                BulbHalos = halos,
                BulbCores = cores,
            };
        }
    }
}
