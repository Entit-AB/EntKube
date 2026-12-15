using System.Text.Json.Nodes;

using EntKube.ApiClient;
namespace EntKube.Mcp;

/// <summary>
/// How much an agent is trusted with, in the order it is granted. A server started with a
/// ceiling shows every tool at or below it and nothing above.
/// </summary>
public enum AgentTier
{
    /// <summary>Answers a question and changes nothing. Shown by default.</summary>
    Read = 0,

    /// <summary>Changes something that can be changed back: a sync, a restart, a power action.
    /// Shown with <c>--allow-write</c>.</summary>
    Write = 1,

    /// <summary>Loses data, or changes what a customer is invoiced. Shown with
    /// <c>--allow-destructive</c>, and every call must name its target twice.</summary>
    Destructive = 2,
}

/// <summary>One MCP tool: its schema, how much trust it needs, and how to run it.</summary>
public sealed record McpTool
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    public required JsonObject InputSchema { get; init; }

    /// <summary>The tier a server must be started at before this tool is shown.</summary>
    public required AgentTier Tier { get; init; }

    /// <summary>
    /// For a destructive tool, the argument whose value the <c>confirm</c> argument must repeat —
    /// the target's id. Null for every other tool, and for a destructive one whose route has no
    /// target, where <c>confirm</c> must repeat the operationId instead.
    /// </summary>
    public string? ConfirmArgument { get; init; }

    /// <summary>The API operation this tool was built from, which decides what confirms it.</summary>
    public required ApiOperation Operation { get; init; }

    public required Func<EntKubeApiClient, JsonObject?, CancellationToken, Task<ApiResult>> Handler { get; init; }
}
