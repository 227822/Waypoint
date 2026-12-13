using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalExile.Client.Waypoint;

/// <summary>Severity level for validation and lint diagnostics.</summary>
public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>A structured validation or lint finding.</summary>
public sealed record ValidationDiagnostic(
    DiagnosticSeverity Severity,
    string Code,
    string Message,
    string? FilePath = null,
    int? Line = null);

/// <summary>
/// Static linter for Path of Exile 3.29 <c>.ui</c> layout files, preventing the parser exceptions and
/// layout infinite loops discovered in <c>07-spike-results.md</c>.
/// </summary>
public static partial class UiLayoutLinter
{
    /// <summary>
    /// Verified 47 built-in control types registered in the 3.29.3d client (<c>samples/registered-controls.txt</c>).
    /// Both qualified names (<c>Standard::Button</c>) and short names (<c>Button</c>) are accepted by the parser.
    /// </summary>
    public static readonly IReadOnlySet<string> KnownControlTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Full qualified names from samples/registered-controls.txt
        "InGame::Ancestral::AncestralTrialRespawnTotemHealthDisplay",
        "InGame::BuffDisplay",
        "InGame::Clock",
        "InGame::ExertedAttackDisplay",
        "InGame::ExperienceBar",
        "InGame::FlaskBar",
        "InGame::FlaskBar_Console",
        "InGame::MapView",
        "InGame::MicrotransactionContextMenu",
        "InGame::MinionDisplay",
        "InGame::MOTDDisplay",
        "InGame::Orb",
        "InGame::PbrPanel",
        "InGame::PlayerShield",
        "InGame::SigilDisplay",
        "InGame::SkillBinder_Console",
        "InGame::SkillsBar",
        "InGame::SkillsBar_Console",
        "InGame::SkillsList",
        "InGame::TrinitySupportHudDisplay",
        "InGame::TutorialArticle",
        "InGame::UnholyTrinitySupportHudDisplay",
        "Layout::FlowLayout",
        "Layout::StackLayout",
        "SkillControls::SkillIcon",
        "Standard::BasicButton",
        "Standard::Button",
        "Standard::CheckBox",
        "Standard::CollapsableFrame",
        "Standard::ComboBox",
        "Standard::ContextMenu",
        "Standard::ControlListBox",
        "Standard::CreditsPicture",
        "Standard::Frame",
        "Standard::GreenButton",
        "Standard::IconLabelButton",
        "Standard::ImageButton",
        "Standard::Label",
        "Standard::Picture",
        "Standard::Popup",
        "Standard::ProgressBar",
        "Standard::ScalableTextLabel",
        "Standard::ScrollableFrame",
        "Standard::TabContainer",
        "Standard::Table",
        "Standard::TextBox",
        "Standard::VideoDisplay",

