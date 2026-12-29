using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// An incident a telemetry rule raised is not left open by a change that stops the rule from ever
/// looking at it again.
///
/// <para>The story: a "Checkout errors" rule watches the production cluster and is firing; its
/// incident is open there. Somebody moves the rule to the staging cluster, or saves it switched
/// off. The evaluator only looks at an enabled rule, and only on the clusters it covers now, and
/// the incident's fingerprint names the cluster it was raised on. So the production incident was
/// never looked at again: it stayed Active with no all-clear, on the board and in the escalation
/// sweep, until somebody resolved it by hand. Switching a rule off through its own switch already
/// resolved what it had open; saving it off, and moving it, did not.</para>
///
/// <para>Every way a rule is changed comes through <see cref="TelemetryAlertRuleService.UpsertAsync"/>
/// — the rules page and API, and the synthetic checks and objectives that keep a rule of their own —
/// so that is where it is put right, and the check and the objective are tested through their own
/// services to prove they reach it.</para>
/// </summary>
public sealed class MovedRuleIncidentTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory factory;
    private readonly TelemetryAlertRuleService rules;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid production = Guid.NewGuid();
    private readonly Guid staging = Guid.NewGuid();

    public MovedRuleIncidentTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        using (ApplicationDbContext db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options))
        {
            db.Database.EnsureCreated();

            Guid environment = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.SaveChanges();
            db.Environments.Add(new EntKube.Web.Data.Environment { Id = environment, TenantId = tenantId, Name = "e" });
            db.SaveChanges();
            db.KubernetesClusters.AddRange(
                new KubernetesCluster { Id = production, TenantId = tenantId, EnvironmentId = environment, Name = "prod", ApiServerUrl = "https://p" },
                new KubernetesCluster { Id = staging, TenantId = tenantId, EnvironmentId = environment, Name = "staging", ApiServerUrl = "https://s" });
            db.SaveChanges();
        }

        factory = new TestDbContextFactory(connection);
        rules = new TelemetryAlertRuleService(factory);
    }

    public void Dispose()
    {
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private TelemetryDbContext Telemetry() => ((IDbContextFactory<TelemetryDbContext>)factory).CreateDbContext();

    /// <summary>A firing rule on <paramref name="cluster"/>, with the incident the evaluator raised for it there.</summary>
    private async Task<TelemetryAlertRule> FiringRuleAsync(Guid? cluster, Guid incidentCluster)
    {
        TelemetryAlertRule rule = new()
        {
            Name = "Checkout errors",
            Kind = TelemetryAlertKind.LogErrorRate,
            ClusterId = cluster,
            Threshold = 10,
            WindowMinutes = 5,
            Severity = "critical",
            IsEnabled = true,
        };

        (await rules.UpsertAsync(tenantId, rule)).Should().BeNull();
        RaiseIncident(rule.Id, incidentCluster);

        return rule;
    }

    private void RaiseIncident(Guid ruleId, Guid cluster)
    {
        using TelemetryDbContext db = Telemetry();
        db.AlertIncidents.Add(new AlertIncident
        {
            Id = Guid.NewGuid(),
            ClusterId = cluster,
            Fingerprint = $"telemetry:{ruleId:N}:{cluster:N}",
            AlertName = "Checkout errors",
            Severity = "critical",
            Summary = "errors",
            StartsAt = DateTime.UtcNow.AddMinutes(-10),
            Status = IncidentStatus.Active,
        });
        db.SaveChanges();
    }

    private IncidentStatus StatusOn(Guid ruleId, Guid cluster)
    {
        using TelemetryDbContext db = Telemetry();
        string fingerprint = $"telemetry:{ruleId:N}:{cluster:N}";
        return db.AlertIncidents.AsNoTracking().Single(i => i.Fingerprint == fingerprint).Status;
    }

    private async Task SaveAsync(TelemetryAlertRule rule, Action<TelemetryAlertRule> change)
    {
        // As the page and the API do it: the whole rule, sent back with the change in it.
        TelemetryAlertRule edited = new()
        {
            Id = rule.Id,
            Name = rule.Name,
            Kind = rule.Kind,
            ClusterId = rule.ClusterId,
            Threshold = rule.Threshold,
            WindowMinutes = rule.WindowMinutes,
            Severity = rule.Severity,
            IsEnabled = rule.IsEnabled,
        };
        change(edited);

        (await rules.UpsertAsync(tenantId, edited)).Should().BeNull();
    }

    [Fact]
    public async Task Moving_a_firing_rule_to_another_cluster_resolves_what_it_left_open()
    {
        TelemetryAlertRule rule = await FiringRuleAsync(production, production);

        await SaveAsync(rule, r => r.ClusterId = staging);

        StatusOn(rule.Id, production).Should().Be(IncidentStatus.Resolved,
            "the rule no longer looks at production, so nothing else ever would close this incident");
    }

    [Fact]
    public async Task Widening_a_rule_to_every_cluster_keeps_what_is_still_watched()
    {
        // No cluster means every one of the tenant's, production included: the evaluator still
        // looks at that incident and closes it when it clears.
        TelemetryAlertRule rule = await FiringRuleAsync(production, production);

        await SaveAsync(rule, r => r.ClusterId = null);

        StatusOn(rule.Id, production).Should().Be(IncidentStatus.Active);
    }

    [Fact]
    public async Task Narrowing_a_rule_to_one_cluster_resolves_what_it_left_open_on_the_others()
    {
        TelemetryAlertRule rule = await FiringRuleAsync(null, production);
        RaiseIncident(rule.Id, staging);

        await SaveAsync(rule, r => r.ClusterId = staging);

        StatusOn(rule.Id, production).Should().Be(IncidentStatus.Resolved);
        StatusOn(rule.Id, staging).Should().Be(IncidentStatus.Active, "staging is still watched");
    }

    [Fact]
    public async Task Saving_a_rule_switched_off_resolves_what_it_has_open()
    {
        // As the rule's own switch already does: the evaluator skips a rule that is off.
        TelemetryAlertRule rule = await FiringRuleAsync(production, production);

        await SaveAsync(rule, r => r.IsEnabled = false);

        StatusOn(rule.Id, production).Should().Be(IncidentStatus.Resolved);
    }

    [Fact]
    public async Task A_change_that_keeps_it_watching_leaves_the_incident_to_the_evaluator()
    {
        TelemetryAlertRule rule = await FiringRuleAsync(production, production);

        await SaveAsync(rule, r =>
        {
            r.Name = "Checkout errors (EU)";
            r.Threshold = 20;
        });

        StatusOn(rule.Id, production).Should().Be(IncidentStatus.Active);
    }

    [Fact]
    public async Task Moving_a_synthetic_check_resolves_what_its_rule_left_open()
    {
        SyntheticCheckService checks = new(factory, rules, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        SyntheticCheck input = new()
        {
            Name = "Checkout page",
            Url = "https://8.8.8.8/checkout", // a literal public address: the check asks no DNS
            ClusterId = production,
            ExpectedStatus = 200,
            IntervalSeconds = 60,
            FailuresBeforeAlert = 3,
            Severity = "critical",
            IsEnabled = true,
        };

        (await checks.SaveAsync(tenantId, input)).Should().BeNull();

        Guid checkId;
        Guid ruleId;

        using (TelemetryDbContext db = Telemetry())
        {
            checkId = db.SyntheticChecks.AsNoTracking().Single(c => c.TenantId == tenantId).Id;
            ruleId = db.TelemetryAlertRules.AsNoTracking().Single(r => r.CheckId == checkId).Id;
        }

        RaiseIncident(ruleId, production);

        input.Id = checkId;
        input.ClusterId = staging;
        (await checks.SaveAsync(tenantId, input)).Should().BeNull();

        StatusOn(ruleId, production).Should().Be(IncidentStatus.Resolved);
    }
}
