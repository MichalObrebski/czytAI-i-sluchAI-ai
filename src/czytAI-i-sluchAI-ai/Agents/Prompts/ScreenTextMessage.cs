namespace czytAI_i_sluchAI_ai.Agents.Prompts;

/// <summary>
/// Turns extracted screen text into text for a model: the same shape whether it arrives in the
/// window's message, an MCP prompt or the MCP tool result. Extraction itself is
/// <see cref="Services.ScreenText.IScreenTextReader"/>.
/// </summary>
/// <remarks>
/// The text sits between <c>&lt;screen_text&gt;</c> tags, which the system prompt names, so the
/// model can tell the material being read apart from the user's request and treat it as data.
/// </remarks>
public static class ScreenTextMessage
{
    // A full screen of text can be very long; the limit keeps the model's context small.
    private const int MaxTextLength = 2500;

    /// <summary>Screen text as the user hands it over: in the window's message and the MCP prompt.</summary>
    public static string FromUser(string screenText) =>
        $"Text currently visible on my screen (read by OCR):\n{Block(screenText)}";

    /// <summary>Screen text as a tool result, describing the user's screen.</summary>
    public static string AsToolResult(string screenText) =>
        $"Text currently visible on the user's screen (read by OCR):\n{Block(screenText)}";

    private static string Block(string screenText)
    {
        string text = screenText.Trim();
        if (text.Length == 0)
        {
            return "<screen_text>\n[No readable text was found on the screen.]\n</screen_text>";
        }

        if (text.Length > MaxTextLength)
        {
            text = text[..MaxTextLength] + "\n...[Text truncated for length]";
        }

        return $"<screen_text>\n{text}\n</screen_text>";
    }
}
