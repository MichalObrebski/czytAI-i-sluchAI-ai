using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using czytAI_i_sluchAI_ai.Agents.Prompts;
using czytAI_i_sluchAI_ai.Services.ScreenText;

namespace czytAI_i_sluchAI_ai.Mcp;

/// <summary>
/// MCP prompt that hands the screen's text to the client's model as a user message.
/// </summary>
/// <remarks>
/// A prompt is chosen by the user in the MCP client (e.g. a slash command), so the screen is
/// read when the user asks for it, not when the model decides to. The message carries only
/// the screen text; what to do with it is left to the user and the client's model.
/// </remarks>
[McpServerPromptType]
public sealed class ScreenTextMcpPrompt
{
    [McpServerPrompt(Name = "screen_text", Title = "Text on my screen")]
    [Description("Reads the text visible on the primary monitor with OCR and adds it to the conversation.")]
    public static async Task<GetPromptResult> GetScreenTextAsync(
        IScreenTextReader reader,
        CancellationToken cancellationToken)
    {
        string screenText;
        try
        {
            screenText = await reader.ReadAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // McpException keeps the message; other exceptions reach the client as a generic error.
            throw new McpException($"Could not read the screen: {ex.Message}", ex);
        }

        return new GetPromptResult
        {
            Description = "Text currently visible on the user's screen.",
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock { Text = ScreenTextMessage.FromUser(screenText) },
                },
            ],
        };
    }
}
