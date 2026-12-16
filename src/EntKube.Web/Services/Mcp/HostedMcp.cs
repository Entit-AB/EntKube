using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EntKube.ApiClient;
using EntKube.Mcp;
using EntKube.Web.Services.PublicApi;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace EntKube.Web.Services.Mcp;

/// <summary>
/// EntKube's MCP server, hosted by EntKube itself, so an agent connects with a URL and an API token
/// instead of installing the <c>entkube-mcp</c> binary.
///
/// <para>It is the same server: the same tools read out of the same OpenAPI document, the same three
/// tiers, the same confirmation on destructive calls. Only the transport differs — the MCP
/// "Streamable HTTP" transport, answered with plain JSON because this server never has anything to
/// push on its own.</para>
///
/// <para>⚠️ <b>A tool call is an API call, made as the caller.</b> Every tool goes back through this
/// application's own <c>/api/v1</c> carrying the agent's token, so the token check, the scope check,
/// the tenant confinement and the audit trail are the API's, unchanged. Nothing here decides what a
/// token may do; this endpoint only decides which tools a model is shown.</para>
/// </summary>
public static class HostedMcpEndpoints
{
    public const string BasePath = "/mcp";

    /// <summary>
    /// The three addresses and the tier each offers. The tier lives in the address, not in a header
    /// or a parameter, because the address is what an operator types into an MCP client's settings:
    /// choosing a URL is the hosted equivalent of choosing the binary's flags.
    /// </summary>
    private static readonly (string Path, AgentTier Tier)[] Addresses =
    [
        (BasePath, AgentTier.Read),
        ($"{BasePath}/write", AgentTier.Write),
        ($"{BasePath}/destructive", AgentTier.Destructive),
    ];

    /// <summary>
    /// The tools, read once from the document built into this application.
    ///
    /// <para>The built-in document rather than a request to <c>/api/v1/openapi.json</c>: it is the
    /// committed <c>docs/openapi/v1.json</c>, which <c>ApiDocumentSnapshotTests</c> holds equal to
    /// the document this very build generates — so it is the live document, without a request.</para>
    /// </summary>
    private static readonly Lazy<IReadOnlyList<McpTool>> Tools =
        new(() => OpenApiToolCatalog.FromDocument(ApiOperationCatalog.BuiltInDocument()));

