using System.Text.Json;

namespace Launcher.Core;

/// <summary>A chat command declared by a mod in its <c>mod.json</c> or repository index.</summary>
public sealed record ModCommand(string Command, string Description = "", string Category = "", string Scope = "");

/// <summary>Parses, combines, and filters optional <c>commands</c> metadata from mod manifests and repository indexes.</summary>
public static class ModCommandParser
{
    public const int MaxCommands = 256;
    public const int MaxCommandLength = 128;
    public const int MaxDescriptionLength = 500;
    public const int MaxMetadataLength = 64;

    /// <summary>Reads an optional <c>commands</c> JSON array (accepting object entries or plain string shorthands).
    /// Caps at <see cref="MaxCommands"/>, enforces length/control-character safety, ignores malformed entries, and returns an empty list when absent.</summary>
    public static IReadOnlyList<ModCommand> Read(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Array) return [];
        var result = new List<ModCommand>();
        foreach (var entry in field.EnumerateArray().Take(1024))
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                string cmd = SanitizeCommand(entry.GetString());
                if (cmd.Length > 0) result.Add(new ModCommand(cmd));
            }
            else if (entry.ValueKind == JsonValueKind.Object)
            {
                string cmd = SanitizeCommand(ReadText(entry, "command"));
                if (cmd.Length == 0) continue;
                result.Add(new ModCommand(
                    cmd,
                    ClampText(ReadText(entry, "description"), MaxDescriptionLength),
                    ClampText(ReadText(entry, "category"), MaxMetadataLength),
                    ClampText(ReadText(entry, "scope"), MaxMetadataLength)));
            }
            if (result.Count >= MaxCommands) break;
        }
        return result;
    }

    internal static bool IsValidCommandText(string? text) =>
        text is { Length: > 0 and <= MaxCommandLength }
        && !string.IsNullOrWhiteSpace(text)
        && !text.Any(char.IsControl);

    static string SanitizeCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxCommandLength || trimmed.Any(char.IsControl))
            return "";
        return trimmed;
    }

    static string ClampText(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string trimmed = text.Trim();
        if (trimmed.Length <= maxLength) return trimmed;
        int cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1])) cut--;
        return trimmed[..cut];
    }

    /// <summary>Case-insensitive search across command, description, category, and scope, with optional exact category filter.</summary>
    public static IReadOnlyList<ModCommand> Filter(IReadOnlyList<ModCommand> commands, string query, string? category = null)
    {
        if (commands.Count == 0) return [];
        string q = (query ?? "").Trim();
        string? cat = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        if (q.Length == 0 && cat is null) return commands;
        var matches = new List<ModCommand>(commands.Count);
        foreach (var cmd in commands)
        {
            if (cat is not null && !string.Equals(cmd.Category.Trim(), cat, StringComparison.OrdinalIgnoreCase)) continue;
            if (q.Length > 0 && !MatchesQuery(cmd, q)) continue;
            matches.Add(cmd);
        }
        return matches;
    }

    /// <summary>Returns distinct non-empty command categories sorted case-insensitively.</summary>
    public static IReadOnlyList<string> Categories(IReadOnlyList<ModCommand> commands) =>
        commands.Select(c => c.Category.Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>Combines installed and repository-listed commands without duplicates, enriching empty metadata fields when possible.</summary>
    public static IReadOnlyList<ModCommand> Combine(IReadOnlyList<ModCommand>? installed, IReadOnlyList<ModCommand>? listing)
    {
        if (installed is not { Count: > 0 } && listing is not { Count: > 0 }) return [];
        var result = new List<ModCommand>();
        var byCommand = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddRange(IReadOnlyList<ModCommand>? items)
        {
            if (items is null) return;
            foreach (var item in items)
            {
                string command = SanitizeCommand(item.Command);
                if (command.Length == 0) continue;
                string desc = ClampText(item.Description, MaxDescriptionLength);
                string cat = ClampText(item.Category, MaxMetadataLength);
                string scope = ClampText(item.Scope, MaxMetadataLength);
                if (byCommand.TryGetValue(command, out int index))
                {
                    var existing = result[index];
                    result[index] = existing with
                    {
                        Description = existing.Description.Length > 0 ? existing.Description : desc,
                        Category = existing.Category.Length > 0 ? existing.Category : cat,
                        Scope = existing.Scope.Length > 0 ? existing.Scope : scope,
                    };
                    continue;
                }
                if (result.Count >= MaxCommands) return;
                byCommand[command] = result.Count;
                result.Add(new ModCommand(command, desc, cat, scope));
            }
        }
        AddRange(installed);
        AddRange(listing);
        return result;
    }

    static bool MatchesQuery(ModCommand cmd, string query) =>
        cmd.Command.Contains(query, StringComparison.OrdinalIgnoreCase)
        || cmd.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
        || cmd.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
        || cmd.Scope.Contains(query, StringComparison.OrdinalIgnoreCase);

    static string ReadText(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString()?.Trim() ?? "" : "";
        }
        return "";
    }
}
