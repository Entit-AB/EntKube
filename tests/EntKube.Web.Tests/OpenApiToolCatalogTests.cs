using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EntKube.ApiClient;
using EntKube.Mcp;
using FluentAssertions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// The MCP server's tools are no longer written by hand: they are read out of the API's own
/// OpenAPI document. Every operation the API describes becomes a tool, named after its
/// operationId, explained by its summary and description, and gated by the tier the API
/// declares for it in <c>x-entkube-agent-tier</c>.
///
/// <para>These tests feed the catalogue a small document written here, so each rule can be
/// seen on its own: what a name becomes, which arguments a tool takes, which operations never
/// become tools, and what a tool actually sends when it is called.</para>
/// </summary>
public class OpenApiToolCatalogTests
{
    /// <summary>
    /// A document shaped like the real one: a read, a write with a JSON body, a destructive
    /// delete, one operation agents must never see, and one from a server too old to say.
    /// </summary>
    private static JsonObject Document() => new()
    {
        ["openapi"] = "3.1.1",
        ["paths"] = new JsonObject
        {
            ["/api/v1/clusters/{clusterId}/components"] = new JsonObject
            {
                ["get"] = new JsonObject
                {
                    ["operationId"] = "ListClusterComponents",
                    ["summary"] = "List the components installed on one cluster.",
                    ["description"] = "Find the cluster with `ListClusters` first.\n\nRequires the `fleet:read` scope.",
                    ["x-entkube-agent-tier"] = "read",
                    ["parameters"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "clusterId",
                            ["in"] = "path",
                            ["required"] = true,
                            ["description"] = "The cluster's id.",
                            ["schema"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" },
                        },
                        new JsonObject
                        {
                            ["name"] = "status",
                            ["in"] = "query",
                            ["schema"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                },
            },
            ["/api/v1/clusters"] = new JsonObject
            {
                ["get"] = new JsonObject
                {
                    ["operationId"] = "ListClusters",
                    ["summary"] = "List clusters.",
                    ["x-entkube-agent-tier"] = "read",
                },
            },
            ["/api/v1/cost-rates/{clusterId}"] = new JsonObject
            {
                ["put"] = new JsonObject
                {
                    ["operationId"] = "SetCostRate",
                    ["summary"] = "Set a cluster's price sheet.",
                    ["x-entkube-agent-tier"] = "destructive",
                    ["parameters"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "clusterId",
                            ["in"] = "path",
                            ["required"] = true,
                            ["schema"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                    ["requestBody"] = new JsonObject
                    {
                        ["required"] = true,
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/CostRateInput" },
                            },
                        },
                    },
                },
                ["delete"] = new JsonObject
                {
                    ["operationId"] = "DeleteCostRate",
                    ["summary"] = "Delete a cluster's price sheet.",
                    ["x-entkube-agent-tier"] = "destructive",
                    ["parameters"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "clusterId",
                            ["in"] = "path",
                            ["required"] = true,
                            ["schema"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                },
            },
            ["/api/v1/deployments/{deploymentId}/sync"] = new JsonObject
            {
                ["post"] = new JsonObject
                {
                    ["operationId"] = "SyncDeployment",
                    ["summary"] = "Apply a deployment's manifests.",
                    ["x-entkube-agent-tier"] = "write",
                    ["parameters"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "deploymentId",
                            ["in"] = "path",
                            ["required"] = true,
                            ["schema"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                },
            },
            ["/api/v1/tickets"] = new JsonObject
            {
                ["get"] = new JsonObject
                {
                    ["operationId"] = "ListTickets",
                    ["x-entkube-agent-tier"] = "none",
                    ["x-entkube-agent-note"] = "Tickets carry customers' correspondence.",
                },
            },
            ["/api/v1/legacy"] = new JsonObject
            {
                // No tier at all: a server older than this catalogue, or a route someone forgot.
                ["get"] = new JsonObject { ["operationId"] = "GetLegacy" },
            },
        },
        ["components"] = new JsonObject
        {
            ["schemas"] = new JsonObject
            {
                ["CostRateInput"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["cpuPerCoreHour"] = new JsonObject { ["type"] = "number" },
                        ["tier"] = new JsonObject { ["$ref"] = "#/components/schemas/PriceTier" },
                    },
                },
                ["PriceTier"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray { "standard", "premium" },
                },
            },
        },
    };

    private static McpTool Tool(string name) =>
        OpenApiToolCatalog.FromDocument(Document()).Single(t => t.Name == name);

    /// <summary>Captures what a tool sent, so its handler can run without a server.</summary>
    private sealed class RecordingTransport : HttpMessageHandler
    {
        public List<(string Method, string PathAndQuery, string? Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Seen.Add((request.Method.Method, request.RequestUri!.PathAndQuery, body));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }
    }

    // ── Which operations become tools ──

    [Fact]
    public void Each_operation_becomes_a_tool_named_after_its_operation_id()
    {
        List<string> names = [.. OpenApiToolCatalog.FromDocument(Document()).Select(t => t.Name)];

        names.Should().BeEquivalentTo(
            "entkube_list_cluster_components", "entkube_list_clusters",
            "entkube_set_cost_rate", "entkube_delete_cost_rate", "entkube_sync_deployment");
    }

    [Fact]
    public void An_operation_the_api_keeps_from_agents_never_becomes_a_tool()
    {
        OpenApiToolCatalog.FromDocument(Document())
            .Should().NotContain(t => t.Name == "entkube_list_tickets");
    }

    [Fact]
    public void An_operation_that_declares_no_tier_is_left_out_rather_than_guessed()
    {
        // Failing closed: guessing "read" for a GET from an old server would be right, but the
        // same guess for a POST would hand a model a write nobody classified.
        OpenApiToolCatalog.FromDocument(Document())
            .Should().NotContain(t => t.Name == "entkube_get_legacy");
    }

    [Fact]
    public void Each_tool_carries_the_tier_its_operation_declares()
    {
        Tool("entkube_list_clusters").Tier.Should().Be(AgentTier.Read);
        Tool("entkube_sync_deployment").Tier.Should().Be(AgentTier.Write);
        Tool("entkube_delete_cost_rate").Tier.Should().Be(AgentTier.Destructive);
    }

    [Fact]
    public void A_document_says_whether_it_declares_tiers_at_all()
    {
        ApiOperationCatalog.DeclaresTiers(Document()).Should().BeTrue();

        JsonObject old = new()
        {
            ["paths"] = new JsonObject
            {
                ["/api/v1/clusters"] = new JsonObject
                {
                    ["get"] = new JsonObject { ["operationId"] = "ListClusters" },
                },
            },
        };

        ApiOperationCatalog.DeclaresTiers(old).Should().BeFalse();
    }

    // ── What a model reads ──

    [Fact]
    public void The_description_is_the_summary_then_the_detail()
    {
        string description = Tool("entkube_list_cluster_components").Description;

        description.Should().StartWith("List the components installed on one cluster.");
        description.Should().Contain("Requires the `fleet:read` scope.");
    }

    [Fact]
    public void An_operation_named_in_a_description_is_written_as_the_tool_a_model_can_call()
    {
        // The API's description says `ListClusters`; a model cannot call that, it can call
        // entkube_list_clusters.
        Tool("entkube_list_cluster_components").Description
            .Should().Contain("`entkube_list_clusters`")
            .And.NotContain("`ListClusters`");
    }

    // ── The arguments a tool takes ──

    [Fact]
    public void Path_and_query_parameters_become_arguments_and_required_ones_are_required()
    {
        JsonObject schema = Tool("entkube_list_cluster_components").InputSchema;

        schema["type"]!.GetValue<string>().Should().Be("object");
        schema["properties"]!["clusterId"]!["format"]!.GetValue<string>().Should().Be("uuid");
        schema["properties"]!["clusterId"]!["description"]!.GetValue<string>().Should().Be("The cluster's id.");
        schema["properties"]!["status"].Should().NotBeNull();
        schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("clusterId");
    }

    [Fact]
    public void A_request_body_becomes_a_body_argument_with_its_references_resolved()
    {
        JsonObject schema = Tool("entkube_set_cost_rate").InputSchema;

        JsonNode body = schema["properties"]!["body"]!;
        body["properties"]!["cpuPerCoreHour"]!["type"]!.GetValue<string>().Should().Be("number");

        // A model cannot follow a $ref into a components section it was never shown.
        body.ToJsonString().Should().NotContain("$ref");
        body["properties"]!["tier"]!["enum"]!.AsArray().Should().HaveCount(2);

        schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Contain("body");
    }

    [Fact]
    public void A_destructive_tool_requires_a_confirmation_naming_its_target()
    {
        McpTool tool = Tool("entkube_delete_cost_rate");

        tool.ConfirmArgument.Should().Be("clusterId");
        tool.InputSchema["properties"]!["confirm"]!["description"]!.GetValue<string>()
            .Should().Contain("clusterId");
        tool.InputSchema["required"]!.AsArray().Select(n => n!.GetValue<string>())
            .Should().Contain("confirm");
    }

    [Fact]
    public void A_tool_that_is_not_destructive_asks_for_no_confirmation()
    {
        McpTool tool = Tool("entkube_sync_deployment");

        tool.ConfirmArgument.Should().BeNull();
        tool.InputSchema["properties"]!["confirm"].Should().BeNull();
    }

    // ── What a tool sends ──

    [Fact]
    public async Task Calling_a_tool_fills_the_path_and_query_and_escapes_both()
    {
        RecordingTransport transport = new();
        using EntKubeApiClient api = new("http://localhost", "token", transport: transport);

        await Tool("entkube_list_cluster_components").Handler(api, new JsonObject
        {
            ["clusterId"] = "a/b",
            ["status"] = "not ready",
        }, CancellationToken.None);

        transport.Seen.Should().ContainSingle();
        transport.Seen[0].Method.Should().Be("GET");
        transport.Seen[0].PathAndQuery.Should().Be("/api/v1/clusters/a%2Fb/components?status=not%20ready");
    }

    [Fact]
    public async Task Calling_a_tool_with_a_body_sends_it_as_json()
    {
        RecordingTransport transport = new();
        using EntKubeApiClient api = new("http://localhost", "token", transport: transport);

        await Tool("entkube_set_cost_rate").Handler(api, new JsonObject
        {
            ["clusterId"] = "c1",
            ["confirm"] = "c1",
            ["body"] = new JsonObject { ["cpuPerCoreHour"] = 0.04 },
        }, CancellationToken.None);

        transport.Seen[0].Method.Should().Be("PUT");
        transport.Seen[0].PathAndQuery.Should().Be("/api/v1/cost-rates/c1");
        JsonNode.Parse(transport.Seen[0].Body!)!["cpuPerCoreHour"]!.GetValue<double>().Should().Be(0.04);
    }

    [Fact]
    public async Task The_confirmation_is_not_sent_to_the_api()
    {
        RecordingTransport transport = new();
        using EntKubeApiClient api = new("http://localhost", "token", transport: transport);

        await Tool("entkube_delete_cost_rate").Handler(api, new JsonObject
        {
            ["clusterId"] = "c1",
            ["confirm"] = "c1",
        }, CancellationToken.None);

        transport.Seen[0].PathAndQuery.Should().Be("/api/v1/cost-rates/c1");
        transport.Seen[0].Body.Should().BeNull();
    }

    [Fact]
    public async Task A_missing_required_argument_is_refused_by_name_before_anything_is_sent()
    {
        RecordingTransport transport = new();
        using EntKubeApiClient api = new("http://localhost", "token", transport: transport);

        Func<Task> call = () => Tool("entkube_list_cluster_components")
            .Handler(api, new JsonObject(), CancellationToken.None);

        (await call.Should().ThrowAsync<ArgumentException>()).WithMessage("*clusterId*");
        transport.Seen.Should().BeEmpty();
    }

    // ── Which document the tools come from ──

    /// <summary>Answers every request with one fixed response.</summary>
    private sealed class FixedTransport(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private static readonly JsonObject Embedded = new()
    {
        ["paths"] = new JsonObject(),
        ["info"] = new JsonObject { ["title"] = "embedded" },
    };

    [Fact]
    public async Task The_server_it_is_connected_to_describes_the_tools_when_it_declares_tiers()
    {
        // The live document matches the server exactly — a newer server's new routes are
        // tools, an older server's missing ones are not.
        using EntKubeApiClient api = new("http://localhost", "token",
            transport: new FixedTransport(HttpStatusCode.OK, Document().ToJsonString()));

        (JsonObject document, string source) = await ApiOperationCatalog.ChooseDocumentAsync(api, () => Embedded);

        source.Should().Contain("connected server");
        OpenApiToolCatalog.FromDocument(document).Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_server_too_old_to_declare_tiers_is_described_by_the_document_built_in()
    {
        // Its document would yield no tools at all, since an operation with no tier is left out.
        using EntKubeApiClient api = new("http://localhost", "token",
            transport: new FixedTransport(HttpStatusCode.OK, """{"paths":{"/api/v1/x":{"get":{"operationId":"X"}}}}"""));

        (JsonObject document, string source) = await ApiOperationCatalog.ChooseDocumentAsync(api, () => Embedded);

        document["info"]!["title"]!.GetValue<string>().Should().Be("embedded");
        source.Should().Contain("does not declare");
    }

    [Fact]
    public async Task An_unreachable_server_is_described_by_the_document_built_in_and_says_why()
    {
        using EntKubeApiClient api = new("http://localhost", "token",
            transport: new FixedTransport(HttpStatusCode.Unauthorized, "{}"));

        (JsonObject document, string source) = await ApiOperationCatalog.ChooseDocumentAsync(api, () => Embedded);

        document["info"]!["title"]!.GetValue<string>().Should().Be("embedded");
        source.Should().Contain("token");
    }

    [Fact]
    public async Task An_argument_given_as_a_number_or_boolean_is_accepted()
    {
        // Models routinely pass the right value in the wrong JSON type.
        RecordingTransport transport = new();
        using EntKubeApiClient api = new("http://localhost", "token", transport: transport);

        await Tool("entkube_list_cluster_components").Handler(api, new JsonObject
        {
            ["clusterId"] = 42,
            ["status"] = true,
        }, CancellationToken.None);

        transport.Seen[0].PathAndQuery.Should().Be("/api/v1/clusters/42/components?status=true");
    }
}
