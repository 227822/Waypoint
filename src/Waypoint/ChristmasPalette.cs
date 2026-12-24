using System.Windows.Media;

namespace Waypoint;

/// <summary>
/// Custom holiday colour palettes applied while <see cref="ChristmasTheme.IsEnabled"/> is true:
/// <b>Midnight Evergreen &amp; Candlelight</b> (dark) and <b>Snowy Alpine Cabin &amp; Holly</b> (light).
/// Pure palette generation — never modifies <see cref="AppearanceSettings"/> or <c>settings.json</c>.
/// </summary>
public static class ChristmasPalette
{
    static Color Parse(string hex) => ThemePalette.Parse(hex);
    static Color Mix(Color a, Color b, double amount) => ThemePalette.Mix(a, b, amount);
    static Color Ensure(Color color, Color[] backgrounds, double ratio) => ThemePalette.Ensure(color, backgrounds, ratio);
    static double Contrast(Color a, Color b) => ThemePalette.Contrast(a, b);
    static byte Gray(Color c) => (byte)Math.Round(0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B);

    /// <summary>Builds all role colours defined in <see cref="ThemePalette.Roles"/> for the Christmas theme.</summary>
    public static Dictionary<string, Color> Build(AppearanceSettings settings, bool isDark)
    {
        var white = Colors.White;
        var black = Parse("#101820");

        Dictionary<string, Color> p = isDark
            ? new Dictionary<string, Color>
            {
                // Midnight Evergreen & Candlelight
                ["Background"] = Parse("#0E1718"),
                ["Surface"] = Parse("#152325"),
                ["Sidebar"] = Parse("#0F2B24"),
                ["Text"] = Parse("#F5F7F6"),
                ["Muted"] = Parse("#B6CBC8"),
                ["ControlSurface"] = Parse("#1C2F32"),
                ["InputSurface"] = Parse("#0E1718"),
                ["HoverSurface"] = Parse("#223B3E"),
                ["SelectedSurface"] = Parse("#1E463C"),
                ["SelectedText"] = Parse("#F5F7F6"),
                ["Outline"] = Parse("#4B6D70"),
                ["Accent"] = Parse("#E6B655"),
                ["PrimaryFill"] = Parse("#C83242"),
                ["AccentText"] = white,
                ["Focus"] = Parse("#E6B655"),
                ["AccentSurface"] = Parse("#16362E"),
                ["StatusSurface"] = Parse("#142B2E"),
                ["BadgeSurface"] = Parse("#1D3739"),
                ["BadgeText"] = Parse("#E8F3F0"),
                ["Success"] = Parse("#4CC38A"),
                ["Warning"] = Parse("#F0B24C"),
                ["Error"] = Parse("#F05C68"),
                ["CaptionIcon"] = Parse("#B6CBC8"),
                ["ScrollThumb"] = Parse("#3B5A5D"),
                ["CheckMark"] = black,
                ["CloseHover"] = Parse("#C83242"),
                ["CloseText"] = white,
            }
            : new Dictionary<string, Color>
            {
                // Snowy Alpine Cabin & Holly (high-contrast dark pine typography on crisp snow)
                ["Background"] = Parse("#F7F9F7"),
                ["Surface"] = Parse("#FFFFFF"),
                ["Sidebar"] = Parse("#184D3D"),
                ["Text"] = Parse("#0F1A17"),
                ["Muted"] = Parse("#2D3F3B"),
                ["ControlSurface"] = Parse("#EBF1EE"),
                ["InputSurface"] = Parse("#FFFFFF"),
                ["HoverSurface"] = Parse("#DCE8E2"),
                ["SelectedSurface"] = Parse("#CFE3DA"),
                ["SelectedText"] = Parse("#0F1A17"),
                ["Outline"] = Parse("#6D877D"),
                ["Accent"] = Parse("#165E46"),
                ["PrimaryFill"] = Parse("#B82635"),
                ["AccentText"] = white,
                ["Focus"] = Parse("#9B6A10"),
                ["AccentSurface"] = Parse("#E2EFE9"),
                ["StatusSurface"] = Parse("#E6F0EC"),
                ["BadgeSurface"] = Parse("#E1ECE7"),
                ["BadgeText"] = Parse("#122621"),
                ["Success"] = Parse("#176B44"),
                ["Warning"] = Parse("#8C5000"),
                ["Error"] = Parse("#A8202E"),
                ["CaptionIcon"] = Parse("#2D3F3B"),
                ["ScrollThumb"] = Parse("#7C978C"),
                ["CheckMark"] = white,
                ["CloseHover"] = Parse("#B82635"),
                ["CloseText"] = white,
            };

        if (settings.Vision is "RedGreen" or "BlueYellow")
        {
            bool redGreen = settings.Vision == "RedGreen";
            p["Accent"] = p["PrimaryFill"] = Parse(isDark
                ? redGreen ? "#81C7FF" : "#D1B3FF"
                : redGreen ? "#075BA5" : "#674098");
            p["Success"] = Parse(isDark ? "#81C7FF" : "#075BA5");
            p["Warning"] = Parse(isDark ? "#F8D57E" : "#805600");
            p["Error"] = Parse(isDark ? "#FFB887" : "#9B4700");
            p["Focus"] = p["Accent"];
            p["AccentText"] = isDark ? black : white;
        }

        if (settings.Vision == "Grayscale")
        {
            foreach (string key in p.Keys.ToArray())
            {
                byte gray = Gray(p[key]);
                p[key] = Color.FromRgb(gray, gray, gray);
            }
        }

        if (settings.ProtectContrast || settings.IncreaseContrast)
        {
            double ratio = settings.IncreaseContrast ? 7 : 4.5;
            foreach (string key in new[] { "PrimaryFill", "CloseHover" })
            {
                if (Math.Max(Contrast(Colors.Black, p[key]), Contrast(Colors.White, p[key])) < ratio)
                    p[key] = Ensure(p[key], [key == "PrimaryFill" && isDark ? Colors.Black : Colors.White], ratio);
            }

            Color[] surfaces = [p["Background"], p["Surface"], p["Sidebar"], p["ControlSurface"], p["InputSurface"], p["HoverSurface"], p["StatusSurface"]];
            p["Text"] = Ensure(p["Text"], surfaces, ratio);
            p["Muted"] = Ensure(p["Muted"], surfaces, ratio);
            foreach (string key in new[] { "Accent", "Success", "Warning", "Error" })
                p[key] = Ensure(p[key], [p["Background"], p["Surface"], p["StatusSurface"], p["SelectedSurface"]], ratio);
            p["SelectedText"] = Ensure(p["SelectedText"], [p["SelectedSurface"], p["HoverSurface"]], ratio);
            p["AccentText"] = Ensure(p["AccentText"], [p["PrimaryFill"]], ratio);
            p["BadgeText"] = Ensure(p["BadgeText"], [p["BadgeSurface"]], ratio);
            p["CaptionIcon"] = Ensure(p["CaptionIcon"], [p["Background"], p["HoverSurface"]], ratio);
            p["Focus"] = Ensure(p["Focus"], [p["Background"], p["Surface"], p["ControlSurface"]], 3);
            p["ScrollThumb"] = Ensure(p["ScrollThumb"], [p["Background"]], 3);
            p["CheckMark"] = Ensure(p["CheckMark"], [p["Accent"]], ratio);
            p["CloseText"] = Ensure(p["CloseText"], [p["CloseHover"]], ratio);
        }

        return p;
    }

