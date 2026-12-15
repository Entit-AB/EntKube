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
    public const string TierExtension = "x-entkube-agent-tier";

    public const string ConfirmArgumentName = "confirm";

    public const string BodyArgumentName = "body";

    private static readonly string[] Methods = ["get", "post", "put", "patch", "delete"];

    /// <summary>Every tool the document describes, at every tier.</summary>
    public static IReadOnlyList<McpTool> FromDocument(JsonObject document)
    {
        // A description that names another operation names it the way the API does
        // (`ListClusters`). A model can only call the tool, so every such name is rewritten to
        // the tool's — but only for operations that ARE tools, or the rewrite would point a
        // model at something it cannot call.
        List<(string Path, string Method, JsonObject Operation, AgentTier Tier)> exposed = [];

        foreach ((string path, JsonNode? item) in document["paths"] as JsonObject ?? [])
        {
            foreach (string method in Methods)
            {
                if (item?[method] is not JsonObject operation)
                {
                    continue;
                }

                if (TierOf(operation) is AgentTier tier)
                {
                    exposed.Add((path, method, operation, tier));
                }
            }
        }

        Dictionary<string, string> toolNames = exposed
            .Select(e => e.Operation["operationId"]?.GetValue<string>())
            .OfType<string>()
            .Distinct()
            .ToDictionary(id => id, ToolName);

        JsonObject schemas = document["components"]?["schemas"] as JsonObject ?? [];

        return [.. exposed.Select(e => BuildTool(e.Path, e.Method, e.Operation, e.Tier, schemas, toolNames))];
    }

    /// <summary>
    /// True when any operation in the document declares a tier — that is, when the server that
    /// produced it is new enough for its document to describe tools at all.
    /// </summary>
    public static bool DeclaresTiers(JsonObject document) =>
        (document["paths"] as JsonObject ?? [])
            .Select(p => p.Value as JsonObject)
            .OfType<JsonObject>()
            .SelectMany(item => Methods.Select(m => item[m] as JsonObject))
            .Any(operation => operation?[TierExtension] is not null);

    /// <summary>
    /// Picks the document the tools are built from.
    ///
    /// <para>The connected server's own document comes first, because it matches that server
    /// exactly: a newer server's new routes become tools, and an older server's missing ones do
    /// not. The document this binary was built with is the fallback — for a server that cannot
    /// be reached, refuses the token, or is too old to declare tiers (its document would yield no
    /// tools at all). The second value says which was used and why, for the operator's log.</para>
    /// </summary>
    public static async Task<(JsonObject Document, string Source)> ChooseDocumentAsync(
        EntKubeApiClient api, Func<JsonObject> builtIn, CancellationToken ct = default)
    {
        ApiResult live = await api.GetAsync("/api/v1/openapi.json", ct);

        if (!live.Success)
        {
            string reason = live.StatusCode is 401 or 403
                ? "the server refused the API token"
                : $"the server's document could not be read ({live.Body.Split('\n')[0]})";

            return (builtIn(), $"the document built into this binary, because {reason}");
        }

        JsonObject? document;
        try
        {
            document = JsonNode.Parse(live.Body) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            document = null;
        }

        if (document is null)
        {
            return (builtIn(), "the document built into this binary, because the server's was not JSON");
        }

        if (!DeclaresTiers(document))
        {
            return (builtIn(),
                "the document built into this binary, because the connected server's does not "
                + "declare agent tiers (it predates them)");
        }

        return (document, "the connected server's own document");
    }

    /// <summary>The tier an operation declares, or null when agents must not see it.</summary>
    private static AgentTier? TierOf(JsonObject operation) =>
        operation[TierExtension]?.GetValue<string>() switch
        {
            "read" => AgentTier.Read,
            "write" => AgentTier.Write,
            "destructive" => AgentTier.Destructive,

            // "none", and anything this build does not understand, which must not be read as
            // permission.
            _ => null,
        };

    /// <summary><c>ListClusterComponents</c> becomes <c>entkube_list_cluster_components</c>.</summary>
    public static string ToolName(string operationId) =>
        "entkube_" + WordBoundary().Replace(operationId, "_").ToLowerInvariant();

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordBoundary();

    [GeneratedRegex("`([A-Za-z][A-Za-z0-9]*)`")]
    private static partial Regex BacktickedName();

    [GeneratedRegex("{([^}]+)}")]
    private static partial Regex PathParameter();

    private sealed record Parameter(string Name, string In, bool Required);

    private static McpTool BuildTool(
        string path, string method, JsonObject operation, AgentTier tier,
        JsonObject schemas, Dictionary<string, string> toolNames)
    {
        string operationId = operation["operationId"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"{method.ToUpperInvariant()} {path} has no operationId.");

        string name = toolNames[operationId];

        // ── The description: what the API says about this operation, in the tool vocabulary ──

        string summary = operation["summary"]?.GetValue<string>()?.Trim() ?? "";
        string detail = operation["description"]?.GetValue<string>()?.Trim() ?? "";
        string description = string.Join("\n\n", new[] { summary, detail }.Where(t => t.Length > 0));

        if (description.Length == 0)
        {
            description = operationId;
        }

        description = BacktickedName().Replace(description, m =>
            toolNames.TryGetValue(m.Groups[1].Value, out string? tool) ? $"`{tool}`" : m.Value);

        // ── The arguments: path and query parameters, then the body ──

        JsonObject properties = [];
        List<string> required = [];
        List<Parameter> parameters = [];

        foreach (JsonNode? node in operation["parameters"] as JsonArray ?? [])
        {
            if (node is not JsonObject parameter)
            {
                continue;
            }

            string? parameterName = parameter["name"]?.GetValue<string>();
            string? location = parameter["in"]?.GetValue<string>();

            // Headers and cookies are the transport's business, not the model's.
            if (parameterName is null || location is not ("path" or "query"))
            {
                continue;
            }

            bool isRequired = location == "path" || parameter["required"]?.GetValue<bool>() == true;

            JsonObject schema = Resolve(parameter["schema"], schemas, []) as JsonObject ?? new JsonObject { ["type"] = "string" };

            if (parameter["description"]?.GetValue<string>() is { Length: > 0 } parameterDescription)
            {
                schema["description"] = parameterDescription;
            }

            properties[parameterName] = schema;
            parameters.Add(new Parameter(parameterName, location, isRequired));

            if (isRequired)
            {
                required.Add(parameterName);
            }
        }

        JsonObject? requestBody = operation["requestBody"] as JsonObject;
        bool hasBody = requestBody?["content"]?["application/json"]?["schema"] is not null;
        bool bodyRequired = hasBody && requestBody?["required"]?.GetValue<bool>() == true;

        if (hasBody)
        {
            JsonObject bodySchema = Resolve(requestBody!["content"]!["application/json"]!["schema"], schemas, []) as JsonObject ?? [];
            bodySchema["description"] ??= "The request body, as JSON.";
            properties[BodyArgumentName] = bodySchema;

            if (bodyRequired)
            {
                required.Add(BodyArgumentName);
            }
        }

        // ── A destructive tool names its target twice ──
        //
        // The target is the route's last path parameter — the thing being deleted or re-priced.
        // A route with no parameter has no target to repeat, so it repeats its own name.

        string? confirmArgument = null;

        if (tier == AgentTier.Destructive)
        {
            confirmArgument = PathParameter().Matches(path).Select(m => m.Groups[1].Value).LastOrDefault();

            properties[ConfirmArgumentName] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = confirmArgument is null
                    ? $"This cannot be undone. Repeat the tool's name, \"{name}\", to confirm."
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
            Handler = (api, args, ct) => Send(api, method, path, parameters, hasBody, bodyRequired, args, ct),
        };
    }

    /// <summary>Turns a tool call's arguments into the request the operation describes, and sends it.</summary>
    private static Task<ApiResult> Send(
        EntKubeApiClient api, string method, string pathTemplate, List<Parameter> parameters,
        bool hasBody, bool bodyRequired, JsonObject? args, CancellationToken ct)
    {
        // Everything is checked before anything is sent, so a model that left out an argument
        // learns which one without half a request having reached the API.
        foreach (Parameter parameter in parameters.Where(p => p.Required))
        {
            if (string.IsNullOrWhiteSpace(EntKubeApiClient.OptionalString(args, parameter.Name)))
            {
                throw new ArgumentException($"The '{parameter.Name}' argument is required.");
            }
        }

        JsonNode? body = hasBody ? args?[BodyArgumentName]?.DeepClone() : null;

        if (bodyRequired && body is null)
        {
            throw new ArgumentException($"The '{BodyArgumentName}' argument is required: this operation takes a JSON body.");
        }

        string path = pathTemplate;

        foreach (Parameter parameter in parameters.Where(p => p.In == "path"))
        {
            string value = EntKubeApiClient.OptionalString(args, parameter.Name)!.Trim();
            path = path.Replace("{" + parameter.Name + "}", Uri.EscapeDataString(value), StringComparison.Ordinal);
        }

        path += EntKubeApiClient.QueryString([.. parameters
            .Where(p => p.In == "query")
            .Select(p => (p.Name, EntKubeApiClient.OptionalString(args, p.Name)))]);

        return api.SendAsync(new HttpMethod(method.ToUpperInvariant()), path, body, ct);
    }

    /// <summary>
    /// Inlines every <c>$ref</c> so a model sees the whole shape in the tool's own schema — it
    /// is never shown the document's components section, so a reference would point nowhere.
    /// A schema that refers to itself is cut off at the repeat rather than expanded forever.
    /// </summary>
    private static JsonNode? Resolve(JsonNode? node, JsonObject schemas, HashSet<string> expanding)
    {
        switch (node)
        {
            case JsonObject obj when obj["$ref"]?.GetValue<string>() is string reference:
            {
                string schemaName = reference[(reference.LastIndexOf('/') + 1)..];

                if (expanding.Contains(schemaName) || schemas[schemaName] is not JsonObject target)
                {
                    return new JsonObject { ["type"] = "object" };
                }

                expanding.Add(schemaName);
                JsonObject resolved = Resolve(target, schemas, expanding) as JsonObject ?? [];
                expanding.Remove(schemaName);

                // Keys written beside the reference (a description, usually) say something about
                // this use of the schema, so they win over the schema's own.
                foreach ((string key, JsonNode? value) in obj.Where(kv => kv.Key != "$ref"))
                {
                    resolved[key] = Resolve(value, schemas, expanding);
                }

                return resolved;
            }

            case JsonObject obj:
            {
                JsonObject copy = [];
                foreach ((string key, JsonNode? value) in obj)
                {
                    copy[key] = Resolve(value, schemas, expanding);
                }

                return copy;
            }

            case JsonArray array:
                return new JsonArray([.. array.Select(item => Resolve(item, schemas, expanding))]);

            default:
                return node?.DeepClone();
        }
    }
}
