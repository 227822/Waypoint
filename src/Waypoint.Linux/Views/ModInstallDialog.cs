using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Material.Icons;
using Material.Icons.Avalonia;

namespace Waypoint;

/// <summary>Pre-install dependency and compatibility dialog shown when installing a mod with missing dependencies,
/// available recommended mods, or active conflicts/overlaps.</summary>
sealed class ModInstallDialog : FormWindow
{
    readonly List<(string Id, CheckBox CheckBox)> _optionalBoxes = [];
    readonly CheckBox? _disableConflictsBox;
    readonly ModInstallPlan _plan;
    readonly Button? _installAllButton;

    public bool IncludeRequired { get; private set; }
    public bool IncludeOptional { get; private set; }
    public IReadOnlyList<string> SelectedOptionalIds => IncludeOptional
        ? _optionalBoxes.Where(x => x.CheckBox.IsChecked == true).Select(x => x.Id).ToArray()
        : [];
    public IReadOnlyList<string> ConflictsToDisable => _disableConflictsBox?.IsChecked == true
        ? _plan.ActiveConflicts.Select(c => c.Id).ToArray()
        : [];

    public ModInstallDialog(Window? owner, BrowseItem target, ModInstallPlan plan, IReadOnlyDictionary<string, BrowseItem> catalogItems)
    {
        _plan = plan;
        DialogLayout.Configure(this, owner, L.Text("Install {0}", target.Title), 620);

        var body = new StackPanel { Margin = new Thickness(24), Spacing = 0 };
        body.Children.Add(new TextBlock
        {
            Text = L.Text("Review dependencies and compatibility before installing {0}.", target.Title),
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 14),
        });

        if (plan.HasActiveConflicts)
        {
            var content = new StackPanel();
            content.Children.Add(AlertHeader(MaterialIconKind.AlertCircleOutline, "Shell.Error", L.Text("Known Incompatibilities")));
            foreach (var conflict in plan.ActiveConflicts)
            {
                content.Children.Add(RelationLine(conflict.Title, L.Text("Active conflict"), conflict.Reason, "Shell.Error"));
            }
            _disableConflictsBox = new CheckBox
            {
                Content = L.Text("Disable conflicting mod(s) after install"),
                IsChecked = true,
                Margin = new Thickness(0, 8, 0, 0),
            };
            content.Children.Add(_disableConflictsBox);
            body.Children.Add(AlertCard("Shell.Error", content));
        }

        if (plan.HasActiveOverlaps)
        {
            var content = new StackPanel();
            content.Children.Add(AlertHeader(MaterialIconKind.AlertOutline, "Shell.Warning", L.Text("Feature Overlap")));
            foreach (var overlap in plan.ActiveOverlaps)
            {
                content.Children.Add(RelationLine(overlap.Title, L.Text("Active"), overlap.Reason, "Shell.Warning"));
            }
            body.Children.Add(AlertCard("Shell.Warning", content));
        }

        if (plan.Report.Required.Count > 0)
        {
            var (card, list) = SectionCard(L.Text("Required Mods"));
            foreach (var dep in plan.Report.Required)
            {
                list.Children.Add(RequiredRow(dep, catalogItems));
            }
            body.Children.Add(card);
        }

