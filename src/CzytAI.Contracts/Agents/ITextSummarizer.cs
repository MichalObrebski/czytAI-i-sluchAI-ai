namespace CzytAI.Contracts.Agents;

/// <summary>
/// Summarizes text using a model without exposing model-client details to domain services.
/// </summary>
public interface ITextSummarizer {
    Task<string?> SummarizeAsync(string systemInstruction, string userText, CancellationToken cancellationToken);
}
