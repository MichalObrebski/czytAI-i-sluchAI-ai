namespace czytAI_i_sluchAI_ai.Services.ScreenText;

/// <summary>
/// Extracts the text visible on the screen. Only extraction: how the text reaches a model
/// (a message in the window, an MCP prompt, a tool result) is decided by the caller,
/// see <see cref="Agents.Prompts.ScreenTextMessage"/>.
/// </summary>
public interface IScreenTextReader
{
    /// <summary>
    /// Returns the screen's text, trimmed; empty when no readable text was found.
    /// Throws when the screen cannot be read at all (e.g. missing OCR data).
    /// </summary>
    Task<string> ReadAsync(CancellationToken cancellationToken);
}
