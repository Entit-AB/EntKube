using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using EntKube.Mcp;
using EntKube.Web.Services.Mcp;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// The MCP server EntKube hosts itself, at <c>/mcp</c>, so an agent can connect with a URL and an
/// API token instead of installing a binary.
///
/// <para>The story these tests tell: an agent posts a JSON-RPC message with its API token. The
/// endpoint checks the token, picks the tier from the address it was reached at, and hands the
/// message to the same <see cref="McpServer"/> the stdio binary runs. When a tool is called, the
/// server calls this application's own <c>/api/v1</c> with the agent's token — so the token's
/// scopes decide what happens, exactly as for any other client.</para>
///
/// <para>⚠️ Over HTTP against the real application, because the properties that matter here are
/// the pipeline's: which header authenticates, what the status codes are, and whether a tool call
/// really travels back through the token and scope checks.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public class HostedMcpEndpointTests(GeneratedOpenApiDocumentFixture fixture)
{
    private static string Message(string method, int? id = 1, JsonObject? parameters = null)
    {
        JsonObject message = new() { ["jsonrpc"] = "2.0", ["method"] = method };

        if (id is not null)
        {
            message["id"] = id;
        }

        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        return message.ToJsonString();
    }

    private static JsonObject CallTool(string name, JsonObject? arguments = null) => new()
    {
        ["name"] = name,
        ["arguments"] = arguments ?? new JsonObject(),
    };

    /// <summary>Posts one message to <paramref name="path"/> as the holder of <paramref name="scope"/>.</summary>
    private async Task<(HttpStatusCode Status, HttpResponseMessage Response, string Body)> PostAsync(
        string path, string body, string? scope = ApiScopes.FleetRead, Action<HttpRequestMessage>? adjust = null)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        // A Streamable HTTP client says it will take either a JSON answer or an event stream.
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        if (scope is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.TokenPerScope[scope]);
        }

        adjust?.Invoke(request);

        HttpResponseMessage response = await fixture.SendAsync(request);
        return (response.StatusCode, response, await response.Content.ReadAsStringAsync());
    }

    private static JsonObject Json(string body) => JsonNode.Parse(body)!.AsObject();

    private static string ToolText(string body) =>
        Json(body)["result"]!["content"]![0]!["text"]!.GetValue<string>();

    private async Task<List<JsonObject>> ListToolsAsync(string path)
    {
        (HttpStatusCode status, _, string body) = await PostAsync(path, Message("tools/list"));
        status.Should().Be(HttpStatusCode.OK, body);
        return [.. Json(body)["result"]!["tools"]!.AsArray().Select(t => t!.AsObject())];
    }

    // ── Who may connect ──

    [Fact]
    public async Task A_message_without_a_token_is_refused_and_told_to_bring_a_bearer_token()
    {
        (HttpStatusCode status, HttpResponseMessage response, _) =
            await PostAsync("/mcp", Message("initialize"), scope: null);

        status.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Select(h => h.Scheme).Should().Contain("Bearer");
    }

    [Fact]
    public async Task A_token_that_does_not_exist_is_refused()
    {
        (HttpStatusCode status, _, _) = await PostAsync("/mcp", Message("initialize"), scope: null,
            adjust: r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "ekp_not_a_real_token"));

        status.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// A browser page on another site must not be able to drive this endpoint. A bearer token is
    /// never sent by a browser on its own, which is most of the defence; refusing a foreign Origin
    /// is the rest, and the MCP specification requires it of an HTTP server.
    /// </summary>
    [Fact]
    public async Task A_message_from_a_web_page_on_another_site_is_refused()
    {
        (HttpStatusCode status, _, _) = await PostAsync("/mcp", Message("initialize"),
            adjust: r => r.Headers.Add("Origin", "https://evil.example"));

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_message_from_this_sites_own_pages_is_accepted()
    {
        (HttpStatusCode status, _, _) = await PostAsync("/mcp", Message("initialize"),
            adjust: r => r.Headers.Add("Origin", "http://localhost"));

        status.Should().Be(HttpStatusCode.OK);
    }

    // ── The conversation ──

    [Fact]
    public async Task Initialize_is_answered_as_json_by_the_entkube_server()
    {
        (HttpStatusCode status, HttpResponseMessage response, string body) = await PostAsync(
            "/mcp", Message("initialize", parameters: new JsonObject { ["protocolVersion"] = "2025-06-18" }));

        status.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        Json(body)["result"]!["serverInfo"]!["name"]!.GetValue<string>().Should().Be("entkube");
        Json(body)["result"]!["protocolVersion"]!.GetValue<string>().Should().Be("2025-06-18");
    }

    /// <summary>
    /// A notification takes no answer. Over HTTP that is a 202 with no body; a JSON body here
    /// would be a reply to something that asked for none.
    /// </summary>
    [Fact]
    public async Task A_notification_is_accepted_with_no_body()
    {
        (HttpStatusCode status, _, string body) =
            await PostAsync("/mcp", Message("notifications/initialized", id: null));

        status.Should().Be(HttpStatusCode.Accepted);
        body.Should().BeEmpty();
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_a_parse_error()
    {
        (HttpStatusCode status, _, string body) = await PostAsync("/mcp", "{ not json");

        status.Should().Be(HttpStatusCode.BadRequest);
        Json(body)["error"]!["code"]!.GetValue<int>().Should().Be(McpProtocol.ParseError);
    }

    /// <summary>
    /// The 2025-03-26 revision lets a client send several messages in one array. Each is
    /// answered, in one array, and notifications in it get no entry.
    /// </summary>
    [Fact]
    public async Task A_batch_is_answered_message_by_message()
    {
        string batch = $"[{Message("ping", 1)},{Message("notifications/initialized", id: null)},{Message("ping", 2)}]";

        (HttpStatusCode status, _, string body) = await PostAsync("/mcp", batch);

        status.Should().Be(HttpStatusCode.OK, body);
        JsonArray answers = JsonNode.Parse(body)!.AsArray();
        answers.Select(a => a!["id"]!.GetValue<int>()).Should().Equal(1, 2);
    }

    /// <summary>
    /// Once a client has agreed a revision it names it on every request. One this server never
    /// agreed to means the two sides disagree about the protocol, and guessing would be worse.
    /// </summary>
    [Fact]
    public async Task A_request_naming_a_protocol_revision_this_server_does_not_speak_is_refused()
    {
        (HttpStatusCode status, _, _) = await PostAsync("/mcp", Message("ping"),
            adjust: r => r.Headers.Add("MCP-Protocol-Version", "1999-01-01"));

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// The server pushes nothing on its own, so it offers no event stream to listen to, and it
    /// keeps no session to end. Both are answered 405, which the specification names for this.
    /// </summary>
    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task Methods_for_a_stream_or_a_session_are_not_offered(string method)
    {
        using HttpRequestMessage request = new(new HttpMethod(method), "/mcp");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.TokenPerScope[ApiScopes.FleetRead]);

        using HttpResponseMessage response = await fixture.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    // ── Three addresses, three tiers ──

    [Fact]
    public async Task The_plain_address_shows_only_tools_that_change_nothing()
    {
        List<JsonObject> tools = await ListToolsAsync("/mcp");

        tools.Should().NotBeEmpty();
        tools.Should().OnlyContain(t => t["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        tools.Select(t => t["name"]!.GetValue<string>()).Should().Contain("entkube_get_whoami");
    }

    [Fact]
    public async Task The_write_address_adds_writes_but_nothing_destructive()
    {
        List<JsonObject> tools = await ListToolsAsync("/mcp/write");

        tools.Should().Contain(t => !t["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        tools.Should().NotContain(t => t["annotations"]!["destructiveHint"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_destructive_address_adds_the_destructive_tools()
    {
        List<JsonObject> tools = await ListToolsAsync("/mcp/destructive");

        tools.Select(t => t["name"]!.GetValue<string>()).Should().Contain("entkube_delete_cost_rate");
    }

    [Fact]
    public async Task A_hidden_tool_names_the_address_that_offers_it()
    {
        (_, _, string body) = await PostAsync("/mcp", Message("tools/call", parameters: CallTool("entkube_sync_deployment")));

        ToolText(body).Should().Contain("/mcp/write");
    }

    [Fact]
    public async Task An_address_that_is_not_a_tier_does_not_exist()
    {
        (HttpStatusCode status, _, string body) = await PostAsync("/mcp/everything", Message("tools/list"));

        // 405 rather than 404 is the application's, not this endpoint's: its pages answer GET on
        // any path, so a POST to a path nothing else takes is "wrong method". Either way, no MCP
        // server answered.
        status.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
        body.Should().NotContain("jsonrpc");
    }

    // ── A tool call goes back through the API, as the caller ──

    /// <summary>
    /// The whole round trip: the tool's request reaches <c>/api/v1/whoami</c> carrying the
    /// agent's own token, so the answer names the agent's tenant and the scope it holds.
    /// </summary>
    [Fact]
    public async Task A_tool_call_reaches_the_api_as_the_caller()
    {
        (HttpStatusCode status, _, string body) =
            await PostAsync("/mcp", Message("tools/call", parameters: CallTool("entkube_get_whoami")));

        status.Should().Be(HttpStatusCode.OK, body);
        Json(body)["result"]!["isError"]!.GetValue<bool>().Should().BeFalse(body);

        string text = ToolText(body);
        text.Should().Contain(fixture.TokenTenantId.ToString());
        text.Should().Contain(ApiScopes.FleetRead);
    }

    /// <summary>
    /// The token, not the endpoint, is the authority. A read tool shown at the plain address
    /// still answers "lacks the scope" when the token does not hold it.
    /// </summary>
    [Fact]
    public async Task A_tool_the_token_has_no_scope_for_is_refused_by_the_api()
    {
        (_, _, string body) = await PostAsync("/mcp",
            Message("tools/call", parameters: CallTool("entkube_list_clusters")), scope: ApiScopes.ConfigRead);

        Json(body)["result"]!["isError"]!.GetValue<bool>().Should().BeTrue(body);
        ToolText(body).Should().Contain("lacks the scope");
    }
}

/// <summary>
/// Where the hosted server finds this application's own API: the address Kestrel listens on,
/// written so a connection can be made to it.
/// </summary>
public class McpLoopbackAddressTests
{
    [Theory]
    [InlineData("http://[::]:8080", "http://127.0.0.1:8080/")]
    [InlineData("http://0.0.0.0:8080", "http://127.0.0.1:8080/")]
    [InlineData("http://+:80", "http://127.0.0.1/")]
    [InlineData("http://*:5000", "http://127.0.0.1:5000/")]
    [InlineData("http://localhost:5000", "http://localhost:5000/")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000/")]
    public void A_listening_address_becomes_one_that_can_be_dialled(string listening, string expected)
    {
        McpLoopback.BaseAddressFrom([listening])!.ToString().Should().Be(expected);
    }

    [Fact]
    public void Plain_http_is_preferred_so_the_call_needs_no_certificate()
    {
        McpLoopback.BaseAddressFrom(["https://[::]:8443", "http://[::]:8080"])!.ToString()
            .Should().Be("http://127.0.0.1:8080/");
    }

    [Fact]
    public void Https_is_used_when_it_is_all_there_is()
    {
        McpLoopback.BaseAddressFrom(["https://localhost:8443"])!.ToString()
            .Should().Be("https://localhost:8443/");
    }

    [Fact]
    public void A_unix_socket_cannot_be_dialled_over_http_and_is_skipped()
    {
        McpLoopback.BaseAddressFrom(["http://unix:/run/entkube.sock"]).Should().BeNull();
    }
}
