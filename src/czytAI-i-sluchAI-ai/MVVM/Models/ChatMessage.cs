namespace czytAI_i_sluchAI_ai.MVVM.Models;

public enum ChatMessageRole
{
    User,
    Assistant,
    System,
    Error
}

/// <summary>
/// Represents a single entry in the Chat tab (distinct from technical debug logs).
/// </summary>
public sealed record ChatMessage(
    ChatMessageRole Role,
    string Content,
    DateTime Timestamp,
    string? Subtitle = null)
{
    public string FormattedTime => Timestamp.ToString("HH:mm");

    public string HeaderLabel => !string.IsNullOrWhiteSpace(Subtitle)
        ? Subtitle!
        : Role switch
        {
            ChatMessageRole.User => "You",
            ChatMessageRole.Assistant => "Curator",
            ChatMessageRole.Error => "Error",
            _ => "System"
        };

    public bool IsUser => Role == ChatMessageRole.User;
    public bool IsAssistant => Role == ChatMessageRole.Assistant;
    public bool IsSystem => Role == ChatMessageRole.System;
    public bool IsError => Role == ChatMessageRole.Error;
}