        if (plan.Report.Recommended.Count > 0)
        {
            var (card, list) = SectionCard(L.Text("Optional / Recommended Mods"));
            foreach (var rec in plan.Report.Recommended)
            {
                list.Children.Add(RecommendedRow(rec, catalogItems));
            }
            body.Children.Add(card);
        }

        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(24, 14),
        };
        footer.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Shell.Panel"));
        footer.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Shell.Border"));

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 6 };
        buttons.Children.Add(Dismiss(L.Text("Cancel")));

        var modOnly = new Button { Content = L.Text("Install mod only") };
        if (plan.HasMissingRequired)
        {
            modOnly.IsEnabled = false;
            ToolTip.SetTip(modOnly, plan.HasUnavailableRequired
                ? L.Text("One or more required mods are unavailable in your configured repositories.")
                : L.Text("Install required dependencies first, or choose Install mod + required."));
            ToolTip.SetShowOnDisabled(modOnly, true);
        }
        else if (!plan.HasAvailableRecommended)
        {
            modOnly.Classes.Add("accent");
        }
        modOnly.Click += (_, _) =>
        {
            IncludeRequired = false;
            IncludeOptional = false;
            Accept();
        };
        buttons.Children.Add(modOnly);

        if (plan.HasAvailableMissingRequired)
        {
            var installRequired = new Button
            {
                Content = L.Text("Install mod + required ({0})", 1 + plan.AvailableMissingRequired.Count),
            };
            if (plan.HasUnavailableRequired)
            {
                installRequired.IsEnabled = false;
                ToolTip.SetTip(installRequired, L.Text("One or more required mods are unavailable in your configured repositories."));
                ToolTip.SetShowOnDisabled(installRequired, true);
            }
            else if (!plan.HasAvailableRecommended)
            {
                installRequired.Classes.Add("accent");
            }
            installRequired.Click += (_, _) =>
            {
                IncludeRequired = true;
                IncludeOptional = false;
                Accept();
            };
            buttons.Children.Add(installRequired);
        }

        if (plan.HasAvailableRecommended)
        {
            _installAllButton = new Button();
            if (!plan.HasUnavailableRequired)
                _installAllButton.Classes.Add("accent");
            else
            {
                ToolTip.SetTip(_installAllButton, L.Text("One or more required mods are unavailable in your configured repositories."));
                ToolTip.SetShowOnDisabled(_installAllButton, true);
            }
            _installAllButton.Click += (_, _) =>
            {
                IncludeRequired = true;
                IncludeOptional = true;
                Accept();
            };
            UpdateInstallAllButton();
            buttons.Children.Add(_installAllButton);
        }

        footer.Child = buttons;

        var layout = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        Content = layout;
    }

    void UpdateInstallAllButton()
    {
        if (_installAllButton is null) return;
        int optionalCount = _optionalBoxes.Count(x => x.CheckBox.IsChecked == true);
        int total = 1 + _plan.AvailableMissingRequired.Count + optionalCount;
        _installAllButton.Content = L.Text("Install all ({0})", total);
        _installAllButton.IsEnabled = optionalCount > 0 && !_plan.HasUnavailableRequired;
    }

    Control RequiredRow(ResolvedModDependency dep, IReadOnlyDictionary<string, BrowseItem> catalogItems)
    {
        var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        string version = catalogItems.TryGetValue(dep.Id, out var item) && item.Latest.Length > 0 ? $" ({item.Latest})" : "";
        if (dep.Status == ModRelationStatus.Installed)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var icon = new MaterialIcon { Kind = MaterialIconKind.CheckCircleOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            icon.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("Shell.Good"));
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = dep.Title + version, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(dep.IsEnabled ? L.Text("Installed") : L.Text("Installed (disabled)"), dep.IsEnabled ? "Shell.Good" : "Shell.TextSecondary"));
            row.Children.Add(line);
        }
        else if (dep.Status == ModRelationStatus.Available)
        {
            var check = new CheckBox
            {
                IsChecked = true,
                IsEnabled = false,
                Margin = new Thickness(0, 0, 0, 2),
                Content = TitleWithBadge(dep.Title + version, L.Text("Missing"), "Shell.Warning"),
            };
            row.Children.Add(check);
        }
        else
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var icon = new MaterialIcon { Kind = MaterialIconKind.AlertCircleOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            icon.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("Shell.Warning"));
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = dep.Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Unavailable"), "Shell.TextSecondary"));
            row.Children.Add(line);
        }
        if (dep.Reason.Length > 0)
            row.Children.Add(MutedNote(dep.Reason));
        return row;
    }

    Control RecommendedRow(ResolvedModDependency rec, IReadOnlyDictionary<string, BrowseItem> catalogItems)
    {
        var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        string version = catalogItems.TryGetValue(rec.Id, out var item) && item.Latest.Length > 0 ? $" ({item.Latest})" : "";
        if (rec.Status == ModRelationStatus.Installed)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var icon = new MaterialIcon { Kind = MaterialIconKind.CheckCircleOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            icon.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("Shell.Good"));
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = rec.Title + version, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Installed"), "Shell.Good"));
            row.Children.Add(line);
        }
        else if (rec.Status == ModRelationStatus.Available)
        {
            var check = new CheckBox
            {
                IsChecked = true,
                Margin = new Thickness(0, 0, 0, 2),
                Content = new TextBlock { Text = rec.Title + version, FontWeight = FontWeight.SemiBold },
            };
            check.IsCheckedChanged += (_, _) => UpdateInstallAllButton();
            _optionalBoxes.Add((rec.Id, check));
            row.Children.Add(check);
        }
        else
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new TextBlock { Text = rec.Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Unavailable"), "Shell.TextSecondary"));
            row.Children.Add(line);
        }
        if (rec.Reason.Length > 0)
            row.Children.Add(MutedNote(rec.Reason));
        return row;
    }

    static StackPanel TitleWithBadge(string title, string badgeText, string brushKey)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(StatusBadge(badgeText, brushKey));
        return panel;
    }

    static Border StatusBadge(string text, string brushKey)
    {
        var label = new TextBlock { Text = text, FontSize = 11 };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        badge.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Shell.Banner"));
        badge.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(brushKey));
        return badge;
    }

    static StackPanel AlertHeader(MaterialIconKind kind, string brushKey, string title)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 4) };
        var icon = new MaterialIcon { Kind = kind, Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        icon.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension(brushKey));
        var text = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center };
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
        header.Children.Add(icon);
        header.Children.Add(text);
        return header;
    }

    static Control RelationLine(string title, string badge, string reason, string brushKey)
    {
        var panel = new StackPanel { Margin = new Thickness(26, 4, 0, 0) };
        panel.Children.Add(TitleWithBadge(title, badge, brushKey));
        if (reason.Length > 0)
        {
            var note = new TextBlock { Text = reason, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
            note.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Shell.TextSecondary"));
            panel.Children.Add(note);
        }
        return panel;
    }

    static TextBlock MutedNote(string text)
    {
        var note = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(24, 2, 0, 0) };
        note.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Shell.TextSecondary"));
        return note;
    }

    static Border AlertCard(string brushKey, Control content)
    {
        var tint = new Border { CornerRadius = new CornerRadius(6), Opacity = 0.10 };
        tint.Bind(Border.BackgroundProperty, new DynamicResourceExtension(brushKey));
        var padded = new Border { Padding = new Thickness(12, 10), Child = content };
        var grid = new Grid();
        grid.Children.Add(tint);
        grid.Children.Add(padded);
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12),
            Child = grid,
        };
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(brushKey));
        return card;
    }

    static (Border Card, StackPanel List) SectionCard(string title)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 14, Margin = new Thickness(0, 0, 0, 4) });
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 0, 0, 12),
            Child = stack,
        };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Shell.Panel"));
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Shell.Border"));
        return (card, stack);
    }
}
