using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using czytAI_i_sluchAI_ai.Agents;

namespace czytAI_i_sluchAI_ai.Mcp;

/// <summary>
/// Exposes the agent's tools over MCP (Model Context Protocol), so external clients such as
/// Claude Desktop or VS Code can call them.
/// </summary>
/// <remarks>
/// The tools are not registered with MCP one by one: every <see cref="IAgentTool"/> in the
/// container is listed and callable, so a tool registered for the agent is also available
/// over MCP. The transport (stdio, HTTP) is chosen separately, where the server is built.
/// </remarks>
public static class AgentToolsMcpServerBuilderExtensions
{
    public static IMcpServerBuilder WithAgentTools(this IMcpServerBuilder builder) =>
        builder
            .WithListToolsHandler((request, _) =>
                ValueTask.FromResult(new ListToolsResult
                {
                    Tools = GetTools(request.Services).Select(ToProtocolTool).ToList(),
                }))
            .WithCallToolHandler(CallToolAsync);

    private static IEnumerable<IAgentTool> GetTools(IServiceProvider? services) =>
        services?.GetServices<IAgentTool>() ?? throw new InvalidOperationException("The MCP request has no service provider.");

    /// <summary>Describes a tool in MCP terms; the parameter schema is the same JSON Schema the model gets.</summary>
    private static Tool ToProtocolTool(IAgentTool tool) => new()
    {
        Name = tool.Name,
        Title = tool.Hints.Title,
        Description = tool.Description,
        InputSchema = JsonSerializer.SerializeToElement(tool.ParametersSchema),
        Annotations = new ToolAnnotations
        {
            Title = tool.Hints.Title,
            ReadOnlyHint = tool.Hints.ReadOnly,
            // MCP assumes a tool that writes may destroy data; none of these tools do.
            DestructiveHint = tool.Hints.ReadOnly ? null : false,
            OpenWorldHint = tool.Hints.OpenWorld,
        },
    };

    private static async ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        string name = request.Params?.Name ?? string.Empty;
        var tool = GetTools(request.Services).FirstOrDefault(t => t.Name == name)
            ?? throw new McpProtocolException($"Unknown tool: '{name}'.", McpErrorCode.InvalidParams);

        // Tools read their arguments from one JSON object, the same shape the model sends.
        var arguments = JsonSerializer.SerializeToElement(
            request.Params?.Arguments ?? new Dictionary<string, JsonElement>());

        try
        {
            string result = await tool.ExecuteAsync(arguments, cancellationToken);
            return TextResult(result, isError: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failing tool (tools throw on bad arguments too) is reported as a tool error
            // rather than a protocol error, so the client's model sees the message and can react.
            request.Services?.GetService<ILoggerFactory>()?
                .CreateLogger(typeof(AgentToolsMcpServerBuilderExtensions))
                .LogWarning(ex, "MCP tool {Tool} failed.", name);
            return TextResult($"Tool execution error: {ex.Message}", isError: true);
        }
    }

    private static CallToolResult TextResult(string text, bool isError) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        IsError = isError,
    };
}
