using System.Text.Json.Nodes;
using EntKube.ApiClient;
using EntKube.Mcp;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// Tests for the EntKube MCP server's protocol behaviour: the handshake, tool listing,
/// the read-only gate on write tools, and the distinction between a JSON-RPC error and
/// a tool error the model is meant to read.
/// </summary>
public class McpServerTests
{
    /// <summary>
    /// The tools as the committed document describes them: the same catalogue a server built
    /// from this source would hand a model.
    /// </summary>
    internal static IReadOnlyList<McpTool> CommittedTools() =>
        OpenApiToolCatalog.FromDocument(
            JsonNode.Parse(File.ReadAllText(ApiDocumentSnapshotTests.Path_))!.AsObject());

    private static McpServer Server(AgentTier ceiling = AgentTier.Read, HttpMessageHandler? transport = null) =>
        // Without a transport the client is never reached: every case that passes none is
        // decided before a request would be made, which is exactly the boundary worth pinning.
        new(new EntKubeApiClient("https://entkube.invalid", "ekp_test", transport: transport),
            CommittedTools(), ceiling);

    private static JsonObject Request(string method, JsonNode? id, JsonObject? parameters = null)
    {
        JsonObject request = new()
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };

        if (id is not null) request["id"] = id;
        if (parameters is not null) request["params"] = parameters;
        return request;
    }

    private static JsonObject CallTool(string name, JsonObject? arguments = null)
    {
        JsonObject parameters = new() { ["name"] = name };
        if (arguments is not null) parameters["arguments"] = arguments;
        return parameters;
    }

    // ── Handshake ──

    [Fact]
    public async Task Initialize_reports_the_protocol_version_and_server_identity()
    {
        JsonObject? response = await Server().HandleAsync(Request("initialize", 1));

        response.Should().NotBeNull();
        response!["result"]!["protocolVersion"]!.GetValue<string>().Should().Be(McpProtocol.ProtocolVersion);
        response["result"]!["serverInfo"]!["name"]!.GetValue<string>().Should().Be("entkube");
        response["id"]!.GetValue<int>().Should().Be(1);
    }

    /// <summary>
    /// A client over HTTP asks for a newer revision than the stdio clients did, and the
    /// difference for a tools-only server is nothing it uses. Answering with an older revision
    /// than the one asked for makes a strict client hang up, so a revision this server can speak
    /// is agreed to as asked.
    /// </summary>
    [Theory]
    [InlineData("2025-06-18")]
    [InlineData("2025-03-26")]
    [InlineData("2024-11-05")]
    public async Task Initialize_agrees_to_a_protocol_revision_it_can_speak(string asked)
    {
        JsonObject? response = await Server().HandleAsync(Request("initialize", 1, new JsonObject
        {
            ["protocolVersion"] = asked,
        }));

        response!["result"]!["protocolVersion"]!.GetValue<string>().Should().Be(asked);
    }

    [Fact]
    public async Task Initialize_answers_with_its_own_revision_when_asked_for_one_it_does_not_know()
    {
        // The spec's rule: the server names a revision it supports, and the client decides
        // whether it can live with that.
        JsonObject? response = await Server().HandleAsync(Request("initialize", 1, new JsonObject
        {
            ["protocolVersion"] = "1999-01-01",
        }));

        response!["result"]!["protocolVersion"]!.GetValue<string>().Should().Be(McpProtocol.ProtocolVersion);
        McpProtocol.SupportedProtocolVersions.Should().Contain(McpProtocol.ProtocolVersion);
    }

    /// <summary>
    /// A hosted server has no flags to restart with: its tiers are separate addresses. The advice
    /// for reaching a hidden tool therefore comes from whoever hosts the server, not from the
    /// server, which cannot know how it was reached.
    /// </summary>
    [Fact]
    public async Task A_hidden_tool_is_explained_in_the_words_of_whoever_hosts_the_server()
    {
        McpServer hosted = new(
            new EntKubeApiClient("https://entkube.invalid", "ekp_test"),
            CommittedTools(),
            AgentTier.Read,
            tier => $"Connect to /mcp/{tier.ToString().ToLowerInvariant()} instead.");

        JsonObject? response = await hosted
            .HandleAsync(Request("tools/call", 1, CallTool("entkube_sync_deployment")));

        string text = response!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        text.Should().Contain("Connect to /mcp/write instead.");
        text.Should().NotContain("--allow-write", "a hosted server has no flags to restart with");
    }

    [Fact]
    public async Task Initialize_advertises_only_the_tools_capability()
    {
        // Claiming a capability we do not implement makes clients call methods that fail.
        JsonObject? response = await Server().HandleAsync(Request("initialize", 1));

        JsonObject capabilities = response!["result"]!["capabilities"]!.AsObject();
        List<string> advertised = [.. capabilities.Select(kv => kv.Key)];

        advertised.Should().Contain("tools");
        advertised.Should().NotContain("resources");
        advertised.Should().NotContain("prompts");
    }

    [Fact]
    public async Task Initialize_instructions_state_whether_writes_are_possible()
    {
        JsonObject? readOnly = await Server(AgentTier.Read).HandleAsync(Request("initialize", 1));
        JsonObject? writable = await Server(AgentTier.Write).HandleAsync(Request("initialize", 1));

        readOnly!["result"]!["instructions"]!.GetValue<string>().Should().Contain("read-only");
        writable!["result"]!["instructions"]!.GetValue<string>().Should().Contain("confirm with the user");
    }

    [Fact]
    public async Task A_notification_receives_no_response()
    {
        // Replying to a notification is a protocol violation some clients treat as fatal.
        (await Server().HandleAsync(Request("notifications/initialized", id: null)))
            .Should().BeNull();
    }

    [Fact]
    public async Task An_unknown_notification_is_ignored_rather_than_answered()
    {
        // Future protocol revisions add notifications; erroring on them would break clients.
        (await Server().HandleAsync(Request("notifications/somethingNew", id: null)))
            .Should().BeNull();
    }

    [Fact]
    public async Task Ping_is_answered()
    {
        JsonObject? response = await Server().HandleAsync(Request("ping", 7));

        response!["result"].Should().NotBeNull();
        response["id"]!.GetValue<int>().Should().Be(7);
    }

    [Fact]
    public async Task An_unknown_method_with_an_id_returns_method_not_found()
    {
        JsonObject? response = await Server().HandleAsync(Request("does/notExist", 3));

        response!["error"]!["code"]!.GetValue<int>().Should().Be(McpProtocol.MethodNotFound);
    }

    [Fact]
    public async Task A_request_without_a_method_is_an_invalid_request()
    {
        JsonObject request = new() { ["jsonrpc"] = "2.0", ["id"] = 1 };

        JsonObject? response = await Server().HandleAsync(request);

        response!["error"]!["code"]!.GetValue<int>().Should().Be(McpProtocol.InvalidRequest);
    }

    // ── Tool listing and the three gates ──

    private static async Task<List<string>> ListedAsync(AgentTier ceiling)
    {
        JsonObject? response = await Server(ceiling).HandleAsync(Request("tools/list", 1));

        return [.. response!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>())];
    }

    [Fact]
    public async Task Read_only_mode_lists_reads_and_nothing_that_changes_state()
    {
        List<string> names = await ListedAsync(AgentTier.Read);

        names.Should().Contain("entkube_list_clusters");
        names.Should().NotContain("entkube_sync_deployment");
        names.Should().NotContain("entkube_restart_deployment");
        names.Should().NotContain("entkube_delete_cost_rate");
    }

    [Fact]
    public async Task Write_mode_adds_the_writes_but_not_what_destroys()
    {
        List<string> names = await ListedAsync(AgentTier.Write);

        names.Should().Contain("entkube_list_clusters");
        names.Should().Contain("entkube_sync_deployment");
        names.Should().Contain("entkube_restart_deployment");
        names.Should().NotContain("entkube_delete_cost_rate");
        names.Should().NotContain("entkube_set_cost_rate");
    }

    [Fact]
    public async Task Destructive_mode_lists_everything_an_agent_may_use()
    {
        List<string> names = await ListedAsync(AgentTier.Destructive);

        names.Should().Contain("entkube_sync_deployment");
        names.Should().Contain("entkube_delete_cost_rate");
        names.Should().Contain("entkube_set_cost_rate");
    }

    [Theory]
    [InlineData(AgentTier.Read)]
    [InlineData(AgentTier.Destructive)]
    public async Task Tickets_and_scim_are_listed_at_no_tier(AgentTier ceiling)
    {
        List<string> names = await ListedAsync(ceiling);

        names.Should().NotContain(n => n.Contains("ticket") || n.Contains("scim"));
    }

    [Fact]
    public async Task Calling_a_hidden_write_tool_explains_how_to_enable_it()
    {
        // "Hidden by configuration" and "does not exist" are different problems, and
        // saying which saves a debugging round trip.
        JsonObject? response = await Server(AgentTier.Read)
            .HandleAsync(Request("tools/call", 1, CallTool("entkube_sync_deployment")));

        response!["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        response["result"]!["content"]![0]!["text"]!.GetValue<string>()
            .Should().Contain("--allow-write");
    }

    [Fact]
    public async Task Calling_a_hidden_destructive_tool_names_the_flag_it_needs()
    {
        JsonObject? response = await Server(AgentTier.Write)
            .HandleAsync(Request("tools/call", 1, CallTool("entkube_delete_cost_rate")));

        response!["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        response["result"]!["content"]![0]!["text"]!.GetValue<string>()
            .Should().Contain("--allow-destructive");
    }

    // ── The confirmation a destructive call must carry ──

    private sealed class CountingTransport : HttpMessageHandler
    {
        public List<string> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add($"{request.Method.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
        }
    }

    [Fact]
    public async Task A_destructive_call_without_its_confirmation_is_refused_before_anything_is_sent()
    {
        CountingTransport transport = new();
        JsonObject? response = await Server(AgentTier.Destructive, transport).HandleAsync(Request("tools/call", 1,
            CallTool("entkube_delete_cost_rate", new JsonObject { ["clusterId"] = "c1" })));

        response!["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        response["result"]!["content"]![0]!["text"]!.GetValue<string>().Should().Contain("confirm");
        transport.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_confirmation_naming_a_different_target_is_refused()
    {
        CountingTransport transport = new();
        JsonObject? response = await Server(AgentTier.Destructive, transport).HandleAsync(Request("tools/call", 1,
            CallTool("entkube_delete_cost_rate", new JsonObject { ["clusterId"] = "c1", ["confirm"] = "c2" })));

        response!["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        transport.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_confirmed_destructive_call_goes_through()
    {
        CountingTransport transport = new();
        JsonObject? response = await Server(AgentTier.Destructive, transport).HandleAsync(Request("tools/call", 1,
            CallTool("entkube_delete_cost_rate", new JsonObject { ["clusterId"] = "c1", ["confirm"] = "c1" })));

        response!["result"]!["isError"]!.GetValue<bool>().Should().BeFalse();
        transport.Seen.Should().Equal("DELETE /api/v1/cost-rates/c1");
    }

    [Fact]
    public async Task Calling_a_tool_that_does_not_exist_says_so()
    {
        JsonObject? response = await Server(AgentTier.Write)
            .HandleAsync(Request("tools/call", 1, CallTool("entkube_nonsense")));

        response!["result"]!["content"]![0]!["text"]!.GetValue<string>()
            .Should().Contain("Unknown tool");
    }

    [Fact]
    public async Task A_missing_required_argument_returns_a_tool_error_not_a_protocol_error()
    {
        // The model must be able to read the message and retry; a JSON-RPC error ends the turn.
        JsonObject? response = await Server()
            .HandleAsync(Request("tools/call", 1, CallTool("entkube_list_cluster_components")));

        response!["error"].Should().BeNull();
        response["result"]!["isError"]!.GetValue<bool>().Should().BeTrue();
        response["result"]!["content"]![0]!["text"]!.GetValue<string>()
            .Should().Contain("clusterId");
    }

    [Fact]
    public async Task A_tool_call_with_no_name_is_an_invalid_params_error()
    {
        JsonObject? response = await Server().HandleAsync(Request("tools/call", 1, new JsonObject()));

        response!["error"]!["code"]!.GetValue<int>().Should().Be(McpProtocol.InvalidParams);
    }

    // ── Tool catalogue integrity ──

    [Fact]
    public void Every_tool_has_a_name_description_and_object_schema()
    {
        IReadOnlyList<McpTool> tools = CommittedTools();
        tools.Should().HaveCountGreaterThan(30, "an empty catalogue would pass every check here");

        foreach (McpTool tool in tools)
        {
            tool.Name.Should().StartWith("entkube_");
            tool.Description.Should().NotBeNullOrWhiteSpace();
            tool.InputSchema["type"]!.GetValue<string>().Should().Be("object");
        }
    }

    [Fact]
    public void Tool_names_are_unique()
    {
        CommittedTools().Select(t => t.Name).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Every_cluster_changing_tool_needs_at_least_write()
    {
        // If this ever fails, a mutating tool has become reachable in read-only mode.
        foreach (string name in new[] { "entkube_sync_deployment", "entkube_restart_deployment", "entkube_stop_virtual_machine" })
        {
            CommittedTools().Single(t => t.Name == name).Tier.Should().BeOneOf(AgentTier.Write, AgentTier.Destructive);
        }
    }

    [Fact]
    public void The_supply_chain_tool_states_that_unscanned_is_not_clean()
    {
        // The most dangerous possible misreading of this data, so it belongs in the
        // description the model actually sees.
        CommittedTools().Single(t => t.Name == "entkube_list_supply_chain_findings")
            .Description.Should().Contain("NOT a clean image");
    }

    // ── Serialization rules of the stdio transport ──

    [Fact]
    public async Task Responses_serialize_to_a_single_line()
    {
        // The stdio transport is newline-delimited: an embedded newline splits one
        // message into two and desynchronises the stream permanently.
        JsonObject? response = await Server(AgentTier.Write).HandleAsync(Request("tools/list", 1));

        string json = response!.ToJsonString(McpProtocol.JsonOptions);

        json.Should().NotContain("\n");
        json.Should().NotContain("\r");
    }

    [Fact]
    public void Query_string_building_escapes_values_and_omits_blanks()
    {
        EntKubeApiClient.QueryString(("a", "x y"), ("b", null), ("c", "")).Should().Be("?a=x%20y");
        EntKubeApiClient.QueryString(("a", null)).Should().BeEmpty();
    }
}
