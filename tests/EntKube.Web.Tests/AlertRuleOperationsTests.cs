using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EntKube.Web.Tests;

/// <summary>
/// The Alerting tab's routing rules and telemetry alert rules through the API, below the HTTP layer:
/// what is taken, what is refused and why, and what a stranger's rule is answered as.
///
/// <para>The story: a tenant runs a production cluster with a pager channel, an ops channel, and a
/// RUM site for its shop linked to production; a second RUM site has no cluster linked yet. One of
/// the tenant's customers keeps a channel of their own in the portal. The tenant has a routing rule
/// sending critical alerts to the pager, a telemetry rule watching billing's error logs, and a rule
/// a synthetic check owns. A second tenant has a cluster, a channel, a RUM site and rules of its own,
/// which every operation here must treat as though they did not exist.</para>
/// </summary>
public sealed class AlertRuleOperationsTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly AlertRuleOperationsApi sut;

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid production = Guid.NewGuid();
    private readonly Guid pager = Guid.NewGuid();
    private readonly Guid ops = Guid.NewGuid();
    private readonly Guid customersChannel = Guid.NewGuid();
    private readonly Guid shopSite = Guid.NewGuid();
    private readonly Guid unlinkedSite = Guid.NewGuid();
    private readonly Guid criticalRule = Guid.NewGuid();
    private readonly Guid billingRule = Guid.NewGuid();
    private readonly Guid checkRule = Guid.NewGuid();

    private readonly Guid stranger = Guid.NewGuid();
    private readonly Guid theirCluster = Guid.NewGuid();
    private readonly Guid theirChannel = Guid.NewGuid();
    private readonly Guid theirSite = Guid.NewGuid();
    private readonly Guid theirRoutingRule = Guid.NewGuid();
    private readonly Guid theirTelemetryRule = Guid.NewGuid();

    public AlertRuleOperationsTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        TestDbContextFactory factory = new TestDbContextFactory(connection);
        IConfiguration configuration = new ConfigurationBuilder().Build();
        sut = new AlertRuleOperationsApi(
            factory, new AlertRoutingService(factory), new TelemetryAlertRuleService(factory),
            new RumSiteService(factory, configuration));

        Seed();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── Routing rules: reading ──

    [Fact]
    public async Task ListRoutingRulesAsync_TheTenantsRulesInPriorityOrder_WithTheirChannelsNamed()
    {
        await sut.CreateRoutingRuleAsync(tenant, Rule("drop-watchdog", priority: 5, suppress: true, alertName: "Watchdog"));

        IReadOnlyList<RoutingRuleView> rules = await sut.ListRoutingRulesAsync(tenant);

        rules.Select(r => r.Name).Should().Equal("drop-watchdog", "critical-to-pager");
        rules[1].ChannelName.Should().Be("pager");
        rules[0].ChannelId.Should().BeNull("a suppress rule sends nowhere");
        rules.Should().NotContain(r => r.Id == theirRoutingRule);
    }

    [Fact]
    public async Task GetRoutingRuleAsync_AStrangersRule_IsNotFound()
    {
        (await sut.GetRoutingRuleAsync(tenant, theirRoutingRule)).Should().BeNull();
        (await sut.GetRoutingRuleAsync(tenant, criticalRule))!.Name.Should().Be("critical-to-pager");
    }

    // ── Routing rules: writing ──

    [Fact]
    public async Task CreateRoutingRuleAsync_AWholeRule_IsStoredAsTheTenantsAndAnsweredAsItIs()
    {
        IncidentChange<RoutingRuleView> made = await sut.CreateRoutingRuleAsync(tenant, Rule(
            "payments", priority: 20, channel: ops, severity: "warning", @namespace: "payments",
            labelKey: "team", labelValue: "payments", cluster: production));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.Name.Should().Be("payments");
        made.Value.ChannelName.Should().Be("ops");
        made.Value.MatchClusterId.Should().Be(production);
        made.Value.IsEnabled.Should().BeTrue("a rule is on unless asked otherwise");

        AlertRoutingRule stored = db.AlertRoutingRules.AsNoTracking().Single(r => r.Id == made.Value.Id);
        stored.TenantId.Should().Be(tenant);
        stored.MatchLabelValue.Should().Be("payments");
    }

    [Theory]
    [InlineData("no name")]
    [InlineData("a name too long")]
    [InlineData("priority below 0")]
    [InlineData("priority above 999")]
    [InlineData("no channel and no suppress")]
    [InlineData("an unknown severity")]
    [InlineData("a label value with no label")]
    [InlineData("an alert name too long")]
    [InlineData("a label too long")]
    public async Task CreateRoutingRuleAsync_WhatTheFormWouldNotSend_IsInvalidAndNothingIsStored(string problem)
    {
        NewRoutingRule rule = problem switch
        {
            "no name" => Rule("  "),
            "a name too long" => Rule(new string('n', 201)),
            "priority below 0" => Rule("r", priority: -1),
            "priority above 999" => Rule("r", priority: 1000),
            "no channel and no suppress" => Rule("r", noChannel: true),
            "an unknown severity" => Rule("r", severity: "loud"),
            "a label value with no label" => Rule("r", labelValue: "payments"),
            "an alert name too long" => Rule("r", alertName: new string('a', 201)),
            _ => Rule("r", labelKey: new string('k', 101)),
        };
        int before = db.AlertRoutingRules.Count();

        IncidentChange<RoutingRuleView> made = await sut.CreateRoutingRuleAsync(tenant, rule);

        made.Outcome.Should().Be(IncidentOutcome.Invalid, problem);
        made.Refusal.Should().NotBeNullOrWhiteSpace();
        db.AlertRoutingRules.Count().Should().Be(before);
    }

    [Theory]
    [InlineData("a stranger's channel")]
    [InlineData("a customer's channel")]
    [InlineData("a stranger's cluster")]
    public async Task CreateRoutingRuleAsync_NamingWhatIsNotTheTenantsOwn_IsNotFound(string what)
    {
        NewRoutingRule rule = what switch
        {
            "a stranger's channel" => Rule("r", channel: theirChannel),
            "a customer's channel" => Rule("r", channel: customersChannel),
            _ => Rule("r", cluster: theirCluster),
        };
        int before = db.AlertRoutingRules.Count();

        IncidentChange<RoutingRuleView> made = await sut.CreateRoutingRuleAsync(tenant, rule);

        made.Outcome.Should().Be(IncidentOutcome.NotFound, what);
        db.AlertRoutingRules.Count().Should().Be(before);
    }

    [Fact]
    public async Task CreateRoutingRuleAsync_ASuppressRuleWithAChannel_KeepsNoChannel()
    {
        // The form drops the channel when Suppress is ticked; a suppress rule sends nothing anywhere.

        IncidentChange<RoutingRuleView> made = await sut.CreateRoutingRuleAsync(
            tenant, Rule("drop", suppress: true, channel: pager, alertName: "Watchdog"));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.ChannelId.Should().BeNull();
    }

    [Fact]
    public async Task UpdateRoutingRuleAsync_ReplacesTheWholeRule()
    {
        IncidentChange<RoutingRuleView> changed = await sut.UpdateRoutingRuleAsync(
            tenant, criticalRule, Rule("critical-to-ops", priority: 7, channel: ops, severity: "critical", enabled: false));

        changed.Outcome.Should().Be(IncidentOutcome.Done, changed.Refusal);
        AlertRoutingRule stored = db.AlertRoutingRules.AsNoTracking().Single(r => r.Id == criticalRule);
        stored.Name.Should().Be("critical-to-ops");
        stored.ChannelId.Should().Be(ops);
        stored.Priority.Should().Be(7);
        stored.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateRoutingRuleAsync_AStrangersRule_IsNotFoundAndUntouched()
    {
        IncidentChange<RoutingRuleView> changed = await sut.UpdateRoutingRuleAsync(
            tenant, theirRoutingRule, Rule("taken", channel: pager));

        changed.Outcome.Should().Be(IncidentOutcome.NotFound);
        db.AlertRoutingRules.AsNoTracking().Single(r => r.Id == theirRoutingRule).Name.Should().Be("their-rule");
    }

    [Fact]
    public async Task DeleteRoutingRuleAsync_TheTenantsGoes_AStrangersIsNotFound()
    {
        (await sut.DeleteRoutingRuleAsync(tenant, theirRoutingRule)).Outcome.Should().Be(IncidentOutcome.NotFound);
        (await sut.DeleteRoutingRuleAsync(tenant, criticalRule)).Outcome.Should().Be(IncidentOutcome.Done);

        db.AlertRoutingRules.Any(r => r.Id == criticalRule).Should().BeFalse();
        db.AlertRoutingRules.Any(r => r.Id == theirRoutingRule).Should().BeTrue();
    }

    // ── Routing rules: trying an alert ──

    [Fact]
    public async Task MatchRoutingRuleAsync_SaysWhichRuleWouldCatchTheAlert_OrNone()
    {
        IncidentChange<RoutingMatchView> critical = await sut.MatchRoutingRuleAsync(
            tenant, new RoutingMatchQuestion(production, "ApiDown", "critical", "shop", null));
        IncidentChange<RoutingMatchView> warning = await sut.MatchRoutingRuleAsync(
            tenant, new RoutingMatchQuestion(production, "ApiDown", "warning", "shop", null));

        critical.Value!.Rule!.Id.Should().Be(criticalRule);
        warning.Outcome.Should().Be(IncidentOutcome.Done);
        warning.Value!.Rule.Should().BeNull("no rule catches it, so every switched-on channel would");
    }

    [Fact]
    public async Task MatchRoutingRuleAsync_AStrangersCluster_IsNotFound()
    {
        IncidentChange<RoutingMatchView> asked = await sut.MatchRoutingRuleAsync(
            tenant, new RoutingMatchQuestion(theirCluster, "ApiDown", "critical", null, null));

        asked.Outcome.Should().Be(IncidentOutcome.NotFound);
    }

    [Fact]
    public async Task MatchRoutingRuleAsync_NoAlertName_IsInvalid()
    {
        IncidentChange<RoutingMatchView> asked = await sut.MatchRoutingRuleAsync(
            tenant, new RoutingMatchQuestion(null, " ", "critical", null, null));

        asked.Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    // ── Telemetry alert rules: reading ──

    [Fact]
    public async Task ListTelemetryRulesAsync_TheTenantsRules_TheCheckOwnedOneMarkedAsSuch()
    {
        IReadOnlyList<TelemetryRuleView> rules = await sut.ListTelemetryRulesAsync(tenant);

        rules.Select(r => r.Id).Should().BeEquivalentTo([billingRule, checkRule]);
        rules.Single(r => r.Id == checkRule).ManagedBy.Should().Be("SyntheticCheck");
        rules.Single(r => r.Id == billingRule).ManagedBy.Should().BeNull();
        rules.Single(r => r.Id == billingRule).Kind.Should().Be("LogErrorRate");
        (await sut.GetTelemetryRuleAsync(tenant, theirTelemetryRule)).Should().BeNull();
    }

    // ── Telemetry alert rules: writing ──

    [Fact]
    public async Task CreateTelemetryRuleAsync_ALogRule_IsStoredAsTheTenantsWithTheFormsDefaults()
    {
        IncidentChange<TelemetryRuleView> made = await sut.CreateTelemetryRuleAsync(tenant, new NewTelemetryRule(
            "shop errors", "LogErrorRate", production, null, null, "shop", "timeout", null,
            Threshold: 3, WindowMinutes: null, Severity: null, RunbookUrl: "https://runbooks.example.com/shop", IsEnabled: null));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.WindowMinutes.Should().Be(5);
        made.Value.Severity.Should().Be("warning");
        made.Value.IsEnabled.Should().BeTrue();

        TelemetryAlertRule stored = db.TelemetryAlertRules.AsNoTracking().Single(r => r.Id == made.Value.Id);
        stored.TenantId.Should().Be(tenant);
        stored.Kind.Should().Be(TelemetryAlertKind.LogErrorRate);
        stored.Namespace.Should().Be("shop");
    }

    [Fact]
    public async Task CreateTelemetryRuleAsync_ARumRule_IsFiledOnTheSitesLinkedCluster()
    {
        // The form does the same: a RUM rule's incident goes on the cluster the site is linked to,
        // whatever cluster was asked for.

        IncidentChange<TelemetryRuleView> made = await sut.CreateTelemetryRuleAsync(tenant, new NewTelemetryRule(
            "shop js errors", "RumErrorRate", null, shopSite, null, null, null, null,
            Threshold: 10, WindowMinutes: 15, Severity: "critical", RunbookUrl: null, IsEnabled: true));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.SiteId.Should().Be(shopSite);
        made.Value.ClusterId.Should().Be(production);
    }

    [Theory]
    [InlineData("no name")]
    [InlineData("an unknown kind")]
    [InlineData("a check's kind")]
    [InlineData("an objective's kind")]
    [InlineData("a trace rule with no service")]
    [InlineData("a log query that does not parse")]
    [InlineData("a log query rule with no query")]
    [InlineData("a RUM rule with no site")]
    [InlineData("a window of 0")]
    [InlineData("a window over a day")]
    [InlineData("a negative threshold")]
    [InlineData("no threshold")]
    [InlineData("an unknown severity")]
    [InlineData("a runbook that is not a web address")]
    public async Task CreateTelemetryRuleAsync_WhatTheFormWouldNotSend_IsInvalidAndNothingIsStored(string problem)
    {
        NewTelemetryRule rule = problem switch
        {
            "no name" => LogRule(name: ""),
            "an unknown kind" => LogRule(kind: "CpuHigh"),
            "a check's kind" => LogRule(kind: "SyntheticCheck"),
            "an objective's kind" => LogRule(kind: "SloBudget"),
            "a trace rule with no service" => LogRule(kind: "TraceErrorRate"),
            "a log query that does not parse" => LogRule(kind: "LogQuery", query: "level == error |"),
            "a log query rule with no query" => LogRule(kind: "LogQuery"),
            "a RUM rule with no site" => LogRule(kind: "RumLcpP75"),
            "a window of 0" => LogRule(window: 0),
            "a window over a day" => LogRule(window: 1441),
            "a negative threshold" => LogRule(threshold: -1),
            "no threshold" => LogRule(threshold: null),
            "an unknown severity" => LogRule(severity: "loud"),
            _ => LogRule(runbook: "javascript:alert(1)"),
        };
        int before = db.TelemetryAlertRules.Count();

        IncidentChange<TelemetryRuleView> made = await sut.CreateTelemetryRuleAsync(tenant, rule);

        made.Outcome.Should().Be(IncidentOutcome.Invalid, problem);
        made.Refusal.Should().NotBeNullOrWhiteSpace();
        db.TelemetryAlertRules.Count().Should().Be(before);
    }

    [Theory]
    [InlineData("a stranger's cluster")]
    [InlineData("a stranger's RUM site")]
    public async Task CreateTelemetryRuleAsync_WatchingWhatIsNotTheTenantsOwn_IsNotFound(string what)
    {
        NewTelemetryRule rule = what == "a stranger's cluster"
            ? LogRule(cluster: theirCluster)
            : LogRule(kind: "RumErrorRate", site: theirSite);
        int before = db.TelemetryAlertRules.Count();

        IncidentChange<TelemetryRuleView> made = await sut.CreateTelemetryRuleAsync(tenant, rule);

        made.Outcome.Should().Be(IncidentOutcome.NotFound, what);
        db.TelemetryAlertRules.Count().Should().Be(before);
    }

    [Fact]
    public async Task CreateTelemetryRuleAsync_ARumSiteWithNoLinkedCluster_IsRefused()
    {
        // The form will not save one either: the incident would have no cluster to be filed on.

        IncidentChange<TelemetryRuleView> made = await sut.CreateTelemetryRuleAsync(
            tenant, LogRule(kind: "RumErrorRate", site: unlinkedSite));

        made.Outcome.Should().Be(IncidentOutcome.Refused);
        made.Refusal.Should().Contain("cluster");
    }

    [Fact]
    public async Task UpdateTelemetryRuleAsync_ReplacesTheWholeRule()
    {
        IncidentChange<TelemetryRuleView> changed = await sut.UpdateTelemetryRuleAsync(
            tenant, billingRule, LogRule(name: "billing errors, louder", threshold: 1, severity: "critical"));

        changed.Outcome.Should().Be(IncidentOutcome.Done, changed.Refusal);
        TelemetryAlertRule stored = db.TelemetryAlertRules.AsNoTracking().Single(r => r.Id == billingRule);
        stored.Name.Should().Be("billing errors, louder");
        stored.Threshold.Should().Be(1);
        stored.Severity.Should().Be("critical");
    }

    [Fact]
    public async Task UpdateTelemetryRuleAsync_AStrangersRule_IsNotFound_ACheckOwnedOne_IsRefused()
    {
        (await sut.UpdateTelemetryRuleAsync(tenant, theirTelemetryRule, LogRule())).Outcome
            .Should().Be(IncidentOutcome.NotFound);

        IncidentChange<TelemetryRuleView> owned = await sut.UpdateTelemetryRuleAsync(tenant, checkRule, LogRule());
        owned.Outcome.Should().Be(IncidentOutcome.Refused);
        owned.Refusal.Should().Contain("synthetic check");
        db.TelemetryAlertRules.AsNoTracking().Single(r => r.Id == checkRule).Kind.Should().Be(TelemetryAlertKind.SyntheticCheck);
    }

    [Fact]
    public async Task SetTelemetryRuleEnabledAsync_Off_ResolvesTheIncidentsItHasOpen()
    {
        Guid open = AddIncidentRaisedBy(billingRule);

        IncidentChange off = await sut.SetTelemetryRuleEnabledAsync(tenant, billingRule, enabled: false);

        off.Outcome.Should().Be(IncidentOutcome.Done);
        db.TelemetryAlertRules.AsNoTracking().Single(r => r.Id == billingRule).IsEnabled.Should().BeFalse();
        db.AlertIncidents.AsNoTracking().Single(i => i.Id == open).Status.Should().Be(Data.IncidentStatus.Resolved);
    }

    [Fact]
    public async Task SetTelemetryRuleEnabledAsync_AStrangersRule_IsNotFound_ACheckOwnedOne_IsRefused()
    {
        (await sut.SetTelemetryRuleEnabledAsync(tenant, theirTelemetryRule, false)).Outcome
            .Should().Be(IncidentOutcome.NotFound);
        (await sut.SetTelemetryRuleEnabledAsync(tenant, checkRule, false)).Outcome
            .Should().Be(IncidentOutcome.Refused);

        db.TelemetryAlertRules.AsNoTracking().Single(r => r.Id == theirTelemetryRule).IsEnabled.Should().BeTrue();
        db.TelemetryAlertRules.AsNoTracking().Single(r => r.Id == checkRule).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteTelemetryRuleAsync_TheTenantsGoes_AStrangersIsNotFound_ACheckOwnedOneIsRefused()
    {
        (await sut.DeleteTelemetryRuleAsync(tenant, theirTelemetryRule)).Outcome.Should().Be(IncidentOutcome.NotFound);
        (await sut.DeleteTelemetryRuleAsync(tenant, checkRule)).Outcome.Should().Be(IncidentOutcome.Refused);
        (await sut.DeleteTelemetryRuleAsync(tenant, billingRule)).Outcome.Should().Be(IncidentOutcome.Done);

        db.TelemetryAlertRules.Select(r => r.Id).Should().BeEquivalentTo([checkRule, theirTelemetryRule]);
    }

    // ── The cast ──

    private NewRoutingRule Rule(
        string name, int? priority = null, Guid? channel = null, bool noChannel = false, bool suppress = false,
        bool? enabled = null, string? alertName = null, string? severity = null, string? @namespace = null,
        string? labelKey = null, string? labelValue = null, Guid? cluster = null) =>
        new NewRoutingRule(name, priority, noChannel ? null : channel ?? (suppress ? null : pager), suppress, enabled,
            alertName, severity, @namespace, labelKey, labelValue, cluster);

    private static NewTelemetryRule LogRule(
        string name = "billing errors", string kind = "LogErrorRate", Guid? cluster = null, Guid? site = null,
        string? query = null, double? threshold = 5, int? window = 5, string? severity = "warning", string? runbook = null) =>
        new NewTelemetryRule(name, kind, cluster, site, null, "billing", null, query, threshold, window, severity, runbook, true);

    private Guid AddIncidentRaisedBy(Guid rule)
    {
        Guid id = Guid.NewGuid();

        db.AlertIncidents.Add(new AlertIncident
        {
            Id = id, ClusterId = production, Fingerprint = $"telemetry:{rule:N}:{production:N}",
            AlertName = "billing errors", Severity = "warning", Summary = "Errors over threshold",
            StartsAt = DateTime.UtcNow.AddMinutes(-10), Status = Data.IncidentStatus.Active,
        });

        db.SaveChanges();
        return id;
    }

    private void Seed()
    {
        Guid environment = Guid.NewGuid();
        Guid theirEnvironment = Guid.NewGuid();

        db.Tenants.AddRange(
            new Tenant { Id = tenant, Name = "acme", Slug = $"acme-{tenant:N}" },
            new Tenant { Id = stranger, Name = "globex", Slug = $"globex-{stranger:N}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Data.Environment { Id = environment, TenantId = tenant, Name = "acme-prod" },
            new Data.Environment { Id = theirEnvironment, TenantId = stranger, Name = "globex-prod" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = production, TenantId = tenant, EnvironmentId = environment,
                Name = "acme-production", ApiServerUrl = "https://k8s.example.com",
            },
            new KubernetesCluster
            {
                Id = theirCluster, TenantId = stranger, EnvironmentId = theirEnvironment,
                Name = "globex-production", ApiServerUrl = "https://k8s.example.com",
            });
        db.SaveChanges();

        db.NotificationChannels.AddRange(
            Channel(pager, tenant, "pager"),
            Channel(ops, tenant, "ops"),
            Channel(customersChannel, tenant, "customer-hook", customer: Guid.NewGuid()),
            Channel(theirChannel, stranger, "their-hook"));

        db.RumSites.AddRange(
            new RumSite { Id = shopSite, TenantId = tenant, ClusterId = production, Name = "shop", PublicKey = $"pk-{shopSite:N}" },
            new RumSite { Id = unlinkedSite, TenantId = tenant, Name = "blog", PublicKey = $"pk-{unlinkedSite:N}" },
            new RumSite { Id = theirSite, TenantId = stranger, ClusterId = theirCluster, Name = "their-shop", PublicKey = $"pk-{theirSite:N}" });
        db.SaveChanges();

        db.AlertRoutingRules.AddRange(
            new AlertRoutingRule { Id = criticalRule, TenantId = tenant, Name = "critical-to-pager", Priority = 10, ChannelId = pager, MatchSeverity = "critical" },
            new AlertRoutingRule { Id = theirRoutingRule, TenantId = stranger, Name = "their-rule", Priority = 1, ChannelId = theirChannel });

        db.TelemetryAlertRules.AddRange(
            new TelemetryAlertRule { Id = billingRule, TenantId = tenant, Name = "billing errors", Kind = TelemetryAlertKind.LogErrorRate, Namespace = "billing", Threshold = 5 },
            new TelemetryAlertRule { Id = checkRule, TenantId = tenant, Name = "shop is up", Kind = TelemetryAlertKind.SyntheticCheck, CheckId = Guid.NewGuid(), Threshold = 3 },
            new TelemetryAlertRule { Id = theirTelemetryRule, TenantId = stranger, Name = "their errors", Kind = TelemetryAlertKind.LogErrorRate, Threshold = 5 });
        db.SaveChanges();
    }

    private static NotificationChannel Channel(Guid id, Guid owner, string name, Guid? customer = null) => new NotificationChannel
    {
        Id = id, TenantId = owner, CustomerId = customer, Name = name,
        Type = NotificationChannelType.Webhook,
        ConfigurationJson = $"{{\"url\":\"https://hooks.example.com/{name}\"}}",
    };
}
