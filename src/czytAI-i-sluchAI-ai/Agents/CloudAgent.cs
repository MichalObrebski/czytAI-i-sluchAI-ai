using System.Collections.Concurrent;
using System.Net.Http;
using czytAI_i_sluchAI_ai.Agents.Messages;
using czytAI_i_sluchAI_ai.Agents.ModelClients;
using czytAI_i_sluchAI_ai.Agents.Prompts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Agents;

/// <summary>
/// Agent backed by a cloud model. The API is not fixed: it is whatever
/// <see cref="IChatModelClient"/> adapter is passed in.
/// </summary>
/// <remarks>
/// When a model is unavailable (for example, its free-tier rate limit is used up), the next
/// model in <see cref="Models"/> takes over, and the unavailable one is skipped until its
/// cooldown ends.
/// </remarks>
public sealed class CloudAgent : Agent
{
    /// <summary>
    /// Models to use, the preferred one first; the rest are fallbacks. Editing this list
    /// switches the cloud model. The names must be ones the adapter's API knows, so switching
    /// to another API usually means changing them too.
    /// </summary>
    public static readonly IReadOnlyList<string> Models =
    [
        "gemini-3.5-flash-lite",  // 15 RPM / 250K TPM / 500 RPD
        "gemini-3.1-flash-lite",  // 15 RPM / 250K TPM / 500 RPD
        "gemini-2.5-flash-lite",  // 10 RPM / 250K TPM / 20 RPD
        "gemini-3-flash-preview", // 5 RPM / 250K TPM / 20 RPD
    ];

    private readonly IChatModelClient _client;
    private readonly ILogger<CloudAgent> _logger;

    // When each unavailable model may be tried again.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.Ordinal);

    // The model that answered last is tried first, so all steps of one prompt use the same
    // model when possible (Gemini's thought signatures belong to the model that made them).
    private string _lastWorkingModel = Models[0];

    public CloudAgent(
        IChatModelClient client,
        IEnumerable<IAgentTool> tools,
        ISystemPromptProvider systemPrompt,
        ILogger<CloudAgent>? logger = null)
        : base(tools, systemPrompt)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? NullLogger<CloudAgent>.Instance;
    }

    public override string Description => $"cloud model {Models[0]} ({_client.ProviderName}, {Models.Count - 1} fallback models)";

    protected override async Task<AgentMessage> CompleteAsync(IReadOnlyList<AgentMessage> conversation, CancellationToken cancellationToken)
    {
        string? lastError = null;
        foreach (string model in OrderModelsToTry())
        {
            try
            {
                var reply = await _client.CompleteAsync(model, conversation, Tools, cancellationToken);
                _cooldownUntil.TryRemove(model, out _);
                _lastWorkingModel = model;
                return reply;
            }
            catch (ModelUnavailableException ex)
            {
                _cooldownUntil[model] = DateTimeOffset.UtcNow + ex.RetryAfter;
                lastError = ex.Message;
                _logger.LogWarning(
                    "{Provider}: model '{Model}' unavailable; cooling down for {Seconds}s and trying the next model. {Error}",
                    _client.ProviderName,
                    model,
                    (int)ex.RetryAfter.TotalSeconds,
                    ex.Message);
            }
        }

        throw new HttpRequestException($"All configured {_client.ProviderName} models failed or are rate-limited. Last error: {lastError}");
    }

    /// <summary>
    /// The last working model first, then the rest in their configured order, leaving out
    /// models on cooldown. If all are on cooldown, the one whose cooldown ends first goes first.
    /// </summary>
    private List<string> OrderModelsToTry()
    {
        var ordered = Models.OrderBy(model => model == _lastWorkingModel ? 0 : 1).ToList();

        var now = DateTimeOffset.UtcNow;
        var ready = ordered.Where(model => !_cooldownUntil.TryGetValue(model, out var until) || until <= now).ToList();
        return ready.Count > 0
            ? ready
            : ordered.OrderBy(model => _cooldownUntil.GetValueOrDefault(model, DateTimeOffset.MinValue)).ToList();
    }
}
