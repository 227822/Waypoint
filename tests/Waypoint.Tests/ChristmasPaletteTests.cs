using System.Windows.Media;
using Waypoint;

namespace Waypoint.Tests;

public class ChristmasPaletteTests
{
    static readonly string[] PageSurfaces =
    [
        "Background",
        "Surface",
        "ControlSurface",
        "InputSurface",
        "HoverSurface",
        "StatusSurface",
    ];

    static void AssertMinContrast(Color fg, Color bg, double minRatio, string label)
    {
        double ratio = ThemePalette.Contrast(fg, bg);
        Assert.True(ratio >= minRatio, $"{label}: expected >= {minRatio:0.0}:1, got {ratio:0.00}:1 ({ThemePalette.Hex(fg)} on {ThemePalette.Hex(bg)})");
    }

    [Fact]
    public void Light_default_settings_keep_crisp_text_and_muted_contrast_on_page_surfaces()
    {
        var p = ChristmasPalette.Build(new AppearanceSettings(), isDark: false);

        Assert.Equal("#0F1A17", ThemePalette.Hex(p["Text"]));
        foreach (string surface in PageSurfaces)
        {
            AssertMinContrast(p["Text"], p[surface], 7.0, $"Light Text on {surface}");
            AssertMinContrast(p["Muted"], p[surface], 4.5, $"Light Muted on {surface}");
        }
        AssertMinContrast(p["AccentText"], p["PrimaryFill"], 4.5, "Light AccentText on PrimaryFill");
    }

    [Fact]
    public void Dark_default_settings_keep_crisp_text_and_muted_contrast_on_page_surfaces()
    {
        var p = ChristmasPalette.Build(new AppearanceSettings(), isDark: true);

        foreach (string surface in PageSurfaces)
        {
            AssertMinContrast(p["Text"], p[surface], 7.0, $"Dark Text on {surface}");
            AssertMinContrast(p["Muted"], p[surface], 4.5, $"Dark Muted on {surface}");
        }
        AssertMinContrast(p["AccentText"], p["PrimaryFill"], 4.5, "Dark AccentText on PrimaryFill");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shell_colors_keep_sidebar_and_page_contrast_in_both_modes(bool isDark)
    {
        var settings = new AppearanceSettings();
        var palette = ChristmasPalette.Build(settings, isDark);
        var shell = ChristmasPalette.Shell(palette, settings, isDark);
        string mode = isDark ? "Dark" : "Light";

        foreach (string bg in new[] { "Shell.Sidebar", "Shell.SidebarSelected" })
        {
            AssertMinContrast(shell["Shell.SidebarStrong"], shell[bg], 4.5, $"{mode} Shell.SidebarStrong on {bg}");
            AssertMinContrast(shell["Shell.SidebarText"], shell[bg], 4.5, $"{mode} Shell.SidebarText on {bg}");
        }

        foreach (string bg in new[] { "Shell.Background", "Shell.Panel", "Shell.Banner" })
        {
            AssertMinContrast(shell["Shell.Text"], shell[bg], 4.5, $"{mode} Shell.Text on {bg}");
            AssertMinContrast(shell["Shell.TextSecondary"], shell[bg], 4.5, $"{mode} Shell.TextSecondary on {bg}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Increase_contrast_meets_aaa_text_and_muted_ratios_and_logo_colors_are_distinct(bool isDark)
    {
        var settings = new AppearanceSettings { IncreaseContrast = true };
        var p = ChristmasPalette.Build(settings, isDark);
        string mode = isDark ? "Dark" : "Light";

        foreach (string surface in PageSurfaces)
        {
            AssertMinContrast(p["Text"], p[surface], 7.0, $"{mode} AAA Text on {surface}");
            AssertMinContrast(p["Muted"], p[surface], 7.0, $"{mode} AAA Muted on {surface}");
        }

        var (surfaceColor, _, inkColor) = ChristmasPalette.LogoColors(p, isDark);
        Assert.NotEqual(surfaceColor, inkColor);
    }
}
