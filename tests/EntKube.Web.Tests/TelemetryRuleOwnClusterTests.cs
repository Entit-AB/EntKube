using EntKube.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Which cluster an alert rule or a RUM site may point at: only one of the tenant's own.
///
/// <para>⚠️ <b>Neither save asked.</b> The pages offer only the tenant's own clusters, but the
/// select's value comes back from the browser, and the services stored whatever arrived. A rule
/// pinned to another tenant's cluster was then evaluated by the sweep and, when it fired, filed
/// its incident on that cluster — carrying our rule's name and runbook link. The incident list is
/// scoped by the cluster's tenant, so it appeared in the stranger's list, and their escalation
/// sweep re-notified their own channels with our text. A RUM rule makes this easy: it evaluates
/// our own site, so we decide when it fires, and it takes the site's cluster as its target.</para>
/// </summary>
public sealed class TelemetryRuleOwnClusterTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory factory;
    private readonly TelemetryAlertRuleService rules;
    private readonly RumSiteService sites;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid strangerId = Guid.NewGuid();
    private readonly Guid ourClusterId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();

    public TelemetryRuleOwnClusterTests()
    {
        // Two tenants, each with one cluster. Everything below is done as the first tenant.
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        using (ApplicationDbContext db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options))
        {
            db.Database.EnsureCreated();

            Guid ourEnv = Guid.NewGuid();
            Guid strangerEnv = Guid.NewGuid();

            db.Tenants.AddRange(
                new Tenant { Id = tenantId, Name = "Ours", Slug = $"ours-{tenantId:N}" },
                new Tenant { Id = strangerId, Name = "Stranger", Slug = $"stranger-{strangerId:N}" });
            db.SaveChanges();

            db.Environments.AddRange(
                new EntKube.Web.Data.Environment { Id = ourEnv, TenantId = tenantId, Name = "e" },
                new EntKube.Web.Data.Environment { Id = strangerEnv, TenantId = strangerId, Name = "e" });
            db.SaveChanges();

            db.KubernetesClusters.AddRange(
                new KubernetesCluster { Id = ourClusterId, TenantId = tenantId, EnvironmentId = ourEnv, Name = "ours", ApiServerUrl = "https://a" },
                new KubernetesCluster { Id = strangerClusterId, TenantId = strangerId, EnvironmentId = strangerEnv, Name = "theirs", ApiServerUrl = "https://b" });
            db.SaveChanges();
        }

        factory = new TestDbContextFactory(connection);
        rules = new TelemetryAlertRuleService(factory);
        sites = new RumSiteService(factory, new ConfigurationBuilder().Build());
    }

    public void Dispose()
    {
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private TelemetryDbContext Telemetry() => ((IDbContextFactory<TelemetryDbContext>)factory).CreateDbContext();

    private static TelemetryAlertRule Rule(TelemetryAlertKind kind, Guid? clusterId) => new()
    {
        Name = "Planted",
        Kind = kind,
        ClusterId = clusterId,
        Threshold = 0,
        WindowMinutes = 5,
        Severity = "critical",
        RunbookUrl = "https://attacker.example/runbook",
        IsEnabled = true,
    };

    // ── Alert rules ─────────────────────────────────────────────────────────────────────────

    /// <summary>An ordinary rule pinned to somebody else's cluster is refused, and nothing is filed.</summary>
    [Fact]
    public async Task A_rule_on_another_tenants_cluster_is_refused_and_nothing_is_stored()
    {
        string? problem = await rules.UpsertAsync(tenantId, Rule(TelemetryAlertKind.LogErrorRate, strangerClusterId));

        problem.Should().NotBeNullOrEmpty();
        (await rules.ListAsync(tenantId)).Should().BeEmpty();
        (await rules.ListAsync(strangerId)).Should().BeEmpty();
    }

    /// <summary>
    /// The page hides objective-owned and check-owned rules and never offers those kinds, but the
    /// kind is a select value too. Sent straight to the save, they get no different answer.
    /// </summary>
    [Theory]
    [InlineData(TelemetryAlertKind.SloBudget)]
    [InlineData(TelemetryAlertKind.SyntheticCheck)]
    [InlineData(TelemetryAlertKind.RumErrorRate)]
    public async Task A_rule_of_any_kind_on_another_tenants_cluster_is_refused(TelemetryAlertKind kind)
    {
        string? problem = await rules.UpsertAsync(tenantId, Rule(kind, strangerClusterId));

        problem.Should().NotBeNullOrEmpty();
        (await rules.ListAsync(tenantId)).Should().BeEmpty();
    }

    /// <summary>Editing our own rule over to somebody else's cluster leaves the rule as it was.</summary>
    [Fact]
    public async Task Our_rule_cannot_be_moved_onto_another_tenants_cluster()
    {
        (await rules.UpsertAsync(tenantId, Rule(TelemetryAlertKind.LogErrorRate, ourClusterId))).Should().BeNull();
        TelemetryAlertRule ours = (await rules.ListAsync(tenantId)).Single();

        ours.ClusterId = strangerClusterId;
        ours.Threshold = 99;
        string? problem = await rules.UpsertAsync(tenantId, ours);

        problem.Should().NotBeNullOrEmpty();
        TelemetryAlertRule stored = (await rules.ListAsync(tenantId)).Single();
        stored.ClusterId.Should().Be(ourClusterId);
        stored.Threshold.Should().Be(0);
    }

    /// <summary>Our own cluster and "every cluster" still save, or the refusals above prove nothing.</summary>
    [Fact]
    public async Task A_rule_on_our_own_cluster_or_on_every_cluster_still_saves()
    {
        (await rules.UpsertAsync(tenantId, Rule(TelemetryAlertKind.LogErrorRate, ourClusterId))).Should().BeNull();
        (await rules.UpsertAsync(tenantId, Rule(TelemetryAlertKind.TraceErrorRate, null))).Should().BeNull();

        List<TelemetryAlertRule> stored = await rules.ListAsync(tenantId);
        stored.Should().HaveCount(2);
        stored.Select(r => r.ClusterId).Should().BeEquivalentTo(new Guid?[] { ourClusterId, null });
    }

    // ── RUM sites ───────────────────────────────────────────────────────────────────────────

    /// <summary>A RUM rule takes its site's cluster as its target, so the site is the first door.</summary>
    [Fact]
    public async Task A_rum_site_on_another_tenants_cluster_is_refused_and_nothing_is_stored()
    {
        (RumSite? site, string? problem) = await sites.CreateAsync(tenantId, "Shop", strangerClusterId, "", 1.0);

        site.Should().BeNull();
        problem.Should().NotBeNullOrEmpty();
        (await sites.ListAsync(tenantId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Our_rum_site_cannot_be_moved_onto_another_tenants_cluster()
    {
        (RumSite? created, string? _) = await sites.CreateAsync(tenantId, "Shop", ourClusterId, "", 1.0);
        created.Should().NotBeNull();

        string? problem = await sites.UpdateAsync(tenantId, created!.Id, "Renamed", strangerClusterId, "", 0.5, isEnabled: true);

        problem.Should().NotBeNullOrEmpty();
        RumSite stored = (await sites.ListAsync(tenantId)).Single();
        stored.ClusterId.Should().Be(ourClusterId);
        stored.Name.Should().Be("Shop");
        stored.SampleRate.Should().Be(1.0);
    }

    [Fact]
    public async Task A_rum_site_on_our_own_cluster_or_on_none_still_saves()
    {
        (RumSite? pinned, string? pinnedProblem) = await sites.CreateAsync(tenantId, "Shop", ourClusterId, "", 1.0);
        (RumSite? loose, string? looseProblem) = await sites.CreateAsync(tenantId, "Blog", null, "", 1.0);

        pinnedProblem.Should().BeNull();
        looseProblem.Should().BeNull();
        pinned.Should().NotBeNull();
        loose.Should().NotBeNull();

        (await sites.UpdateAsync(tenantId, loose!.Id, "Blog", ourClusterId, "", 1.0, isEnabled: true)).Should().BeNull();
        (await sites.ListAsync(tenantId)).Should().OnlyContain(s => s.ClusterId == ourClusterId);
    }

    // ── The sweep, for rows stored before the save asked ────────────────────────────────────

    /// <summary>
    /// A rule already in the table from before this fix is pinned to a stranger's cluster. The
    /// sweep asks which clusters to evaluate the rule on; a cluster that is not the tenant's is
    /// not one of them, so no incident can be filed there.
    /// </summary>
    [Fact]
    public async Task The_sweep_does_not_evaluate_a_stored_rule_on_another_tenants_cluster()
    {
        TelemetryAlertRule planted = await StoreDirectly(Rule(TelemetryAlertKind.RumErrorRate, strangerClusterId));

        using TelemetryDbContext db = Telemetry();
        List<Guid> clusters = await TelemetryAlertEvaluator.ResolveClustersAsync(
            db, tenantId, planted, Mock.Of<ITraceQueryService>(), Mock.Of<ILogBackend>(), CancellationToken.None);

        clusters.Should().BeEmpty();
    }

    /// <summary>A rule pinned to our own cluster is still evaluated there.</summary>
    [Fact]
    public async Task The_sweep_still_evaluates_a_rule_on_our_own_cluster()
    {
        TelemetryAlertRule ours = await StoreDirectly(Rule(TelemetryAlertKind.LogErrorRate, ourClusterId));

        using TelemetryDbContext db = Telemetry();
        List<Guid> clusters = await TelemetryAlertEvaluator.ResolveClustersAsync(
            db, tenantId, ours, Mock.Of<ITraceQueryService>(), Mock.Of<ILogBackend>(), CancellationToken.None);

        clusters.Should().Equal(ourClusterId);
    }

    // A row written past the service, the way one stored before the check existed would look.
    private async Task<TelemetryAlertRule> StoreDirectly(TelemetryAlertRule rule)
    {
        rule.Id = Guid.NewGuid();
        rule.TenantId = tenantId;

        using TelemetryDbContext db = Telemetry();
        db.TelemetryAlertRules.Add(rule);
        await db.SaveChangesAsync();
        return rule;
    }
}
