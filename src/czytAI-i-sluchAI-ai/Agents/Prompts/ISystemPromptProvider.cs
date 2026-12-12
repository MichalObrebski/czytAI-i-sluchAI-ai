namespace czytAI_i_sluchAI_ai.Agents.Prompts;

/// <summary>
/// Supplies the system prompt. Asked again for every user prompt, so the prompt can include
/// information that changes while the app runs.
/// </summary>
public interface ISystemPromptProvider
{
    string GetSystemPrompt();
}
