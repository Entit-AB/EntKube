using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EntKube.ApiClient;
using EntKube.Cli;
using FluentAssertions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// <c>entkube api</c> reaches any operation the public API describes, without a command written
/// for it.
///
/// <para>The hand-written commands stay — they print tables an operator can read at a glance. But
/// each of them is one more thing to write for every new endpoint, and the API is about to grow by
/// dozens. <c>entkube api ListClusters</c>, <c>entkube api SetCostRate --cluster-id … --body …</c>:
/// the operation's own name, its own parameters as options, built from the same document the MCP
/// server reads. A new endpoint is reachable from the CLI the moment it is in the document.</para>
/// </summary>
public class CliApiCommandTests
{
    private static IReadOnlyList<ApiOperation> Operations() =>
        CliApiCommand.Operations(
            JsonNode.Parse(File.ReadAllText(ApiDocumentSnapshotTests.Path_))!.AsObject());

    /// <summary>Captures what a call sent, so the command runs without a server.</summary>
    private sealed class RecordingTransport(HttpStatusCode status = HttpStatusCode.OK, string body = "{}") : HttpMessageHandler
    {
        public List<(string Method, string PathAndQuery, string? Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request.Method.Method, request.RequestUri!.PathAndQuery, sent));

            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed record Run(int Exit, string Output, string Error, RecordingTransport Transport);

    private static async Task<Run> RunAsync(params string[] args)
    {
        RecordingTransport transport = new();
        using EntKubeApiClient api = new("http://localhost", "token", transport: transport);
        StringWriter output = new();
        StringWriter error = new();

        int exit = await CliApiCommand.RunAsync(args, Operations(), api, output, error, CancellationToken.None);

        return new Run(exit, output.ToString(), error.ToString(), transport);
    }

    // ── Which operations it reaches ──

    [Fact]
    public void It_reaches_every_operation_under_the_public_api()
    {
        List<string> ids = [.. Operations().Select(o => o.OperationId)];

        ids.Should().HaveCountGreaterThan(30, "an empty list would make every test below vacuous");
        ids.Should().Contain(["ListClusters", "SyncDeployment", "SetCostRate", "DeleteCostRate"]);
    }

    [Fact]
    public void It_does_not_reach_scim()
    {
        // SCIM is a directory connector's surface with a scope of its own; an operator CLI is not
        // that connector. Everything under /api/v1 is in, nothing else.
        Operations().Should().NotContain(o => o.OperationId.StartsWith("Scim", StringComparison.Ordinal));
    }

    // ── Naming an operation ──

    [Theory]
    [InlineData("ListClusters")]
    [InlineData("listclusters")]
    [InlineData("list-clusters")]
    public async Task An_operation_is_named_by_its_operation_id_in_any_case_or_kebab_case(string name)
    {
        Run run = await RunAsync(name);

        run.Exit.Should().Be(0, run.Error);
        run.Transport.Seen.Should().ContainSingle().Which.PathAndQuery.Should().Be("/api/v1/clusters");
    }

    [Fact]
    public async Task An_unknown_operation_is_a_usage_error_that_points_at_the_list()
    {
        Run run = await RunAsync("ListNonsense");

        run.Exit.Should().Be(2);
        run.Error.Should().Contain("entkube api list");
        run.Transport.Seen.Should().BeEmpty();
    }

    // ── Its arguments ──

    [Theory]
    [InlineData("--clusterId")]
    [InlineData("--cluster-id")]
    public async Task A_parameter_is_given_by_its_own_name_or_in_kebab_case(string option)
    {
        Run run = await RunAsync("ListClusterComponents", option, "c 1");

        run.Exit.Should().Be(0, run.Error);
        run.Transport.Seen.Single().PathAndQuery.Should().Be("/api/v1/clusters/c%201/components");
    }

    [Fact]
    public async Task A_query_parameter_goes_on_the_query_string()
    {
        Run run = await RunAsync("ListDeployments", "--app-id", "a1");

        run.Transport.Seen.Single().PathAndQuery.Should().Be("/api/v1/deployments?appId=a1");
    }

