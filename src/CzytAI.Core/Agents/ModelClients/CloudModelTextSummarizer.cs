using CzytAI.Contracts.Agents;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Core.Agents.ModelClients;

/// <summary>
/// Summarizes text using an <see cref="IChatModelClient"/> across configured fallback models,
/// keeping domain services decoupled from <see cref="CloudAgent"/> and model wire details.
/// </summary>
public sealed class CloudModelTextSummarizer : ITextSummarizer {
    private readonly IChatModelClient _client;
    private readonly IReadOnlyList<string> _models;
    private readonly ILogger<CloudModelTextSummarizer> _logger;

    public CloudModelTextSummarizer(
        IChatModelClient client,
        IReadOnlyList<string>? models = null,
        ILogger<CloudModelTextSummarizer>? logger = null) {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _models = models is { Count: > 0 } ? models : CloudAgent.Models;
        _logger = logger ?? NullLogger<CloudModelTextSummarizer>.Instance;
    }

    public async Task<string?> SummarizeAsync(
        string systemInstruction,
        string userText,
        CancellationToken cancellationToken) {
        var conversation = new List<AgentMessage>
        {
            AgentMessage.System(systemInstruction),
            AgentMessage.User(userText),
        };

        foreach (string model in _models) {
            try {
                AgentMessage reply = await _client.CompleteAsync(model, conversation, tools: [], cancellationToken);
                if (!string.IsNullOrWhiteSpace(reply.Content)) {
                    return reply.Content.Trim();
                }
            }
            catch (ModelUnavailableException) {
                // Try next fallback model.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            }
            catch (Exception ex) {
                _logger.LogWarning(ex, "Failed to summarize text with {Provider} model '{Model}'.", _client.ProviderName, model);
                break;
            }
        }

        return null;
    }
}
