using System.Collections.Concurrent;
using System.Net.Http;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Core.Agents;

/// <summary>
/// Agent backed by a cloud model. The API is not fixed: it is whatever
/// <see cref="IChatModelClient"/> adapter is passed in.
/// </summary>
public sealed class CloudAgent : Agent {
    public static readonly IReadOnlyList<string> Models =
    [
        "gemini-3.5-flash-lite",
        "gemini-3.1-flash-lite",
        "gemini-2.5-flash-lite",
        "gemini-3-flash-preview",
    ];

    private readonly IChatModelClient _client;
    private readonly ILogger<CloudAgent> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.Ordinal);
    private string _lastWorkingModel = Models[0];

    public CloudAgent(
        IChatModelClient client,
        Func<IReadOnlyList<IAgentTool>> toolSource,
        ISystemPromptProvider systemPrompt,
        ILogger<CloudAgent>? logger = null)
        : base(toolSource, systemPrompt) {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? NullLogger<CloudAgent>.Instance;
    }

    public CloudAgent(
        IChatModelClient client,
        IEnumerable<IAgentTool> staticTools,
        ISoundtrackEnvironment? environment,
        ISystemPromptProvider systemPrompt,
        ILogger<CloudAgent>? logger = null)
        : base(staticTools, environment, systemPrompt) {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? NullLogger<CloudAgent>.Instance;
    }

    public CloudAgent(
        IChatModelClient client,
        IEnumerable<IAgentTool> tools,
        ISystemPromptProvider systemPrompt,
        ILogger<CloudAgent>? logger = null)
        : base(tools, systemPrompt) {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? NullLogger<CloudAgent>.Instance;
    }

    public override string Description => $"cloud model {Models[0]} ({_client.ProviderName}, {Models.Count - 1} fallback models)";

    protected override async Task<AgentMessage> CompleteAsync(
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> activeTools,
        CancellationToken cancellationToken) {
        string? lastError = null;
        foreach (string model in OrderModelsToTry()) {
            try {
                AgentMessage reply = await _client.CompleteAsync(model, conversation, activeTools, cancellationToken);
                _cooldownUntil.TryRemove(model, out _);
                _lastWorkingModel = model;
                return reply;
            }
            catch (ModelUnavailableException ex) {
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

    private List<string> OrderModelsToTry() {
        var ordered = Models.OrderBy(model => model == _lastWorkingModel ? 0 : 1).ToList();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var ready = ordered.Where(model => !_cooldownUntil.TryGetValue(model, out DateTimeOffset until) || until <= now).ToList();
        return ready.Count > 0
            ? ready
            : [.. ordered.OrderBy(model => _cooldownUntil.GetValueOrDefault(model, DateTimeOffset.MinValue))];
    }
}