    [Fact]
    public async Task A_missing_required_parameter_is_a_usage_error_naming_the_option()
    {
        Run run = await RunAsync("ListClusterComponents");

        run.Exit.Should().Be(2);
        run.Error.Should().Contain("--cluster-id");
        run.Transport.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_body_is_given_as_json()
    {
        Run run = await RunAsync("SetCostRate", "--cluster-id", "c1", "--confirm", "c1",
            "--body", """{"cpuPerCoreHour":0.04}""");

        run.Exit.Should().Be(0, run.Error);
        run.Transport.Seen.Single().Method.Should().Be("PUT");
        JsonNode.Parse(run.Transport.Seen.Single().Body!)!["cpuPerCoreHour"]!.GetValue<double>().Should().Be(0.04);
    }

    [Fact]
    public async Task A_body_is_read_from_a_file_when_it_starts_with_an_at_sign()
    {
        string file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, """{"cpuPerCoreHour":0.05}""");

        try
        {
            Run run = await RunAsync("SetCostRate", "--cluster-id", "c1", "--confirm", "c1", "--body", "@" + file);

            run.Exit.Should().Be(0, run.Error);
            JsonNode.Parse(run.Transport.Seen.Single().Body!)!["cpuPerCoreHour"]!.GetValue<double>().Should().Be(0.05);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_a_usage_error_and_nothing_is_sent()
    {
        Run run = await RunAsync("SetCostRate", "--cluster-id", "c1", "--confirm", "c1", "--body", "{not json");

        run.Exit.Should().Be(2);
        run.Error.Should().Contain("--body");
        run.Transport.Seen.Should().BeEmpty();
    }

    // ── What cannot be undone ──

    [Fact]
    public async Task A_destructive_operation_without_confirm_is_refused_before_anything_is_sent()
    {
        Run run = await RunAsync("DeleteCostRate", "--cluster-id", "c1");

        run.Exit.Should().Be(2);
        run.Error.Should().Contain("--confirm c1");
        run.Transport.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_confirmation_naming_another_target_is_refused()
    {
        Run run = await RunAsync("DeleteCostRate", "--cluster-id", "c1", "--confirm", "c2");

        run.Exit.Should().Be(2);
        run.Transport.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_confirmed_destructive_operation_is_sent()
    {
        Run run = await RunAsync("DeleteCostRate", "--cluster-id", "c1", "--confirm", "c1");

        run.Exit.Should().Be(0, run.Error);
        run.Transport.Seen.Single().Should().Be(("DELETE", "/api/v1/cost-rates/c1", (string?)null));
    }

    // ── Finding out what there is ──

    [Fact]
    public async Task Listing_shows_each_operation_with_its_route_and_tier()
    {
        Run run = await RunAsync("list");

        run.Exit.Should().Be(0);
        run.Output.Should().Contain("ListClusters").And.Contain("GET /api/v1/clusters");
        run.Output.Should().Contain("DeleteCostRate").And.Contain("destructive");
        run.Transport.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task Help_for_an_operation_shows_what_it_does_and_the_options_it_takes()
    {
        Run run = await RunAsync("GetCostHistory", "--help");

        run.Exit.Should().Be(0);
        run.Output.Should().Contain("What the fleet ACTUALLY cost");
        run.Output.Should().Contain("--group-by");
        run.Transport.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refusal_from_the_api_exits_one_with_its_explanation()
    {
        RecordingTransport transport = new(HttpStatusCode.Forbidden, "{}");
        using EntKubeApiClient api = new("http://localhost", "token", transport: transport);
        StringWriter output = new();
        StringWriter error = new();

        int exit = await CliApiCommand.RunAsync(["ListClusters"], Operations(), api, output, error, CancellationToken.None);

        exit.Should().Be(1);
        error.ToString().Should().Contain("scope");
    }
}