    public static void MapHostedMcp(this WebApplication app)
    {
        foreach ((string path, AgentTier tier) in Addresses)
        {
            // An MCP client posts its messages here, with its API token. The token is checked by
            // the same filter that guards every API route — any live token may connect, because
            // what it may then DO is decided by its scopes, one API call at a time.
            app.MapPost(path, (HttpContext http, McpLoopback loopback, CancellationToken ct) =>
                    HandleAsync(http, loopback, tier, ct))
                .AddEndpointFilter(new ApiTokenAuthFilter(requiredScope: null))
                .WithMetadata(ApiStatusIsFinal.Instance)
                .ExcludeFromDescription();

            // A client may also open a stream to listen for messages the server starts, and end a
            // session. This server starts nothing and keeps no session, so it offers neither, and
            // the specification's answer to both is 405.
            app.MapMethods(path, [HttpMethods.Get, HttpMethods.Delete], (HttpContext http) =>
                {
                    http.Response.Headers.Allow = HttpMethods.Post;
                    return Results.Problem(
                        "This MCP endpoint takes JSON-RPC messages by POST. It offers no event stream and keeps no session.",
                        statusCode: StatusCodes.Status405MethodNotAllowed);
                })
                .WithMetadata(ApiStatusIsFinal.Instance)
                .ExcludeFromDescription();
        }
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http, McpLoopback loopback, AgentTier tier, CancellationToken ct)
    {
        // A web page on another site must not be able to drive this endpoint. A browser never
        // attaches a bearer token by itself, which is most of the defence; an Origin naming another
        // site is refused outright, as the MCP specification requires of an HTTP server. An agent
        // outside a browser sends no Origin at all, and that is fine.
        string? origin = http.Request.Headers.Origin;

        if (!string.IsNullOrEmpty(origin)
            && !ConsoleRequest.IsSameOrigin(origin, http.Request.Scheme, http.Request.Host))
        {
            return Results.Problem("Requests from another site's pages are not accepted.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        // After the handshake a client names the agreed revision on every request. One this server
        // never agrees to means the two sides disagree about the protocol, and guessing is worse.
        string? revision = http.Request.Headers["MCP-Protocol-Version"];

        if (!string.IsNullOrEmpty(revision) && !McpProtocol.SupportedProtocolVersions.Contains(revision))
        {
            return Results.Problem(
                $"MCP protocol revision '{revision}' is not one this server speaks. It speaks "
                + string.Join(", ", McpProtocol.SupportedProtocolVersions) + ".",
                statusCode: StatusCodes.Status400BadRequest);
        }

        JsonNode? body;

        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            return Json(McpProtocol.Error(null, McpProtocol.ParseError, ex.Message), StatusCodes.Status400BadRequest);
        }

        // The server is built for this one request, as this caller: its tool calls go back through
        // the API with the caller's own token, and a hidden tool is explained by naming the address
        // that offers it rather than a flag this server does not have.
        string token = ApiTokenService.ExtractToken(http.Request)!;
        using EntKubeApiClient api = loopback.ClientFor(http, token);

        McpServer server = new(api, Tools.Value, tier, ReachedAt);

        switch (body)
        {
            case JsonObject message:
            {
                JsonObject? answer = await server.HandleAsync(message, ct);

                // A notification takes no answer, and over HTTP that is a 202 with no body.
                return answer is null ? Results.Accepted() : Json(answer, StatusCodes.Status200OK);
            }

            case JsonArray batch:
            {
                // The 2025-03-26 revision lets a client send several messages at once. Each is
                // answered in turn; notifications in the batch get no entry.
                JsonArray answers = [];

                foreach (JsonNode? item in batch)
                {
                    JsonObject? answer = item is JsonObject each
                        ? await server.HandleAsync(each, ct)
                        : McpProtocol.Error(null, McpProtocol.InvalidRequest, "Expected a JSON-RPC object.");

                    if (answer is not null)
                    {
                        answers.Add(answer);
                    }
                }

                return answers.Count == 0 ? Results.Accepted() : Json(answers, StatusCodes.Status200OK);
            }

            default:
                return Json(McpProtocol.Error(null, McpProtocol.InvalidRequest, "Expected a JSON-RPC object."),
                    StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>How a model is told to reach a tier this address does not offer.</summary>
    private static string ReachedAt(AgentTier tier) =>
        $"Connect to {BasePath}/{tier.ToString().ToLowerInvariant()} instead, with the same token; "
        + "its scopes still decide what any tool may do.";

    private static IResult Json(JsonNode message, int status) => Results.Text(
        message.ToJsonString(McpProtocol.JsonOptions), "application/json", Encoding.UTF8, status);
}

/// <summary>
/// How the hosted MCP server reaches this application's own API: over the address Kestrel listens
/// on, as an ordinary HTTP client.
///
/// <para>⚠️ <b>A real request, not an in-process shortcut.</b> Calling the API's handlers directly
/// would skip the token filter, the scope check and everything else the pipeline does — the very
/// things that make the agent's token the authority. Going back through the front door costs one
/// local connection and keeps every one of them.</para>
/// </summary>
public sealed class McpLoopback : IDisposable
{
    private readonly Lazy<(Uri BaseAddress, HttpMessageInvoker Invoker)> target;

    /// <summary>The application's own listening address, read once the server is listening.</summary>
    public McpLoopback(IServer server)
    {
        target = new(() =>
        {
            ICollection<string> addresses =
                server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];

            Uri baseAddress = BaseAddressFrom(addresses) ?? throw new InvalidOperationException(
                "The hosted MCP server could not find an address this application listens on over HTTP. "
                + "Listening addresses: " + (addresses.Count == 0 ? "none" : string.Join(", ", addresses)));

            // One connection pool for every tool call, shared and never torn down per request.
            return (baseAddress, new HttpMessageInvoker(
                new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                },
                disposeHandler: true));
        });
    }

    /// <summary>A fixed address and transport — for a host that listens on no socket, such as a test server.</summary>
    public McpLoopback(Uri baseAddress, Func<HttpMessageHandler> transport)
    {
        target = new(() => (baseAddress, new HttpMessageInvoker(transport(), disposeHandler: true)));
    }

    /// <summary>
    /// The first listening address that can be dialled: plain HTTP before HTTPS, so the call needs
    /// no certificate, and a wildcard host replaced by the loopback address. Null when there is none.
    /// </summary>
    public static Uri? BaseAddressFrom(IEnumerable<string> listening)
    {
        List<BindingAddress> usable =
        [
            .. listening
                .Select(BindingAddress.Parse)
                .Where(a => !a.IsUnixPipe && !a.IsNamedPipe)
                .OrderBy(a => a.Scheme == Uri.UriSchemeHttp ? 0 : 1),
        ];

        if (usable.Count == 0)
        {
            return null;
        }

        BindingAddress chosen = usable[0];

        // Kestrel writes "every interface" several ways; none of them can be dialled.
        string host = chosen.Host is "+" or "*" or "[::]" or "::" or "0.0.0.0" ? "127.0.0.1" : chosen.Host;

        return new UriBuilder(chosen.Scheme, host, chosen.Port).Uri;
    }

    /// <summary>
    /// An API client for one MCP request: the caller's own token, and the caller's address and
    /// scheme passed on, so the API's audit trail records the agent rather than this server.
    /// </summary>
    public EntKubeApiClient ClientFor(HttpContext caller, string token)
    {
        (Uri baseAddress, HttpMessageInvoker invoker) = target.Value;

        return new EntKubeApiClient(baseAddress.ToString(), token, transport: new AsCaller(invoker, caller));
    }

    public void Dispose()
    {
        if (target.IsValueCreated)
        {
            target.Value.Invoker.Dispose();
        }
    }

    /// <summary>
    /// Sends through the shared pool, adding who really asked.
    ///
    /// <para>Not a <see cref="DelegatingHandler"/>: disposing one disposes its inner handler, and the
    /// API client disposes its transport after every MCP request — which would tear down the pool
    /// every request shares.</para>
    /// </summary>
    private sealed class AsCaller(HttpMessageInvoker shared, HttpContext caller) : HttpMessageHandler
    {
        // Read now, on the request's own thread, rather than when a tool call is sent.
        private readonly string? clientAddress = caller.Connection.RemoteIpAddress?.ToString();
        private readonly string scheme = caller.Request.Scheme;
        private readonly string host = caller.Request.Host.Value ?? "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // The forwarded headers are trusted by this application (Program.cs), so the API sees
            // the agent's address and scheme — and the scheme also keeps HTTPS redirection from
            // bouncing a plain-HTTP loopback call.
            if (clientAddress is not null)
            {
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", clientAddress);
            }

            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", scheme);

            if (host.Length > 0)
            {
                request.Headers.Host = host;
            }

            return shared.SendAsync(request, ct);
        }
    }
}
