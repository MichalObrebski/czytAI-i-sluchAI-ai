using System.Text.Json;

namespace CzytAI.PdfReader.Tools;

/// <summary>
/// Reads tool arguments sent by the model. A missing argument, or one of the wrong type,
/// reads as null, so each tool only decides what to do when a value is absent.
/// </summary>
internal static class ToolArguments {
    public static int? GetInt(this JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number
            : null;
}
