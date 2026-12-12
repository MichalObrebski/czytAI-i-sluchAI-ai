using System.Text.Json;
using czytAI_i_sluchAI_ai.Agents.Prompts;
using czytAI_i_sluchAI_ai.Services.ScreenText;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Lets the model read the screen on its own. Registered only for the MCP server: the window's
/// agent gets the screen text in the user's message instead, and MCP clients also have the
/// <c>screen_text</c> prompt (see <see cref="Mcp.ScreenTextMcpPrompt"/>).
/// </summary>
public sealed class ReadScreenTextTool : IAgentTool
{
    private readonly IScreenTextReader _reader;

    public ReadScreenTextTool(IScreenTextReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
    }

    public string Name => "read_screen_text";

    public string Description => "Takes a screenshot of the primary monitor, extracts all visible text using OCR, and returns it.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new { },
        required = Array.Empty<string>()
    };

    // Read-only and local, but note that the text of the whole screen goes to the caller.
    public AgentToolHints Hints { get; } = new("Read text on screen", ReadOnly: true, OpenWorld: false);

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        string screenText = await _reader.ReadAsync(cancellationToken);
        return ScreenTextMessage.AsToolResult(screenText);
    }
}
