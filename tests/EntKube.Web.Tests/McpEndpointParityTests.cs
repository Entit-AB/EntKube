using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EntKube.ApiClient;
using EntKube.Mcp;
using FluentAssertions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// Every route on the public API can be reached from the MCP server, or the API itself says
/// agents may not use it.
///
/// <para><b>Why this exists.</b> <c>CliEndpointParityTests</c> was written after seven of
/// twenty-three endpoints turned out to have no CLI command. The MCP server was in the same state
/// — 17 of 23 routes — and nothing was measuring it.</para>
///
/// <para><b>What changed (2026-12-15).</b> The tools are no longer written by hand: the MCP server
/// builds them from the OpenAPI document, so a route with a tier is a tool by construction. What
/// this ratchet still guards is the construction itself — that every tool the catalogue builds
/// actually requests the route it came from, and that the only routes without a tool are the ones
/// the document marks <c>none</c>. The reasons for those used to live in a dictionary here; they
/// now live on the endpoints, in <c>x-entkube-agent-note</c>, where
/// <c>AgentExposureDocumentTests</c> asserts each one is stated.</para>
///
/// <para>⚠️ <b>The route a tool requests is discovered by RUNNING the tool.</b> Each handler is
/// invoked against a recording transport and asked what it actually requested, so a catalogue that
/// built paths wrongly cannot pass by reading its own input back.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public class McpEndpointParityTests(GeneratedOpenApiDocumentFixture fixture)
{
    /// <summary>The committed document, as JSON — the one the MCP binary embeds.</summary>
    private static JsonObject CommittedDocument() =>
        JsonNode.Parse(File.ReadAllText(ApiDocumentSnapshotTests.Path_))!.AsObject();

    /// <summary>The routes the committed document keeps from agents, as "VERB /path" with parameters flattened.</summary>
    private static HashSet<string> KeptFromAgents()
    {
        HashSet<string> kept = [];

        foreach ((string path, JsonNode? operations) in CommittedDocument()["paths"]!.AsObject())
        {
            foreach ((string method, JsonNode? operation) in operations!.AsObject())
            {
                if (operation?["x-entkube-agent-tier"]?.GetValue<string>() == "none")
                {
                    kept.Add($"{method.ToUpperInvariant()} {System.Text.RegularExpressions.Regex.Replace(path, "\\{[^}]+\\}", "{}")}");
                }
            }
        }

        return kept;
    }

    /// <summary>The stub a route parameter is filled with, chosen so it survives URL-escaping unchanged.</summary>
    private const string Stub = "STUB";

    /// <summary>
    /// Captures what a handler requested and answers it, so a tool can be run without a server.
    /// </summary>
    private sealed class RecordingTransport : HttpMessageHandler
    {
        public List<(string Method, string Path)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request.Method.Method.ToUpperInvariant(), request.RequestUri!.AbsolutePath));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>
    /// Every route the MCP server can reach, as "VERB /path" with parameters flattened.
    ///
    /// <para>Arguments are built from each tool's OWN declared schema, so a tool that gains a
    /// required argument is filled in automatically rather than silently dropping out of this list
    /// when <c>RequireString</c> throws.</para>
    /// </summary>
    private static (List<string> Routes, List<string> Failed) McpSurface()
    {
        RecordingTransport transport = new();
        using EntKubeApiClient client = new("http://localhost", "token-not-used", transport: transport);

        List<string> routes = [];
        List<string> failed = [];

        foreach (McpTool tool in McpServerTests.CommittedTools())
        {
            int before = transport.Seen.Count;
            try
            {
                tool.Handler(client, StubArgsFor(tool), CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failed.Add($"{tool.Name}: {ex.GetType().Name} — {ex.Message}");
                continue;
            }

            if (transport.Seen.Count == before)
            {
                failed.Add($"{tool.Name}: ran without requesting anything");
                continue;
            }

            (string method, string path) = transport.Seen[^1];
            routes.Add($"{method} {path.Replace(Stub, "{}", StringComparison.Ordinal)}");
        }

        return (routes, failed);
    }

    /// <summary>
    /// Fills every property the tool's schema declares required with <see cref="Stub"/> — a body
    /// with an empty object, and a confirmation with the same stub its target got, so a
    /// destructive tool is measured rather than refused.
    /// </summary>
    private static JsonObject StubArgsFor(McpTool tool)
    {
        JsonObject args = [];

        if (tool.InputSchema["required"] is JsonArray required)
        {
            foreach (JsonNode? name in required)
            {
                if (name?.GetValue<string>() is { Length: > 0 } key)
                {
                    args[key] = key == "body" ? new JsonObject() : Stub;
                }
            }
        }

        return args;
    }

    /// <summary>
    /// ⚠️ THE MEASURE. Every comparison below subtracts one list from another, and two empty lists
    /// agree perfectly. This is what fails when either side stops being read.
    ///
    /// <para>The MCP side is pinned EXACTLY rather than loosely: "more than fifteen" is satisfied
    /// while a whole verb silently drops out, which is precisely how the CLI ratchet managed to be
    /// blind to PATCH while reporting itself healthy.</para>
    /// </summary>
    [Fact]
    public void Both_surfaces_were_actually_read()
    {
        (List<string> routes, List<string> failed) = McpSurface();

        failed.Should().BeEmpty(
            "every tool must be runnable from its own declared schema, or this ratchet silently "
            + "stops measuring it:\n  " + string.Join("\n  ", failed));

        routes.Should().HaveCount(McpServerTests.CommittedTools().Count,
            "each tool must contribute exactly one route, or the comparison below is over a "
            + "partial surface");

        fixture.ApiSurface.Should().HaveCountGreaterThan(15,
            "the API serves around thirty operations; an empty route list would make every "
            + "endpoint below look perfectly covered");
    }

    [Fact]
    public void Every_public_api_route_can_be_reached_from_the_mcp_server()
    {
        List<string> mcp = McpSurface().Routes;

        HashSet<string> kept = KeptFromAgents();

        List<string> unreachable =
            [.. fixture.ApiSurface.Where(r => !mcp.Contains(r) && !kept.Contains(r))];

        unreachable.Should().BeEmpty(
            "an endpoint with no client is indistinguishable, from an operator's seat, from an "
            + "endpoint that does not exist. Give the endpoint a tier (it is a tool from then on), or "
            + "keep it from agents with NotForAgents and the reason:\n  "
            + string.Join("\n  ", unreachable));
    }

    /// <summary>
    /// The other direction, and the worse failure of the two: a tool pointing at a route the API
    /// does not serve looks like a working capability and fails only when a model tries it.
    /// </summary>
    [Fact]
    public void Every_mcp_tool_points_at_a_route_the_api_serves()
    {
        List<string> dead = [.. McpSurface().Routes.Where(r => !fixture.ApiSurface.Contains(r))];

        dead.Should().BeEmpty(
            "these tools request something no route answers, so they fail at the moment a model "
            + "trusts them:\n  " + string.Join("\n  ", dead));
    }

    /// <summary>
    /// ⚠️ <b>This asserts an EXEMPTION'S REASON, which is the thing a ratchet normally cannot
    /// see.</b> The <c>PUT /cost-rates</c> entry above, and <c>EntKubeApiClient</c>'s note on why
    /// there is no <c>PutAsync</c>, both rest on a claim about what the server does with a PUT that
    /// carries no body. That claim was WRONG when first written — it said the request would be read
    /// as "no fields supplied" and quietly do nothing — and a ratchet asserting only the count would
    /// have kept the wrong reason green forever.
    ///
    /// <para>What actually happens: <c>CostRateInput</c> is a non-nullable body parameter whose
    /// first four members are non-nullable <c>decimal</c>s, so parameter binding refuses the
    /// request before the handler runs. A 400 — loud, and safe.</para>
    /// </summary>
    [Fact]
    public async Task A_bodyless_put_is_refused_rather_than_silently_accepted()
    {
        HttpStatusCode status = await fixture.SendRawAsync(
            "PUT", $"/api/v1/cost-rates/{Guid.NewGuid()}", ApiScopeForCostWrite, body: null);

        status.Should().Be(HttpStatusCode.BadRequest,
            "if this ever becomes a 2xx, a bodyless PUT reaches the handler and the four prices "
            + "take default(decimal) — every price silently zero. ⚠️ This no longer props up the "
            + "exemption's reason, which is now a decision about invoices rather than a claim "
            + "about what the client can send: the refusal matters on its own, for any caller");
    }

    private const string ApiScopeForCostWrite = "config:write";
}
