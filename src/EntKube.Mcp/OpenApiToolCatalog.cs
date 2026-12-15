using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using EntKube.ApiClient;
namespace EntKube.Mcp;

/// <summary>
/// Builds the MCP server's tools out of the API's own OpenAPI document.
///
/// <para>The tools used to be written by hand, one per route, and every new endpoint meant
/// writing it a second time here — which is how the server came to reach 17 of the API's 23
/// routes without anyone noticing. Now the document is the only description: each operation
/// becomes a tool named after its operationId, explained by its summary and description, taking
/// its parameters as arguments, and shown only at the tier the API declares for it.</para>
///
/// <para>⚠️ The tier is read from <c>x-entkube-agent-tier</c> and never guessed. An operation
/// without one is left out: guessing "read" for a GET would be right, but the same guess for a
/// POST would hand a model a write nobody classified.</para>
/// </summary>
public static partial class OpenApiToolCatalog
{
    public const string ConfirmArgumentName = "confirm";

    /// <summary>Every tool the document describes, at every tier an agent can be given.</summary>
    public static IReadOnlyList<McpTool> FromDocument(JsonObject document)
    {
        List<(ApiOperation Operation, AgentTier Tier)> exposed =
            [.. ApiOperationCatalog.FromDocument(document)
                .Select(o => (Operation: o, Tier: AgentTierOf(o.Tier)))
                .Where(e => e.Tier is not null)
                .Select(e => (e.Operation, e.Tier!.Value))];

        // A description that names another operation names it the way the API does
        // (`ListClusters`). A model can only call the tool, so every such name is rewritten to
        // the tool's — but only for operations that ARE tools, or the rewrite would point a
        // model at something it cannot call.
        Dictionary<string, string> toolNames = exposed
            .Select(e => e.Operation.OperationId)
            .Distinct()
            .ToDictionary(id => id, ToolName);

        return [.. exposed.Select(e => BuildTool(e.Operation, e.Tier, toolNames))];
    }

    /// <summary>
    /// The tier an agent needs for an operation, or null when no agent may use it — because the
    /// API says so, or because it does not say.
    /// </summary>
    private static AgentTier? AgentTierOf(OperationTier? tier) => tier switch
    {
        OperationTier.Read => AgentTier.Read,
        OperationTier.Write => AgentTier.Write,
        OperationTier.Destructive => AgentTier.Destructive,
        _ => null,
    };

    /// <summary><c>ListClusterComponents</c> becomes <c>entkube_list_cluster_components</c>.</summary>
    public static string ToolName(string operationId) =>
        "entkube_" + WordBoundary().Replace(operationId, "_").ToLowerInvariant();

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordBoundary();

    [GeneratedRegex("`([A-Za-z][A-Za-z0-9]*)`")]
    private static partial Regex BacktickedName();

    private static McpTool BuildTool(ApiOperation operation, AgentTier tier, Dictionary<string, string> toolNames)
    {
        string name = toolNames[operation.OperationId];

        // ── The description: what the API says about this operation, in the tool vocabulary ──

        string description = string.Join("\n\n",
            new[] { operation.Summary, operation.Description }.Where(t => t.Length > 0));

        if (description.Length == 0)
        {
            description = operation.OperationId;
        }

        description = BacktickedName().Replace(description, m =>
            toolNames.TryGetValue(m.Groups[1].Value, out string? tool) ? $"`{tool}`" : m.Value);

        // ── The arguments: path and query parameters, then the body ──

        JsonObject properties = [];
        List<string> required = [];

        foreach (ApiOperationParameter parameter in operation.Parameters)
        {
            properties[parameter.Name] = parameter.Schema.DeepClone();

            if (parameter.Required)
            {
                required.Add(parameter.Name);
            }
        }

        if (operation.BodySchema is not null)
        {
            JsonObject body = operation.BodySchema.DeepClone().AsObject();
            body["description"] ??= "The request body, as JSON.";
            properties[ApiOperation.BodyArgument] = body;

            if (operation.BodyRequired)
            {
                required.Add(ApiOperation.BodyArgument);
            }
        }

        // ── A destructive tool names its target twice ──

        string? confirmArgument = null;

        if (tier == AgentTier.Destructive)
        {
            confirmArgument = operation.ConfirmTarget;

            properties[ConfirmArgumentName] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = confirmArgument is null
                    ? $"This cannot be undone. Repeat the operation's name, \"{operation.OperationId}\", to confirm."
                    : $"This cannot be undone. Repeat the value of {confirmArgument} exactly, to confirm "
                      + "that this is the target you mean.",
            };
            required.Add(ConfirmArgumentName);
        }

        JsonObject inputSchema = new()
        {
            ["type"] = "object",
            ["properties"] = properties,
        };

        if (required.Count > 0)
        {
            inputSchema["required"] = new JsonArray([.. required.Select(r => (JsonNode)r!)]);
        }

        return new McpTool
        {
            Name = name,
            Description = description,
            InputSchema = inputSchema,
            Tier = tier,
            ConfirmArgument = confirmArgument,
            Operation = operation,
            Handler = operation.SendAsync,
        };
    }
}