        // Unqualified short names as used in .ui files
        "AncestralTrialRespawnTotemHealthDisplay",
        "BuffDisplay",
        "Clock",
        "ExertedAttackDisplay",
        "ExperienceBar",
        "FlaskBar",
        "FlaskBar_Console",
        "MapView",
        "MicrotransactionContextMenu",
        "MinionDisplay",
        "MOTDDisplay",
        "Orb",
        "PbrPanel",
        "PlayerShield",
        "SigilDisplay",
        "SkillBinder_Console",
        "SkillsBar",
        "SkillsBar_Console",
        "SkillsList",
        "TrinitySupportHudDisplay",
        "TutorialArticle",
        "UnholyTrinitySupportHudDisplay",
        "FlowLayout",
        "StackLayout",
        "SkillIcon",
        "BasicButton",
        "Button",
        "CheckBox",
        "CollapsableFrame",
        "ComboBox",
        "ContextMenu",
        "ControlListBox",
        "CreditsPicture",
        "Frame",
        "GreenButton",
        "IconLabelButton",
        "ImageButton",
        "Label",
        "Picture",
        "Popup",
        "ProgressBar",
        "ScalableTextLabel",
        "ScrollableFrame",
        "TabContainer",
        "Table",
        "TextBox",
        "VideoDisplay"
    };

    /// <summary>
    /// Property keywords recognised by the game's own <c>.ui</c> parser, taken from the scanner keyword table in
    /// <c>Game.exe</c> 3.29.3d (IDA) and checked against all 124 stock <c>.ui</c> files.
    /// Keywords are case-sensitive (<c>width</c> and <c>Width</c> are different tokens), so the match is ordinal.
    /// Any other name logs "Unrecognised property", the load throws and the panel is left dead,
    /// so state such as checked or max length must be set from code (<c>ICheckBox.IsChecked</c>, <c>ITextBox.MaxLength</c>).
    /// </summary>
    public static readonly IReadOnlySet<string> KnownProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        "id", "gamepad_highlight_border",
        "clip", "tag", "visible", "priority_image_loading", "can_focus_with_controller", "accepts_focus",
        "font", "font_size", "font_italic", "font_bold", "enabled", "text", "empty_text", "text_align",
        "tip_text", "text_side", "location", "size", "x", "y", "width", "height", "max_size", "min_size",
        "auto_span", "auto_size", "padding", "margin", "float", "horizontal_float", "vertical_float",
        "aspect_mode", "background", "background_colour", "background_display_type", "source",
        "source_texture", "border", "border_position", "border_offset", "pixel_border_colour", "glow",
        "glow_colour", "foreground_colour", "outline_colour", "selection_box_colour", "caret_colour",
        "brightness", "zoom", "circle_mouse_area", "mouse_enabled", "keyboard_enabled", "drop_height",
        "draw_mode", "normal_image", "hover_image", "pressed_image", "mode", "virtual_keyboard_title",
        "password", "list", "textfield_margin", "combo", "combo_mode", "tab_index", "propagate_properties",
        "vertical", "horizontal", "orb_mode", "shield_mode", "experience_bar_mode", "pbr_textures",
        "video_path", "map_properties", "play_when_fully_visible", "loop"
    };

    [GeneratedRegex(@"\Abegin\s+(?<type>[A-Za-z0-9_:]+)(?:\s+based\s+on\s+(?<base>[A-Za-z0-9_.:-]+))?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex BeginBlockRegex();

    [GeneratedRegex(@"\Aconst\s+\$(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<val>.*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ConstDeclRegex();

    [GeneratedRegex(@"\$(?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex ConstRefRegex();

    [GeneratedRegex(@"\b(?<fn>a?rgb)\s*\((?<args>[^)]*)\)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ColorFuncRegex();

    [GeneratedRegex(@"\brgba\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex InvalidRgbaFuncRegex();

    [GeneratedRegex(@"\A(?<prop>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<val>.*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex PropertyAssignmentRegex();

    private sealed class ControlFrame
    {
        public required string TypeName { get; init; }
        public required int StartLine { get; init; }
        public string? Id { get; set; }
        public HashSet<string> ChildIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasMargin { get; set; }
        public int? MarginLine { get; set; }
    }

    /// <summary>
    /// Lints raw <c>.ui</c> file bytes, validating PoE 3.29 UTF-16LE BOM (<c>FF FE</c>) and CRLF line-ending rules
    /// in addition to all syntax, control, <c>$const</c>, color, and layout-hazard rules.
    /// </summary>
    /// <param name="rawBytes">Raw bytes of the <c>.ui</c> file.</param>
    /// <param name="filePath">Optional file path for diagnostic attribution.</param>
    /// <param name="customControls">Optional custom UI control type names registered by the mod.</param>
    /// <param name="knownModAssets">Optional set of virtual paths shipped in the mod's payload (lower-case, forward-slash).</param>
    /// <param name="requireStrictPoeEncoding">
    /// When <see langword="true"/> (default), emits <c>ENC002</c>/<c>ENC003</c> errors if the file is not UTF-16LE BOM + CRLF.
    /// When <see langword="false"/>, allows UTF-8 source files while still flagging malformed UTF-16LE files missing BOM or CRLF.
    /// </param>
    public static IReadOnlyList<ValidationDiagnostic> LintBytes(
        ReadOnlySpan<byte> rawBytes,
        string? filePath = null,
        IEnumerable<string>? customControls = null,
        IReadOnlySet<string>? knownModAssets = null,
        bool requireStrictPoeEncoding = true)
    {
        var diagnostics = new List<ValidationDiagnostic>();
        if (rawBytes.IsEmpty)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "UI001", "UI layout file is empty.", filePath, 1));
            return diagnostics;
        }

        string decoded;
        bool hasUtf16LeBom = rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE;
        bool hasUtf16BeBom = rawBytes.Length >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF;

        if (hasUtf16BeBom)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "ENC002",
                "UI file uses UTF-16BE BOM (FE FF); Path of Exile 3.29 requires UTF-16LE with BOM (FF FE).",
                filePath,
                1));
            decoded = Encoding.BigEndianUnicode.GetString(rawBytes[2..]);
        }
        else if (hasUtf16LeBom)
        {
            if ((rawBytes.Length & 1) != 0)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "ENC002",
                    $"UTF-16LE UI file has odd byte length ({rawBytes.Length}).",
                    filePath,
                    1));
                return diagnostics;
            }

            decoded = Encoding.Unicode.GetString(rawBytes[2..]);
            if (HasBareLf(decoded))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "ENC003",
                    "UTF-16LE UI file contains bare LF line endings; Path of Exile 3.29 requires CRLF (\\r\\n).",
                    filePath,
                    1));
            }
        }
        else if (LooksLikeBomlessUtf16Le(rawBytes))
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "ENC002",
                "UI file is BOM-less UTF-16LE; Path of Exile 3.29 requires UTF-16LE with BOM (FF FE) for .ui files.",
                filePath,
                1));
            decoded = Encoding.Unicode.GetString(rawBytes);
            if (HasBareLf(decoded))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "ENC003",
                    "UI file contains bare LF line endings; Path of Exile 3.29 requires CRLF (\\r\\n).",
                    filePath,
                    1));
            }
        }
        else
        {
            if (requireStrictPoeEncoding)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "ENC002",
                    "UI file is missing required UTF-16LE BOM (FF FE); Path of Exile 3.29 requires UTF-16LE BOM + CRLF for .ui files.",
                    filePath,
                    1));
            }

            ReadOnlySpan<byte> utf8Slice = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF
                ? rawBytes[3..]
                : rawBytes;
            decoded = Encoding.UTF8.GetString(utf8Slice);

            if (requireStrictPoeEncoding && HasBareLf(decoded))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "ENC003",
                    "UI file contains bare LF line endings; Path of Exile 3.29 requires CRLF (\\r\\n).",
                    filePath,
                    1));
            }
        }

        diagnostics.AddRange(Lint(decoded, filePath, customControls, knownModAssets));
        return diagnostics;
    }

    /// <summary>
    /// Lints a <c>.ui</c> layout text and returns all findings.
    /// </summary>
    /// <param name="content">UTF-8 or decoded UTF-16 text of the <c>.ui</c> file.</param>
    /// <param name="filePath">Optional file path for diagnostic attribution.</param>
    /// <param name="customControls">Optional custom UI control type names registered by the mod.</param>
    /// <param name="knownModAssets">Optional set of virtual paths shipped in the mod's payload (lower-case, forward-slash).</param>
    public static IReadOnlyList<ValidationDiagnostic> Lint(
        string content,
        string? filePath = null,
        IEnumerable<string>? customControls = null,
        IReadOnlySet<string>? knownModAssets = null)
    {
        var diagnostics = new List<ValidationDiagnostic>();
        if (string.IsNullOrWhiteSpace(content))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "UI001", "UI layout file is empty.", filePath, 1));
            return diagnostics;
        }

        // Strip UTF-8 / UTF-16 BOM if caller passed raw decoded text
        string normalized = content.TrimStart('\uFEFF');

        // Pitfall from 07-spike-results.md:
        // "Syntax error. You must have a space before <DEFINITIONS>" if <DEFINITIONS> starts at byte 0.
        if (normalized.StartsWith("<DEFINITIONS>", StringComparison.Ordinal))
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "UI002",
                "File starts directly with '<DEFINITIONS>' without leading whitespace, comment, or blank line. " +
                "The 3.29 parser throws 'Syntax error. You must have a space before <DEFINITIONS>' and closes the client.",
                filePath,
                1));
        }

        var allowedControls = new HashSet<string>(KnownControlTypes, StringComparer.OrdinalIgnoreCase);
        if (customControls is not null)
        {
            foreach (string c in customControls)
            {
                if (!string.IsNullOrWhiteSpace(c))
                    allowedControls.Add(c.Trim());
            }
        }

        string[] lines = normalized.Replace("\r\n", "\n").Split('\n');
        bool sawDefinitions = false;
        bool inMultilineProperty = false;
        var stack = new Stack<ControlFrame>();
        var topLevelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allDefinedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declaredConsts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int topLevelControlCount = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            int lineNo = i + 1;
            string rawLine = lines[i];
            string stripped = StripLineComment(rawLine).Trim();

            if (stripped.Length == 0)
                continue;

            if (stripped.Equals("<DEFINITIONS>", StringComparison.Ordinal))
            {
                if (sawDefinitions)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "UI003", "Duplicate <DEFINITIONS> header.", filePath, lineNo));
                }
                sawDefinitions = true;
                continue;
            }

            if (!sawDefinitions)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "UI004", $"Unexpected content before <DEFINITIONS>: '{stripped}'.", filePath, lineNo));
                continue;
            }

            if (inMultilineProperty)
            {
                ValidateConstReferences(stripped, declaredConsts, filePath, lineNo, diagnostics);
                ValidateColorSyntax(stripped, isColorProperty: false, declaredConsts, filePath, lineNo, diagnostics);
                if (stripped.EndsWith(';'))
                    inMultilineProperty = false;
                continue;
            }

            if (stripped.StartsWith("const ", StringComparison.Ordinal))
            {
                var constMatch = ConstDeclRegex().Match(stripped);
                if (!constMatch.Success)
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "UI020",
                        $"Malformed const declaration '{stripped}'. Expected 'const $name = <value>;'.",
                        filePath,
                        lineNo));
                    continue;
                }

                if (!stripped.EndsWith(';'))
                    diagnostics.Add(new(DiagnosticSeverity.Error, "UI011", "const declaration must end with ';'.", filePath, lineNo));

                string constName = constMatch.Groups["name"].Value;
                string constVal = constMatch.Groups["val"].Value.TrimEnd(';').Trim();
                if (string.IsNullOrWhiteSpace(constVal))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "UI020", $"const '${constName}' declaration has an empty value.", filePath, lineNo));
                }
                else
                {
                    ValidateConstReferences(constVal, declaredConsts, filePath, lineNo, diagnostics);
                    ValidateColorSyntax(constVal, isColorProperty: false, declaredConsts, filePath, lineNo, diagnostics);
                }

                if (!declaredConsts.Add(constName))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "UI022",
                        $"Duplicate const declaration '${constName}'.",
                        filePath,
                        lineNo));
                }

                continue;
            }

            if (stripped.StartsWith("begin ", StringComparison.Ordinal))
            {
                var match = BeginBlockRegex().Match(stripped);
                if (!match.Success)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "UI005", $"Malformed 'begin' statement: '{stripped}'.", filePath, lineNo));
                    continue;
                }

                string controlType = match.Groups["type"].Value;
                if (!allowedControls.Contains(controlType))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "UI006",
                        $"Unknown UI control type '{controlType}'. Declare custom controls in nativeClient.customControls or use a registered 3.29 control.",
                        filePath,
                        lineNo));
                }

                if (match.Groups["base"].Success)
                {
                    string baseId = match.Groups["base"].Value;
                    if (!allDefinedIds.Contains(baseId))
                    {
                        diagnostics.Add(new(
                            DiagnosticSeverity.Warning,
                            "UI012",
                            $"'based on {baseId}' references an id not yet declared earlier in this file.",
                            filePath,
                            lineNo));
                    }
                }

                if (stack.Count == 0)
                    topLevelControlCount++;

                stack.Push(new ControlFrame { TypeName = controlType, StartLine = lineNo });
                continue;
            }

            if (stripped.Equals("end", StringComparison.Ordinal))
            {
                if (stack.Count == 0)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "UI007", "Unexpected 'end' without matching 'begin'.", filePath, lineNo));
                    continue;
                }

                var completed = stack.Pop();

                // Known hang hazard from 07-spike-results.md:
                // "A Picture with a margin inside a StackLayout froze the main thread at 100% CPU."
                if (stack.Count > 0 &&
                    IsShortControlName(completed.TypeName, "Picture") &&
                    IsShortControlName(stack.Peek().TypeName, "StackLayout") &&
                    completed.HasMargin)
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "UI008",
                        "Known 3.29 infinite-layout-loop hazard: a 'Picture' with 'margin' directly inside a 'StackLayout' freezes the client at 100% CPU. Use a spacer Frame instead.",
                        filePath,
                        completed.MarginLine ?? completed.StartLine));
                }

                continue;
            }

            if (stack.Count == 0)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "UI009", $"Unexpected statement outside any control block: '{stripped}'.", filePath, lineNo));
                continue;
            }

            var propMatch = PropertyAssignmentRegex().Match(stripped);
            if (!propMatch.Success)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI010",
                    $"Invalid property syntax '{stripped}'. Missing '=' causes the 3.29 parser to throw 'error: \":\" expected'.",
                    filePath,
                    lineNo));
                continue;
            }

            string propName = propMatch.Groups["prop"].Value;
            string propVal = propMatch.Groups["val"].Value.Trim();

            string controlName = stack.Peek().TypeName;
            if (!KnownProperties.Contains(propName))
            {
                // Custom controls receive their own properties through on_property, so only warn for them.
                bool isCustomControl = !KnownControlTypes.Contains(controlName);
                diagnostics.Add(new(
                    isCustomControl ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error,
                    "UI013",
                    isCustomControl
                        ? $"Unknown property '{propName}' on custom control '{controlName}'. It is passed to the control's property handler; the stock parser does not know it."
                        : $"Unknown property '{propName}' on stock control '{controlName}': the 3.29.3d parser logs \"Unrecognised property\" and the window load fails. Remove the line or set the state from code instead (e.g. ICheckBox.IsChecked, ITextBox.MaxLength).",
                    filePath,
                    lineNo));
            }

            if (!stripped.EndsWith(';'))
            {
                ValidateConstReferences(propVal, declaredConsts, filePath, lineNo, diagnostics);
                ValidateColorSyntax(propVal, IsColorProperty(propName), declaredConsts, filePath, lineNo, diagnostics);
                if (propName.Equals("margin", StringComparison.OrdinalIgnoreCase))
                {
                    stack.Peek().HasMargin = true;
                    stack.Peek().MarginLine = lineNo;
                }
                inMultilineProperty = true;
            }
            else
            {
                string valWithoutSemi = propVal.TrimEnd(';').Trim();
                ValidateConstReferences(valWithoutSemi, declaredConsts, filePath, lineNo, diagnostics);
                ValidateColorSyntax(valWithoutSemi, IsColorProperty(propName), declaredConsts, filePath, lineNo, diagnostics);
                HandleCompletedProperty(stack, topLevelIds, allDefinedIds, propName, valWithoutSemi, filePath, lineNo, knownModAssets, diagnostics);
            }
        }

        if (!sawDefinitions)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "UI004", "Missing required '<DEFINITIONS>' header.", filePath, 1));
        }

        while (stack.Count > 0)
        {
            var unclosed = stack.Pop();
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "UI007",
                $"Unclosed 'begin {unclosed.TypeName}' block (opened on line {unclosed.StartLine}) is missing 'end'.",
                filePath,
                unclosed.StartLine));
        }

        if (sawDefinitions && topLevelControlCount == 0)
        {
            diagnostics.Add(new(DiagnosticSeverity.Warning, "UI014", "UI file defines no top-level controls.", filePath, 1));
        }

        return diagnostics;
    }

    private static void HandleCompletedProperty(
        Stack<ControlFrame> stack,
        HashSet<string> topLevelIds,
        HashSet<string> allDefinedIds,
        string propName,
        string value,
        string? filePath,
        int lineNo,
        IReadOnlySet<string>? knownModAssets,
        List<ValidationDiagnostic> diagnostics)
    {
        var current = stack.Peek();

        if (propName.Equals("id", StringComparison.OrdinalIgnoreCase))
        {
            bool isQuoted = value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''));
            if (isQuoted || value.Contains('"') || value.Contains('\''))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI018",
                    $"Control 'id' must be an unquoted identifier (got {value}). Quoted IDs like 'id = \"foo\";' cause a fatal PoE 3.29 .ui parser error.",
                    filePath,
                    lineNo));
            }

            string id = value.Trim('"', '\'').Trim();
            if (string.IsNullOrWhiteSpace(id))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "UI015", "Control 'id' cannot be empty.", filePath, lineNo));
                return;
            }

            if (!id.StartsWith('$') && (!char.IsAsciiLetter(id[0]) || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI024",
                    $"Control 'id' '{id}' must start with an ASCII letter [A-Za-z] and contain only [A-Za-z0-9_]. Leading underscores or digits fail PoE 3.29's .ui scanner (RuntimeError) and can destroy sibling controls.",
                    filePath,
                    lineNo));
            }

            current.Id = id;
            allDefinedIds.Add(id);

            // Check sibling uniqueness (07-spike-results.md: duplicate sibling id throws uncaught C++ exception!)
            if (stack.Count == 1)
            {
                if (!topLevelIds.Add(id))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "UI016",
                        $"Duplicate top-level control id '{id}'. Duplicate sibling IDs throw an uncaught parser exception and close the 3.29 client.",
                        filePath,
                        lineNo));
                }
            }
            else
            {
                // Peek parent (second element on stack)
                var parent = stack.Skip(1).First();
                if (!parent.ChildIds.Add(id))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "UI016",
                        $"Duplicate sibling control id '{id}' under parent '{parent.Id ?? parent.TypeName}'. Duplicate sibling IDs crash the 3.29 client.",
                        filePath,
                        lineNo));
                }
            }
        }
        else if (propName.Equals("margin", StringComparison.OrdinalIgnoreCase))
        {
            current.HasMargin = true;
            current.MarginLine = lineNo;
        }
        else if (knownModAssets is not null &&
                 (propName.Equals("source", StringComparison.OrdinalIgnoreCase) ||
                  propName.Equals("image", StringComparison.OrdinalIgnoreCase)))
        {
            string assetPath = value.Trim('"').Replace('\\', '/');
            if (assetPath.Contains("/mods/", StringComparison.OrdinalIgnoreCase) ||
                assetPath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
            {
                string lower = assetPath.ToLowerInvariant();
                bool found = knownModAssets.Contains(lower) ||
                             knownModAssets.Contains(lower + ".dds") ||
                             knownModAssets.Contains(lower + ".png");
                if (!found)
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Warning,
                        "UI017",
                        $"Referenced mod asset '{assetPath}' was not found in the mod's payload directory.",
                        filePath,
                        lineNo));
                }
            }
        }
    }

    private static bool IsColorProperty(string propName) =>
        propName.EndsWith("_colour", StringComparison.OrdinalIgnoreCase)
        || propName.EndsWith("_color", StringComparison.OrdinalIgnoreCase)
        || propName.Equals("colour", StringComparison.OrdinalIgnoreCase)
        || propName.Equals("color", StringComparison.OrdinalIgnoreCase);

    private static void ValidateConstReferences(
        string expression,
        HashSet<string> declaredConsts,
        string? filePath,
        int lineNo,
        List<ValidationDiagnostic> diagnostics)
    {
        string unquoted = StripQuotedLiterals(expression);
        foreach (Match match in ConstRefRegex().Matches(unquoted))
        {
            string name = match.Groups["name"].Value;
            if (!declaredConsts.Contains(name))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI021",
                    $"Reference to undeclared const '${name}'. Declare 'const ${name} = ...;' before use.",
                    filePath,
                    lineNo));
            }
        }
    }

    private static void ValidateColorSyntax(
        string value,
        bool isColorProperty,
        HashSet<string> declaredConsts,
        string? filePath,
        int lineNo,
        List<ValidationDiagnostic> diagnostics)
    {
        string unquoted = StripQuotedLiterals(value).Trim();
        if (unquoted.Length == 0)
        {
            return;
        }

        if (isColorProperty && unquoted.StartsWith('#'))
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "UI023",
                $"CSS hex color '{unquoted}' is not valid in PoE 3.29 .ui files; use rgb( r, g, b ), argb( a, r, g, b ), or Colours.<Name>.",
                filePath,
                lineNo));
            return;
        }

        if (InvalidRgbaFuncRegex().IsMatch(unquoted))
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "UI023",
                $"Color function 'rgba(...)' is not valid in PoE 3.29 .ui files (throws native RuntimeError); use 'argb( a, r, g, b )' or 'rgb( r, g, b )' instead (found '{unquoted}').",
                filePath,
                lineNo));
            return;
        }

        // Detect unclosed rgb( or argb( calls
        int rgbIdx = unquoted.IndexOf("rgb(", StringComparison.OrdinalIgnoreCase);
        if (rgbIdx >= 0 && unquoted.IndexOf(')', rgbIdx) < 0)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "UI023",
                $"Unclosed rgb()/argb() color expression: '{unquoted}'.",
                filePath,
                lineNo));
            return;
        }

        foreach (Match match in ColorFuncRegex().Matches(unquoted))
        {
            string fn = match.Groups["fn"].Value.ToLowerInvariant();
            int expectedArgs = fn == "argb" ? 4 : 3;
            string rawArgs = match.Groups["args"].Value;
            string[] parts = rawArgs.Split(',', StringSplitOptions.TrimEntries);

            if (parts.Length != expectedArgs || parts.Any(string.IsNullOrEmpty))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI023",
                    $"Invalid {fn}() call '{match.Value}': expected {expectedArgs} channel arguments (0..255).",
                    filePath,
                    lineNo));
                continue;
            }

            foreach (string part in parts)
            {
                if (part.StartsWith('$'))
                {
                    if (!declaredConsts.Contains(part[1..]))
                    {
                        // UI021 already reported by ValidateConstReferences; skip duplicate color error.
                    }
                    continue;
                }

                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int channel) || channel < 0 || channel > 255)
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "UI023",
                        $"Invalid {fn}() channel '{part}' in '{match.Value}': expected integer in range 0..255.",
                        filePath,
                        lineNo));
                }
            }
        }
    }

    private static string StripQuotedLiterals(string input)
    {
        if (!input.Contains('"'))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        bool inQuotes = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"' && (i == 0 || input[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
                sb.Append(' ');
                continue;
            }

            if (!inQuotes)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool HasBareLf(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeBomlessUtf16Le(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4 || (bytes.Length & 1) != 0)
        {
            return false;
        }

        int samplePairs = Math.Min(bytes.Length / 2, 32);
        int asciiPairs = 0;
        for (int i = 0; i < samplePairs; i++)
        {
            byte lo = bytes[i * 2];
            byte hi = bytes[(i * 2) + 1];
            if (hi == 0 && (lo is >= 0x09 and <= 0x7E))
            {
                asciiPairs++;
            }
        }

        return asciiPairs >= Math.Max(2, samplePairs / 2);
    }

    private static bool IsShortControlName(string controlType, string expectedShort)
    {
        int sep = controlType.LastIndexOf("::", StringComparison.Ordinal);
        string shortName = sep >= 0 ? controlType[(sep + 2)..] : controlType;
        return shortName.Equals(expectedShort, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripLineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
                inQuotes = !inQuotes;
            else if (!inQuotes && line[i] == '/' && line[i + 1] == '/')
                return line[..i];
        }
        return line;
    }
}