    /// <summary>Builds all <c>Shell.*</c> brush colours matching the Christmas theme.</summary>
    public static Dictionary<string, Color> Shell(Dictionary<string, Color> palette, AppearanceSettings settings, bool isDark)
    {
        Color sidebar = palette["Sidebar"];
        Color selected = isDark ? Parse("#1D5442") : Parse("#246B54");
        Color sidebarText = isDark ? Parse("#F0F6F3") : Parse("#ECF6F1");
        Color border = isDark ? Parse("#2A4346") : Parse("#B8C9C2");
        Color idle = isDark ? Parse("#A4BAB6") : Parse("#3E524D");

        if (settings.Vision == "Grayscale")
        {
            byte gSel = Gray(selected);
            selected = Color.FromRgb(gSel, gSel, gSel);
            byte gText = Gray(sidebarText);
            sidebarText = Color.FromRgb(gText, gText, gText);
            byte gBorder = Gray(border);
            border = Color.FromRgb(gBorder, gBorder, gBorder);
            byte gIdle = Gray(idle);
            idle = Color.FromRgb(gIdle, gIdle, gIdle);
        }

        Color strong = Colors.White;
        if (Contrast(Colors.White, sidebar) < 4.5 && Contrast(Colors.Black, sidebar) > Contrast(Colors.White, sidebar))
            strong = Parse("#101820");

        Color page = palette["Background"];
        Color text = palette["Text"];
        Color good = palette["Success"];

        return new Dictionary<string, Color>
        {
            ["Shell.Sidebar"] = sidebar,
            ["Shell.SidebarSelected"] = selected,
            ["Shell.SidebarText"] = sidebarText,
            ["Shell.SidebarStrong"] = strong,
            ["Shell.SidebarDivider"] = Mix(sidebar, strong, isDark ? 0.22 : 0.24),
            ["Shell.SidebarHover"] = Mix(sidebar, strong, 0.11),
            ["Shell.Background"] = page,
            ["Shell.RowAlt"] = palette["Surface"],
            ["Shell.RowHover"] = palette["HoverSurface"],
            ["Shell.Border"] = border,
            ["Shell.Text"] = text,
            ["Shell.TextSecondary"] = palette["Muted"],
            ["Shell.Banner"] = palette["StatusSurface"],
            ["Shell.Accent"] = palette["Accent"],
            ["Shell.Primary"] = palette["PrimaryFill"],
            ["Shell.OnAccent"] = palette["AccentText"],
            ["Shell.Panel"] = palette["Surface"],
            ["Shell.Good"] = good,
            ["Shell.Warning"] = palette["Warning"],
            ["Shell.Error"] = palette["Error"],
            ["Shell.Idle"] = idle,
            ["Shell.UpdateBack"] = Mix(page, good, isDark ? 0.16 : 0.12),
            ["Shell.UpdateBorder"] = Mix(page, good, 0.48),
            ["Shell.UpdateText"] = text,
            ["Shell.UpdateAccent"] = isDark ? Mix(good, Colors.Black, 0.32) : good,
            ["Shell.UpdateHover"] = Mix(good, Colors.Black, isDark ? 0.46 : 0.18),
            ["Shell.UpdatePressed"] = Mix(good, Colors.Black, isDark ? 0.56 : 0.32),
        };
    }

    /// <summary>Returns cohesive holiday colours for the recoloured sidebar Waypoint emblem.</summary>
    public static (Color Surface, Color Detail, Color Ink) LogoColors(Dictionary<string, Color> palette, bool isDark)
    {
        Color surface = palette.TryGetValue("AccentSurface", out var s)
            ? s
            : Parse(isDark ? "#16362E" : "#E2EFE9");
        Color detail = isDark ? Parse("#5E8C80") : Parse("#6F9186");
        Color ink = isDark ? Parse("#E6B655") : Parse("#B82635");
        return (surface, detail, ink);
    }
}
