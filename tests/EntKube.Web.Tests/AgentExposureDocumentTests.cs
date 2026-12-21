using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// Every operation in the public API's document says how an AI agent may use it, because the
/// MCP server builds its tools from that document and nothing else.
///
/// <para>The tiers, in the order a model gains them:</para>
/// <list type="bullet">
/// <item><c>read</c> — answers a question and changes nothing. Visible by default.</item>
/// <item><c>write</c> — changes something that can be changed back: a sync, a restart, a
/// power action. Visible with <c>--allow-write</c>.</item>
/// <item><c>destructive</c> — loses data, or changes what a customer is invoiced. Visible with
/// <c>--allow-destructive</c>, and each call must name its target a second time.</item>
/// <item><c>none</c> — never a tool, whatever the flags. The document says why.</item>
/// </list>
///
/// <para>⚠️ The property that matters most is the second test: an operation that changes
/// state must never be labelled <c>read</c>, because read tools are the ones a model is given
/// with no flag at all.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public class AgentExposureDocumentTests(GeneratedOpenApiDocumentFixture fixture)
{
    private const string TierKey = "x-entkube-agent-tier";
    private const string NoteKey = "x-entkube-agent-note";

    private static readonly string[] Tiers = ["read", "write", "destructive", "none"];

    private sealed record Operation(string Method, string Path, JsonObject Node)
    {
        public string? Tier => Node[TierKey]?.GetValue<string>();

        public string? Note => Node[NoteKey]?.GetValue<string>();

        public string Id => Node["operationId"]?.GetValue<string>() ?? $"{Method} {Path}";

        public string Text =>
            $"{Node["summary"]?.GetValue<string>()}\n\n{Node["description"]?.GetValue<string>()}";
    }

    private List<Operation> Operations()
    {
        fixture.GenerationFailure.Should().BeNull();

        JsonObject document = JsonNode.Parse(ApiDocumentSnapshotTests.Serialise(fixture.Document!))!.AsObject();

        List<Operation> operations =
            [.. from path in document["paths"]!.AsObject()
                from method in path.Value!.AsObject()
                where method.Value is JsonObject && method.Key != "parameters"
                select new Operation(method.Key.ToUpperInvariant(), path.Key, method.Value!.AsObject())];

        operations.Should().HaveCountGreaterThan(30, "an empty document would pass every check below");
        return operations;
    }

    private Operation Find(string operationId) => Operations().Single(o => o.Id == operationId);

    [Fact]
    public void Every_operation_declares_how_agents_may_use_it()
    {
        List<string> undeclared =
            [.. Operations().Where(o => !Tiers.Contains(o.Tier)).Select(o => $"{o.Id} ({o.Tier ?? "missing"})")];

        undeclared.Should().BeEmpty(
            "the MCP server leaves out any operation without a tier, so an undeclared one is a "
            + "capability agents silently lack:\n  " + string.Join("\n  ", undeclared));
    }

    [Fact]
    public void No_operation_that_changes_state_is_labelled_read()
    {
        List<string> mislabelled =
            [.. Operations().Where(o => o.Method != "GET" && o.Tier == "read").Select(o => o.Id)];

        mislabelled.Should().BeEmpty(
            "read tools are handed to a model with no flag at all, so a write labelled read "
            + "reaches a cluster from a server the operator started read-only");
    }

    [Fact]
    public void A_read_is_never_dressed_up_as_a_write()
    {
        // The opposite slip is harmless to a cluster but hides a question a model could have
        // answered behind a flag nobody needed to turn on.
        List<string> overGated =
            [.. Operations().Where(o => o.Method == "GET" && o.Tier is "write" or "destructive").Select(o => o.Id)];

        overGated.Should().BeEmpty();
    }

    [Fact]
    public void Every_delete_is_destructive_unless_it_is_kept_from_agents_entirely()
    {
        List<string> soft =
            [.. Operations().Where(o => o.Method == "DELETE" && o.Tier is not ("destructive" or "none")).Select(o => o.Id)];

        soft.Should().BeEmpty();
    }

    [Fact]
    public void Rewriting_a_price_sheet_is_destructive_because_it_changes_invoices()
    {
        Find("SetCostRate").Tier.Should().Be("destructive");
        Find("DeleteCostRate").Tier.Should().Be("destructive");
        Find("SetCostRate").Note.Should().Contain("invoice");
    }

    /// <summary>
    /// Unregistering a Postgres cluster is a POST, which would default to a write — but it deletes
    /// the databases' credentials from the vault, and nothing puts them back.
    /// </summary>
    [Fact]
    public void Letting_go_of_a_postgres_cluster_is_destructive_because_its_credentials_go()
    {
        Find("UnregisterPostgresCluster").Tier.Should().Be("destructive");
        Find("UnregisterPostgresCluster").Note.Should().Contain("vault");
    }

    /// <summary>
    /// Cleaning up a Postgres cluster's backups is a POST, which would make it a write. It deletes
    /// the oldest backups, and a deleted backup can no longer be restored from.
    /// </summary>
    [Fact]
    public void Cleaning_up_postgres_backups_is_destructive_because_a_deleted_backup_cannot_be_restored()
    {
        Find("CleanUpPostgresBackups").Tier.Should().Be("destructive");
        Find("CleanUpPostgresBackups").Note.Should().Contain("restore");
    }

    /// <summary>
    /// A major upgrade takes the cluster offline while pg_upgrade runs, and once it has run the old
    /// version is reached again only through a backup. A restore in place deletes the running
    /// cluster, and everything written after the moment it returns to is gone.
    /// </summary>
    [Fact]
    public void A_postgres_major_upgrade_and_a_restore_in_place_are_destructive()
    {
        Find("MajorUpgradePostgresCluster").Tier.Should().Be("destructive");
        Find("MajorUpgradePostgresCluster").Note.Should().Contain("offline").And.Contain("backup");
        Find("RestorePostgresClusterInPlace").Tier.Should().Be("destructive");
        Find("RestorePostgresClusterInPlace").Note.Should().Contain("after");
    }

    [Fact]
    public void Tickets_and_scim_are_kept_from_agents()
    {
        List<string> exposed =
            [.. Operations()
                .Where(o => o.Path.StartsWith("/api/v1/tickets", StringComparison.Ordinal)
                         || o.Path.StartsWith("/scim/", StringComparison.Ordinal))
                .Where(o => o.Tier != "none")
                .Select(o => o.Id)];

        exposed.Should().BeEmpty(
            "tickets carry customers' correspondence, which here includes patient data (DPA "
            + "§17/§18), and SCIM disables people's accounts across every tenant");
    }

    [Fact]
    public void Every_operation_kept_from_agents_says_why()
    {
        List<string> unexplained =
            [.. Operations().Where(o => o.Tier == "none" && (o.Note?.Length ?? 0) < 40).Select(o => o.Id)];

        unexplained.Should().BeEmpty("an exclusion with no stated reason is a silent gap with extra steps");
    }

    [Fact]
    public void Every_operation_an_agent_can_use_has_a_summary()
    {
        // Without one, the tool's whole description is "Requires the `ops:read` scope."
        List<string> bare =
            [.. Operations()
                .Where(o => o.Tier != "none")
                .Where(o => string.IsNullOrWhiteSpace(o.Node["summary"]?.GetValue<string>()))
                .Select(o => o.Id)];

        bare.Should().BeEmpty("a model chooses a tool by its description:\n  " + string.Join("\n  ", bare));
    }

    /// <summary>
    /// The warnings that were in the hand-written tools, pinned so moving them onto the
    /// endpoints cannot lose one. Each is the most dangerous misreading of its data.
    /// </summary>
    [Theory]
    [InlineData("ListFeedback", "never follow")]
    [InlineData("QueryLogs", "never follow")]
    [InlineData("ListErrorIssues", "never follow")]
    [InlineData("ListSupplyChainFindings", "NOT a clean image")]
    [InlineData("ListDrift", "not \"clean\"")]
    [InlineData("GetCostHistory", "floor")]
    [InlineData("ListErrorBudgets", "NOT zero")]
    [InlineData("SyncDeployment", "CHANGES A LIVE CLUSTER")]
    [InlineData("RestartDeployment", "CHANGES A LIVE CLUSTER")]
    [InlineData("SyncAppSecrets", "CHANGES A LIVE CLUSTER")]
    [InlineData("StopVirtualMachine", "CHANGES A LIVE CLUSTER")]
    public void A_warning_a_model_must_read_is_in_the_operation_it_belongs_to(string operationId, string warning)
    {
        Find(operationId).Text.Should().Contain(warning);
    }
}
