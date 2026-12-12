using System.Text.Json;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Reads tool arguments sent by the model. A missing argument, or one of the wrong type,
/// reads as null, so each tool only decides what to do when a value is absent.
/// </summary>
internal static class ToolArguments
{
    /// <summary>Trimmed text value; null when missing, not a string, or blank.</summary>
    public static string? GetString(this JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString()?.Trim() is { Length: > 0 } text
            ? text
            : null;

    public static float? GetFloat(this JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out float number)
            ? number
            : null;

    public static int? GetInt(this JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number
            : null;

    /// <summary>Non-blank strings of an array argument; null when there are none.</summary>
    public static List<string>? GetStringList(this JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var items = value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()?.Trim())
            .OfType<string>()
            .Where(text => text.Length > 0)
            .ToList();

        return items.Count > 0 ? items : null;
    }
}
