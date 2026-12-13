using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>One appended <c>WorldAreas</c> row as the area digest sees it.</summary>
/// <param name="RowIndex">Row index in the merged table.</param>
/// <param name="Id">The row's <c>Id</c>.</param>
/// <param name="Hash16">The row's <c>HASH16</c>.</param>
/// <param name="CopyOf">The <c>Id</c> of the stock row it was cloned from, or empty.</param>
/// <param name="Overrides">The columns the patch set, other than <c>Id</c>, <c>Name</c> and <c>HASH16</c>, each with the
/// value written to the row in the form of <see cref="AreaRowsDigest.Text(bool)"/> and its overloads.</param>
public sealed record AreaRow(int RowIndex, string Id, ushort Hash16, string CopyOf, IReadOnlyDictionary<string, string> Overrides);

/// <summary>
/// SHA-256 over the appended <c>WorldAreas</c> rows (row index, Id, HASH16, the stock area it copies, sorted overrides).
/// A server computes the same digest from its mod areas, so a client whose new areas differ is told apart from one
/// whose other mod content differs. The server side must keep <see cref="CanonicalText"/> byte for byte the same.
/// </summary>
public static class AreaRowsDigest
{
    private static readonly HashSet<string> NotOverrides = new(StringComparer.OrdinalIgnoreCase) { "Id", "Name", "HASH16" };

    /// <summary>Whether a field of an append entry counts as an override (all but <c>Id</c>, <c>Name</c> and <c>HASH16</c>).</summary>
    public static bool IsOverride(string field) => !NotOverrides.Contains(field);

    /// <summary>Lower-case hex SHA-256 of <see cref="CanonicalText"/>, or null when there are no rows.</summary>
    public static string? Compute(IEnumerable<AreaRow> rows)
    {
        string text = CanonicalText(rows);
        return text.Length == 0 ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// One line per row in row order: <c>rowIndex \t Id \t HASH16 \t copyOf \t overrides \n</c>; <c>copyOf</c> is
    /// lower-cased, overrides are <c>name=value</c> joined by <c>;</c>, names lower-cased and sorted ordinally.
    /// </summary>
    public static string CanonicalText(IEnumerable<AreaRow> rows)
    {
        var text = new StringBuilder();
        foreach (AreaRow row in rows.OrderBy(r => r.RowIndex))
        {
            string overrides = string.Join(';', row.Overrides
                .Select(o => (Name: o.Key.ToLowerInvariant(), o.Value))
                .OrderBy(o => o.Name, StringComparer.Ordinal)
                .Select(o => $"{o.Name}={o.Value}"));
            text.Append(CultureInfo.InvariantCulture,
                $"{row.RowIndex}\t{row.Id}\t{row.Hash16}\t{row.CopyOf.ToLowerInvariant()}\t{overrides}\n");
        }

        return text.ToString();
    }

    /// <summary>A bool column's value: <c>true</c> or <c>false</c>.</summary>
    public static string Text(bool value) => value ? "true" : "false";

    /// <summary>An integer column's value, in decimal.</summary>
    public static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>An unsigned integer column's value, in decimal.</summary>
    public static string Text(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>An f32 column's value, in its shortest round-trip form (<c>1.1</c>, however the patch spelled it).</summary>
    public static string Text(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>An f64 column's value, in its shortest round-trip form.</summary>
    public static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>A string column's value, JSON-quoted.</summary>
    public static string Text(string value) => JsonSerializer.Serialize(value);
}
