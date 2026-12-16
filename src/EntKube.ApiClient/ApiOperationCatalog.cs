using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EntKube.ApiClient;

/// <summary>
/// How much trust an operation needs, as the API declares it in <c>x-entkube-agent-tier</c>.
/// </summary>
public enum OperationTier
{
    /// <summary>Answers a question and changes nothing.</summary>
    Read,

    /// <summary>Changes something that can be changed back.</summary>
    Write,

    /// <summary>Loses data, or changes what a customer is invoiced. Every call names its target twice.</summary>
    Destructive,

    /// <summary>The API keeps this operation from AI agents; the note says why.</summary>
    None,
}

/// <summary>One path or query parameter of an operation.</summary>
/// <param name="Schema">Its JSON schema, with every <c>$ref</c> inlined and its description folded in.</param>
public sealed record ApiOperationParameter(string Name, string In, bool Required, JsonObject Schema);

/// <summary>
/// One operation of the public API, read out of its OpenAPI document: what it is called, what it
/// does, what it takes, how much trust it needs — and how to send it.
///
/// <para>Both first-party clients are built from these. The MCP server turns each into a tool and
/// the CLI's <c>entkube api</c> into a command, so neither has to be written again for a new
/// endpoint.</para>
/// </summary>
public sealed record ApiOperation
{
    public required string OperationId { get; init; }

    /// <summary>The HTTP method, upper case.</summary>
    public required string Method { get; init; }

    /// <summary>The route as the document writes it, e.g. <c>/api/v1/clusters/{clusterId}/components</c>.</summary>
    public required string PathTemplate { get; init; }

    public string Summary { get; init; } = "";

    public string Description { get; init; } = "";

    /// <summary>The declared tier, or null when the document declares none.</summary>
    public OperationTier? Tier { get; init; }

    /// <summary>Why the tier is what it is, when the API says.</summary>
    public string? Note { get; init; }

    public IReadOnlyList<ApiOperationParameter> Parameters { get; init; } = [];

    /// <summary>The JSON body's schema with every reference inlined, or null when it takes none.</summary>
    public JsonObject? BodySchema { get; init; }

    public bool BodyRequired { get; init; }

    /// <summary>The argument that carries the body, in a call's arguments object.</summary>
    public const string BodyArgument = "body";

    /// <summary>
    /// For a destructive operation, the parameter naming its target — the route's last path
    /// parameter, the thing being deleted or re-priced. Null for a route with no target.
    /// </summary>
    public string? ConfirmTarget =>
        Parameters.LastOrDefault(p => p.In == "path")?.Name;

