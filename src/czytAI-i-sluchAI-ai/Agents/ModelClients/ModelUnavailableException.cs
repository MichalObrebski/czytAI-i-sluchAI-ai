namespace czytAI_i_sluchAI_ai.Agents.ModelClients;

/// <summary>
/// Thrown by a model client when the model cannot answer for now (rate limit, outage, or a
/// model the API does not offer), so the caller may try another model instead.
/// </summary>
public sealed class ModelUnavailableException : Exception
{
    public ModelUnavailableException(string message, TimeSpan retryAfter)
        : base(message)
    {
        RetryAfter = retryAfter;
    }

    /// <summary>How long to leave the model alone before trying it again.</summary>
    public TimeSpan RetryAfter { get; }
}
