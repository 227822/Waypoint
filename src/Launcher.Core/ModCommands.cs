using System.Text.Json;

namespace Launcher.Core;

/// <summary>A chat command declared by a mod in its <c>mod.json</c> or repository index.</summary>
public sealed record ModCommand(string Command, string Description = "", string Category = "", string Scope = "");

/// <summary>Parses, combines, and filters optional <c>commands</c> metadata from mod manifests and repository indexes.</summary>
public static class ModCommandParser
{
    public const int MaxCommands = 256;

    /// <summary>Reads an optional <c>commands</c> JSON array (accepting object entries or plain string shorthands).
    /// Caps at <see cref="MaxCommands"/>, ignores malformed entries, and returns an empty list when absent.</summary>
    public static IReadOnlyList<ModCommand> Read(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Array) return [];
        var result = new List<ModCommand>();
        foreach (var entry in field.EnumerateArray().Take(1024))
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                string cmd = entry.GetString()?.Trim() ?? "";
                if (cmd.Length > 0) result.Add(new ModCommand(cmd));
            }
            else if (entry.ValueKind == JsonValueKind.Object)
            {
                string cmd = ReadText(entry, "command");
                if (cmd.Length == 0) continue;
                result.Add(new ModCommand(
                    cmd,
                    ReadText(entry, "description"),
                    ReadText(entry, "category"),
                    ReadText(entry, "scope")));
            }
            if (result.Count >= MaxCommands) break;
        }
        return result;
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
                string command = item.Command?.Trim() ?? "";
                if (command.Length == 0) continue;
                if (byCommand.TryGetValue(command, out int index))
                {
                    var existing = result[index];
                    result[index] = existing with
                    {
                        Description = existing.Description.Length > 0 ? existing.Description : item.Description?.Trim() ?? "",
                        Category = existing.Category.Length > 0 ? existing.Category : item.Category?.Trim() ?? "",
                        Scope = existing.Scope.Length > 0 ? existing.Scope : item.Scope?.Trim() ?? "",
                    };
                    continue;
                }
                if (result.Count >= MaxCommands) return;
                byCommand[command] = result.Count;
                result.Add(new ModCommand(
                    command,
                    item.Description?.Trim() ?? "",
                    item.Category?.Trim() ?? "",
                    item.Scope?.Trim() ?? ""));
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