    /// <summary>
    /// True when a destructive call names its target a second time: <paramref name="confirm"/>
    /// equals the target's value, or the operationId when the route has no target. Always true for
    /// an operation that is not destructive.
    /// </summary>
    public bool IsConfirmed(JsonObject? args, string? confirm)
    {
        if (Tier != OperationTier.Destructive)
        {
            return true;
        }

        string? expected = ConfirmTarget is null ? OperationId : EntKubeApiClient.OptionalString(args, ConfirmTarget)?.Trim();

        return !string.IsNullOrEmpty(expected) && string.Equals(confirm?.Trim(), expected, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sends the operation with the given arguments: path parameters into the route, query
    /// parameters onto the query string, and <c>body</c> as JSON.
    ///
    /// <para>Every required argument is checked before anything is sent, and a missing one is an
    /// <see cref="ArgumentException"/> naming it — so a caller learns what to add without half a
    /// request having reached the API.</para>
    /// </summary>
    public Task<ApiResult> SendAsync(EntKubeApiClient api, JsonObject? args, CancellationToken ct = default)
    {
        foreach (ApiOperationParameter parameter in Parameters.Where(p => p.Required))
        {
            if (string.IsNullOrWhiteSpace(EntKubeApiClient.OptionalString(args, parameter.Name)))
            {
                throw new ArgumentException($"The '{parameter.Name}' argument is required.") { Data = { ["parameter"] = parameter.Name } };
            }
        }

        JsonNode? body = BodySchema is null ? null : args?[BodyArgument]?.DeepClone();

        if (BodyRequired && body is null)
        {
            throw new ArgumentException($"The '{BodyArgument}' argument is required: this operation takes a JSON body.")
            {
                Data = { ["parameter"] = BodyArgument },
            };
        }

        string path = PathTemplate;

        foreach (ApiOperationParameter parameter in Parameters.Where(p => p.In == "path"))
        {
            string value = EntKubeApiClient.OptionalString(args, parameter.Name)!.Trim();
            path = path.Replace("{" + parameter.Name + "}", Uri.EscapeDataString(value), StringComparison.Ordinal);
        }

        path += EntKubeApiClient.QueryString([.. Parameters
            .Where(p => p.In == "query")
            .Select(p => (p.Name, EntKubeApiClient.OptionalString(args, p.Name)))]);

        return api.SendAsync(new HttpMethod(Method), path, body, ct);
    }
}

/// <summary>
/// Reads the public API's operations out of its OpenAPI document, and chooses which document to
/// read.
/// </summary>
public static class ApiOperationCatalog
{
    public const string TierExtension = "x-entkube-agent-tier";

    public const string NoteExtension = "x-entkube-agent-note";

    private static readonly string[] Methods = ["get", "post", "put", "patch", "delete"];

    /// <summary>Every operation the document describes, whatever its tier.</summary>
    public static IReadOnlyList<ApiOperation> FromDocument(JsonObject document)
    {
        JsonObject schemas = document["components"]?["schemas"] as JsonObject ?? [];
        List<ApiOperation> operations = [];

        foreach ((string path, JsonNode? item) in document["paths"] as JsonObject ?? [])
        {
            foreach (string method in Methods)
            {
                if (item?[method] is JsonObject operation && operation["operationId"]?.GetValue<string>() is { Length: > 0 } id)
                {
                    operations.Add(Read(id, method, path, operation, schemas));
                }
            }
        }

        return operations;
    }

    /// <summary>
    /// True when any operation in the document declares a tier — when the server that produced it
    /// is new enough for its document to describe what agents may do.
    /// </summary>
    public static bool DeclaresTiers(JsonObject document) =>
        (document["paths"] as JsonObject ?? [])
            .Select(p => p.Value as JsonObject)
            .OfType<JsonObject>()
            .SelectMany(item => Methods.Select(m => item[m] as JsonObject))
            .Any(operation => operation?[TierExtension] is not null);

    /// <summary>
    /// Picks the document operations are read from.
    ///
    /// <para>The connected server's own document comes first, because it matches that server
    /// exactly: a newer server's new routes are reachable, and an older server's missing ones are
    /// not offered. The document this binary was built with is the fallback — for a server that
    /// cannot be reached, refuses the token, or is too old to declare tiers. The second value says
    /// which was used and why.</para>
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

    /// <summary>
    /// The API document this library was built with, embedded from docs/openapi/v1.json.
    /// Regenerated with ENTKUBE_UPDATE_OPENAPI=1.
    /// </summary>
    public static JsonObject BuiltInDocument()
    {
        using Stream stream = typeof(ApiOperationCatalog).Assembly.GetManifestResourceStream("openapi-v1.json")
            ?? throw new InvalidOperationException("The built-in API document is missing from this binary.");

        return JsonNode.Parse(stream)!.AsObject();
    }

    private static ApiOperation Read(string id, string method, string path, JsonObject operation, JsonObject schemas)
    {
        List<ApiOperationParameter> parameters = [];

        foreach (JsonNode? node in operation["parameters"] as JsonArray ?? [])
        {
            if (node is not JsonObject parameter)
            {
                continue;
            }

            string? name = parameter["name"]?.GetValue<string>();
            string? location = parameter["in"]?.GetValue<string>();

            // Headers and cookies are the transport's business, not the caller's.
            if (name is null || location is not ("path" or "query"))
            {
                continue;
            }

            JsonObject schema = Resolve(parameter["schema"], schemas, []) as JsonObject ?? new JsonObject { ["type"] = "string" };

            if (parameter["description"]?.GetValue<string>() is { Length: > 0 } description)
            {
                schema["description"] = description;
            }

            bool required = location == "path" || parameter["required"]?.GetValue<bool>() == true;
            parameters.Add(new ApiOperationParameter(name, location, required, schema));
        }

        JsonObject? requestBody = operation["requestBody"] as JsonObject;
        JsonNode? bodyNode = requestBody?["content"]?["application/json"]?["schema"];

        return new ApiOperation
        {
            OperationId = id,
            Method = method.ToUpperInvariant(),
            PathTemplate = path,
            Summary = operation["summary"]?.GetValue<string>()?.Trim() ?? "",
            Description = operation["description"]?.GetValue<string>()?.Trim() ?? "",
            Tier = operation[TierExtension]?.GetValue<string>() switch
            {
                "read" => OperationTier.Read,
                "write" => OperationTier.Write,
                "destructive" => OperationTier.Destructive,
                "none" => OperationTier.None,

                // A value this build does not understand is not read as any permission.
                _ => null,
            },
            Note = operation[NoteExtension]?.GetValue<string>(),
            Parameters = parameters,
            BodySchema = bodyNode is null ? null : Resolve(bodyNode, schemas, []) as JsonObject ?? [],
            BodyRequired = bodyNode is not null && requestBody?["required"]?.GetValue<bool>() == true,
        };
    }

    /// <summary>
    /// Inlines every <c>$ref</c>, so a schema can be shown to a reader who never sees the
    /// document's components section. A schema that refers to itself is cut off at the repeat.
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

                // Keys written beside the reference say something about this use of the schema,
                // so they win over the schema's own.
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
