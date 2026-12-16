using System.Text.Json.Nodes;

using EntKube.ApiClient;
namespace EntKube.Mcp;

/// <summary>
/// Handles MCP requests. Kept transport-free — it maps a request object to a response
/// object — so the protocol behaviour can be tested without wiring up stdin and stdout, and so
/// the same handler can sit behind stdio or HTTP.
/// </summary>
/// <param name="api">The client every tool call goes through, carrying the operator's token.</param>
/// <param name="tools">Every tool the API's document describes, at every tier.</param>
/// <param name="ceiling">The most this server is trusted with. Tools above it are not shown.</param>
/// <param name="howToReach">
/// What to tell a model that calls a tool above the ceiling: how the operator offers that tier.
/// The server cannot know — the binary is restarted with a flag, the hosted endpoint is reached at
/// another address — so whoever hosts it says. Defaults to the binary's flags.
/// </param>
public sealed class McpServer(
    EntKubeApiClient api, IReadOnlyList<McpTool> tools, AgentTier ceiling, Func<AgentTier, string>? howToReach = null)
{
    /// <summary>How the stdio binary offers a higher tier: it is restarted with a flag.</summary>
    public static string RestartWithFlag(AgentTier tier) => tier == AgentTier.Destructive
        ? "Restart it with --allow-destructive to enable it."
        : "Restart it with --allow-write to enable it.";

    /// <summary>
    /// The tools this server shows. Tools above the ceiling are left out of the list entirely
    /// rather than listed and refused, so a model never plans around a capability it lacks.
    /// </summary>
    public IReadOnlyList<McpTool> Visible { get; } = [.. tools.Where(t => t.Tier <= ceiling)];

    /// <summary>
    /// Handles one JSON-RPC message. Returns null for notifications, which by definition
    /// take no response — replying to one is a protocol violation that some clients treat
    /// as a fatal error.
    /// </summary>
    public async Task<JsonObject?> HandleAsync(JsonObject request, CancellationToken ct = default)
    {
        JsonNode? id = request["id"];
        string? method = request["method"]?.GetValue<string>();

        if (method is null)
        {
            return McpProtocol.Error(id, McpProtocol.InvalidRequest, "Missing 'method'.");
        }

        // A message without an id is a notification.
        bool isNotification = id is null;

        switch (method)
        {
            case "initialize":
                return McpProtocol.Result(id, new JsonObject
                {
                    ["protocolVersion"] = AgreedVersion(request["params"]?["protocolVersion"]),
                    ["capabilities"] = new JsonObject
                    {
                        // Tools only: this server exposes no resources or prompts, and
                        // claiming capabilities we do not implement makes clients call
                        // methods that then fail.
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "entkube",
                        ["version"] = "2.0.0",
                    },
                    ["instructions"] = Instructions(),
                });

            // Notifications: acknowledge by doing nothing and returning no response.
            case "notifications/initialized":
            case "notifications/cancelled":
                return null;

            case "ping":
                return isNotification ? null : McpProtocol.Result(id, new JsonObject());

            case "tools/list":
                return McpProtocol.Result(id, new JsonObject
                {
                    ["tools"] = Describe(),
                });

            case "tools/call":
                return await CallToolAsync(id, request["params"] as JsonObject, ct);

            default:
                // Unknown notification: stay silent rather than erroring, since the client
                // is not listening for a reply and future revisions add notifications.
                return isNotification
                    ? null
                    : McpProtocol.Error(id, McpProtocol.MethodNotFound, $"Unknown method '{method}'.");
        }
    }

    /// <summary>
    /// The revision to speak: the one the client asked for when this server knows it, otherwise
    /// this server's newest, and the client decides whether it can live with that.
    /// </summary>
    private static string AgreedVersion(JsonNode? asked) =>
        asked is JsonValue value && value.TryGetValue(out string? version)
            && McpProtocol.SupportedProtocolVersions.Contains(version)
            ? version
            : McpProtocol.ProtocolVersion;

    /// <summary>What the model is told about this server before it calls anything.</summary>
    private string Instructions()
    {
        string trust = ceiling switch
        {
            AgentTier.Read => "This server is read-only; no tool here can change anything.",
            AgentTier.Write =>
                "Write tools are enabled: they change live clusters and EntKube's records, so "
                + "confirm with the user before calling them. Nothing that deletes data is available.",
            _ =>
                "Write and destructive tools are enabled: they change live clusters, and the "
                + "destructive ones delete data or change what customers are invoiced. Confirm with "
                + "the user before calling any of them; a destructive tool also needs its target "
                + "repeated in its confirm argument.",
        };

        return "EntKube is a multi-tenant Kubernetes control plane. This connection is bound to one "
            + "tenant by its API token, and the token's scopes decide what any tool may do. Start "
            + "with entkube_list_advisor_findings for an overview of what needs attention. "
            + trust;
    }

    /// <summary>Renders the visible tools as the MCP tools/list payload.</summary>
    private JsonArray Describe()
    {
        JsonArray list = [];

        foreach (McpTool tool in Visible)
        {
            list.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    // Hints an MCP client uses to decide when to ask the user first.
                    ["readOnlyHint"] = tool.Tier == AgentTier.Read,
                    ["destructiveHint"] = tool.Tier == AgentTier.Destructive,
                },
            });
        }

        return list;
    }

    private async Task<JsonObject> CallToolAsync(JsonNode? id, JsonObject? parameters, CancellationToken ct)
    {
        string? name = parameters?["name"]?.GetValue<string>();

        if (string.IsNullOrWhiteSpace(name))
        {
            return McpProtocol.Error(id, McpProtocol.InvalidParams, "Missing tool name.");
        }

        McpTool? tool = Visible.FirstOrDefault(t => t.Name == name);

        if (tool is null)
        {
            // Distinguish "hidden at this tier" from "does not exist": the first is a
            // configuration the user can change, and saying which flag saves a round trip.
            McpTool? hidden = tools.FirstOrDefault(t => t.Name == name);

            Func<AgentTier, string> reach = howToReach ?? RestartWithFlag;

            string message = hidden?.Tier switch
            {
                AgentTier.Write =>
                    $"The tool '{name}' changes state and this EntKube MCP server is "
                    + $"read-only. {reach(AgentTier.Write)}",
                AgentTier.Destructive =>
                    $"The tool '{name}' deletes data or changes invoices, and this EntKube MCP server "
                    + $"does not offer such tools. {reach(AgentTier.Destructive)}",
                _ => $"Unknown tool '{name}'.",
            };

            return McpProtocol.Result(id, McpProtocol.ToolResult(message, isError: true));
        }

        JsonObject? arguments = parameters?["arguments"] as JsonObject;

        // A destructive call names its target a second time. A model that has the target wrong
        // — the right tool aimed at the wrong cluster — is stopped here, before anything is sent.
        if (tool.Tier == AgentTier.Destructive && Unconfirmed(tool, arguments) is string refusal)
        {
            return McpProtocol.Result(id, McpProtocol.ToolResult(refusal, isError: true));
        }

        try
        {
            ApiResult result = await tool.Handler(api, arguments, ct);
            return McpProtocol.Result(id, McpProtocol.ToolResult(result.Body, isError: !result.Success));
        }
        catch (ArgumentException ex)
        {
            // A missing argument is the model's mistake to correct, so it comes back as a
            // tool error it can read and retry — not a JSON-RPC error that ends the turn.
            return McpProtocol.Result(id, McpProtocol.ToolResult(ex.Message, isError: true));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return McpProtocol.Result(id, McpProtocol.ToolResult(
                $"The '{name}' tool failed: {ex.Message}", isError: true));
        }
    }

    /// <summary>Why a destructive call is not confirmed, or null when it is.</summary>
    private static string? Unconfirmed(McpTool tool, JsonObject? arguments)
    {
        string? confirm = EntKubeApiClient.OptionalString(arguments, OpenApiToolCatalog.ConfirmArgumentName);

        // The target itself is missing: the handler's own check says which argument to add.
        if (tool.ConfirmArgument is not null
            && string.IsNullOrWhiteSpace(EntKubeApiClient.OptionalString(arguments, tool.ConfirmArgument)))
        {
            return null;
        }

        if (tool.Operation.IsConfirmed(arguments, confirm))
        {
            return null;
        }

        string what = tool.ConfirmArgument is null
            ? $"the operation's name, {tool.Operation.OperationId}"
            : $"the value of {tool.ConfirmArgument}";

        return confirm is null
            ? $"'{tool.Name}' cannot be undone, so it needs a confirm argument repeating {what}. "
              + "Confirm the target with the user, then call again with confirm set."
            : $"The confirm argument does not match {what}, so nothing was done. Check that "
              + "this is the target you mean before calling again.";
    }
}
