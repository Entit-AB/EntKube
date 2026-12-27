using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's alert routing rules and telemetry alert rules through the API, so an agent can do
/// what an operator does on the Alerting page's Routing and Rules tabs: read the rules, add, change
/// and delete them, ask which routing rule would catch an alert, and switch a telemetry rule on or
/// off.
///
/// <para>The story: one tenant runs a production cluster and sends its alerts to a Slack channel
/// whose configuration holds a webhook address and a signing secret. Two routing rules are in
/// place: "payments to Slack", tried first, catches alerts labelled team=payments; "drop the noise"
/// throws away anything called Watchdog. The tenant watches its shop's error logs with a telemetry
/// rule, and a synthetic check owns one more rule, which the API may show but never change. A
/// second tenant has a cluster, a channel, a routing rule and a telemetry rule, which every route
/// here must treat as though they do not exist.</para>
///
/// <para>The page's levels: reading is <c>alerts:read</c> (Alerting: View), changing is
/// <c>alerts:write</c> (Alerting: Edit). Asking which rule would catch an alert changes nothing, so
/// it is a read, and a GET.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class AlertRulesApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid slackId = Guid.NewGuid();
    private readonly Guid paymentsRuleId = Guid.NewGuid();
    private readonly Guid noiseRuleId = Guid.NewGuid();
    private readonly Guid shopLogsRuleId = Guid.NewGuid();
    private readonly Guid checkRuleId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerChannelId = Guid.NewGuid();
    private readonly Guid strangerRuleId = Guid.NewGuid();
    private readonly Guid strangerTelemetryRuleId = Guid.NewGuid();

    public AlertRulesApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    /// <summary>The Slack channel's secret webhook path and its signing secret. No answer may ever carry either.</summary>
    private string WebhookToken => $"XoXoSeCrEt{suffix}";

    private string SigningSecret => $"signing-{suffix}-0123456789";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"arstranger-{suffix}", Slug = $"arstranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = environmentId, TenantId = fixture.TokenTenantId, Name = $"arprod-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"artheirs-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionId, TenantId = fixture.TokenTenantId, EnvironmentId = environmentId,
                Name = $"ar-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"ar-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });

        // Switched off, so nothing in this suite can reach the address even by accident.
        db.NotificationChannels.AddRange(
            new NotificationChannel
            {
                Id = slackId, TenantId = fixture.TokenTenantId, Name = $"ar-slack-{suffix}", Type = NotificationChannelType.Slack,
                ConfigurationJson = JsonSerializer.Serialize(new
                {
                    webhookUrl = $"https://hooks.slack.example.invalid/services/T0/B0/{WebhookToken}",
                    signingSecret = SigningSecret,
                }),
                IsEnabled = false,
            },
            new NotificationChannel
            {
                Id = strangerChannelId, TenantId = strangerTenantId, Name = $"ar-their-slack-{suffix}", Type = NotificationChannelType.Slack,
                ConfigurationJson = "{}", IsEnabled = false,
            });
        db.SaveChanges();

        // Priorities far above anything else the shared host's tenant might hold, so these two are
        // the last rules tried and a new one lands 10 after the noise rule.
        db.AlertRoutingRules.AddRange(
            new AlertRoutingRule
            {
                Id = paymentsRuleId, TenantId = fixture.TokenTenantId, Name = $"payments to Slack {suffix}", Priority = 900,
                ChannelId = slackId, MatchLabelKey = "team", MatchLabelValue = $"payments-{suffix}",
            },
            new AlertRoutingRule
            {
                Id = noiseRuleId, TenantId = fixture.TokenTenantId, Name = $"drop the noise {suffix}", Priority = 910,
                SuppressIncident = true, MatchAlertName = $"Watchdog{suffix}",
            },
            new AlertRoutingRule
            {
                Id = strangerRuleId, TenantId = strangerTenantId, Name = $"their rule {suffix}", Priority = 0,
                ChannelId = strangerChannelId, MatchAlertName = $"Their{suffix}",
            });

        db.TelemetryAlertRules.AddRange(
            new TelemetryAlertRule
            {
                Id = shopLogsRuleId, TenantId = fixture.TokenTenantId, ClusterId = productionId, Name = $"shop errors {suffix}",
                Kind = TelemetryAlertKind.LogErrorRate, Namespace = "shop", Threshold = 5, WindowMinutes = 10, Severity = "critical",
            },
            new TelemetryAlertRule
            {
                Id = checkRuleId, TenantId = fixture.TokenTenantId, Name = $"checkout probe {suffix}",
                Kind = TelemetryAlertKind.SyntheticCheck, Threshold = 3,
            },
            new TelemetryAlertRule
            {
                Id = strangerTelemetryRuleId, TenantId = strangerTenantId, ClusterId = strangerClusterId, Name = $"their errors {suffix}",
                Kind = TelemetryAlertKind.LogErrorRate, Threshold = 1,
            });
        db.SaveChanges();
    }

    public void Dispose()
    {
        using ApplicationDbContext db = Db();

        db.AlertRoutingRules.RemoveRange(db.AlertRoutingRules.Where(r => r.Name.EndsWith(suffix)));
        db.TelemetryAlertRules.RemoveRange(db.TelemetryAlertRules.Where(r => r.Name.EndsWith(suffix)));
        db.SaveChanges();
        db.NotificationChannels.RemoveRange(db.NotificationChannels.Where(c => c.Id == slackId || c.Id == strangerChannelId));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => c.Id == productionId || c.Id == strangerClusterId));
        db.SaveChanges();
        db.Environments.RemoveRange(db.Environments.Where(e => e.Id == environmentId || e.Id == strangerEnvironmentId));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 || body[0] is not ('{' or '[') ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    private AlertRoutingRule? StoredRoutingRule(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.AlertRoutingRules.AsNoTracking().SingleOrDefault(r => r.Id == id);
    }

    private TelemetryAlertRule? StoredTelemetryRule(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.TelemetryAlertRules.AsNoTracking().SingleOrDefault(r => r.Id == id);
    }

    private static string[] Names(JsonElement list) =>
        [.. list.GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("name").GetString()!)];

    // ── Routing rules ──

    [Fact]
    public async Task ListRoutingRules_InTheOrderTried_NamesTheChannelButNeverItsConfiguration_AndHidesAStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/alert-routing-rules", ApiScopes.AlertsRead);
        (HttpStatusCode one, JsonElement payments, _) =
            await CallAsync("GET", $"/api/v1/alert-routing-rules/{paymentsRuleId}", ApiScopes.AlertsRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/alert-routing-rules/{strangerRuleId}", ApiScopes.AlertsRead);
        (HttpStatusCode incidentsOnly, _, _) =
            await CallAsync("GET", "/api/v1/alert-routing-rules", ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        string[] ours = [.. Names(body).Where(n => n.EndsWith(suffix))];
        ours.Should().Equal($"payments to Slack {suffix}", $"drop the noise {suffix}");
        raw.Should().NotContain(WebhookToken).And.NotContain(SigningSecret).And.NotContain($"their rule {suffix}");

        one.Should().Be(HttpStatusCode.OK);
        payments.GetProperty("channelName").GetString().Should().Be($"ar-slack-{suffix}");
        payments.GetProperty("matchLabelValue").GetString().Should().Be($"payments-{suffix}");
        theirs.Should().Be(HttpStatusCode.NotFound);
        incidentsOnly.Should().Be(HttpStatusCode.Forbidden, "routing rules are the Alerting tab's, at Alerting: View");
    }

    [Fact]
    public async Task CreateRoutingRule_GoesAfterTheLast_AndRefusesAStrangersChannelOrCluster()
    {
        string body = JsonSerializer.Serialize(new
        {
            name = $"shop to Slack {suffix}", channelId = slackId, matchNamespace = "shop", matchClusterId = productionId,
        });

        (HttpStatusCode readOnly, _, _) = await CallAsync("POST", "/api/v1/alert-routing-rules", ApiScopes.AlertsRead, body);
        (HttpStatusCode created, JsonElement rule, string raw) =
            await CallAsync("POST", "/api/v1/alert-routing-rules", ApiScopes.AlertsWrite, body);
        (HttpStatusCode theirChannel, _, _) = await CallAsync("POST", "/api/v1/alert-routing-rules", ApiScopes.AlertsWrite,
            JsonSerializer.Serialize(new { name = $"to theirs {suffix}", channelId = strangerChannelId }));
        (HttpStatusCode theirCluster, _, _) = await CallAsync("POST", "/api/v1/alert-routing-rules", ApiScopes.AlertsWrite,
            JsonSerializer.Serialize(new { name = $"on theirs {suffix}", channelId = slackId, matchClusterId = strangerClusterId }));
        (HttpStatusCode noChannel, _, string noChannelRaw) = await CallAsync("POST", "/api/v1/alert-routing-rules", ApiScopes.AlertsWrite,
            JsonSerializer.Serialize(new { name = $"nowhere {suffix}" }));

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        created.Should().Be(HttpStatusCode.OK, raw);
        raw.Should().NotContain(WebhookToken);
        AlertRoutingRule stored = StoredRoutingRule(rule.GetProperty("id").GetGuid())!;
        stored.TenantId.Should().Be(fixture.TokenTenantId);
        stored.Priority.Should().Be(920, "the noise rule, at 910, was the last");
        stored.MatchNamespace.Should().Be("shop");
        stored.MatchClusterId.Should().Be(productionId);
        stored.IsEnabled.Should().BeTrue();

        theirChannel.Should().Be(HttpStatusCode.NotFound);
        theirCluster.Should().Be(HttpStatusCode.NotFound);
        noChannel.Should().Be(HttpStatusCode.BadRequest, noChannelRaw);

        using ApplicationDbContext db = Db();
        db.AlertRoutingRules.Count(r => r.Name == $"to theirs {suffix}" || r.Name == $"on theirs {suffix}" || r.Name == $"nowhere {suffix}")
            .Should().Be(0, "nothing refused may be stored");
    }

    [Fact]
    public async Task UpdateRoutingRule_ReplacesTheConditions_KeepsThePriority_AndCannotReachAStrangers()
    {
        string body = JsonSerializer.Serialize(new { name = $"payments, critical only {suffix}", channelId = slackId, matchSeverity = "critical" });

        (HttpStatusCode readOnly, _, _) =
            await CallAsync("PUT", $"/api/v1/alert-routing-rules/{paymentsRuleId}", ApiScopes.AlertsRead, body);
        (HttpStatusCode changed, _, string raw) =
            await CallAsync("PUT", $"/api/v1/alert-routing-rules/{paymentsRuleId}", ApiScopes.AlertsWrite, body);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("PUT", $"/api/v1/alert-routing-rules/{strangerRuleId}", ApiScopes.AlertsWrite, body);
        (HttpStatusCode badSeverity, _, _) = await CallAsync("PUT", $"/api/v1/alert-routing-rules/{paymentsRuleId}", ApiScopes.AlertsWrite,
            JsonSerializer.Serialize(new { name = $"payments {suffix}", channelId = slackId, matchSeverity = "urgent" }));

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        changed.Should().Be(HttpStatusCode.OK, raw);
        AlertRoutingRule stored = StoredRoutingRule(paymentsRuleId)!;
        stored.Name.Should().Be($"payments, critical only {suffix}");
        stored.MatchSeverity.Should().Be("critical");
        stored.MatchLabelKey.Should().BeNull("a condition left out no longer narrows the rule");
        stored.Priority.Should().Be(900);

        theirs.Should().Be(HttpStatusCode.NotFound);
        StoredRoutingRule(strangerRuleId)!.Name.Should().Be($"their rule {suffix}");
        badSeverity.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeleteRoutingRule_RemovesOurs_AndLeavesAStrangersAlone()
    {
        (HttpStatusCode readOnly, _, _) = await CallAsync("DELETE", $"/api/v1/alert-routing-rules/{noiseRuleId}", ApiScopes.AlertsRead);
        (HttpStatusCode deleted, _, string raw) = await CallAsync("DELETE", $"/api/v1/alert-routing-rules/{noiseRuleId}", ApiScopes.AlertsWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE", $"/api/v1/alert-routing-rules/{strangerRuleId}", ApiScopes.AlertsWrite);

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        deleted.Should().Be(HttpStatusCode.NoContent, raw);
        StoredRoutingRule(noiseRuleId).Should().BeNull();
        theirs.Should().Be(HttpStatusCode.NotFound);
        StoredRoutingRule(strangerRuleId).Should().NotBeNull();
    }

    [Fact]
    public async Task MatchRoutingRule_IsARead_FindsTheRuleALabelSelects_AndSaysWhenNoneWould()
    {
        string labelled = $"/api/v1/alert-routing-rules/match?alertName=ApiDown{suffix}&severity=critical"
            + $"&clusterId={productionId}&labels=team%3Dpayments-{suffix}%2Cpod%3Dapi-0";

        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("GET", labelled, ApiScopes.AlertsRead);
        (HttpStatusCode noneStatus, JsonElement none, _) =
            await CallAsync("GET", $"/api/v1/alert-routing-rules/match?alertName=Quiet{suffix}", ApiScopes.AlertsRead);
        (HttpStatusCode noName, _, _) = await CallAsync("GET", "/api/v1/alert-routing-rules/match?severity=critical", ApiScopes.AlertsRead);
        (HttpStatusCode badLabel, _, string badLabelRaw) =
            await CallAsync("GET", $"/api/v1/alert-routing-rules/match?alertName=ApiDown{suffix}&labels=pod%3Dapi-0%2Cteam", ApiScopes.AlertsRead);
        (HttpStatusCode theirCluster, _, _) = await CallAsync("GET",
            $"/api/v1/alert-routing-rules/match?alertName=Their{suffix}&clusterId={strangerClusterId}", ApiScopes.AlertsRead);
        (HttpStatusCode incidentsOnly, _, _) = await CallAsync("GET", labelled, ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("rule").GetProperty("id").GetGuid().Should().Be(paymentsRuleId);
        raw.Should().NotContain(WebhookToken);
        noneStatus.Should().Be(HttpStatusCode.OK);
        none.GetProperty("rule").ValueKind.Should().Be(JsonValueKind.Null, "no rule catches it, so it goes to every switched-on channel");
        noName.Should().Be(HttpStatusCode.BadRequest);
        badLabel.Should().Be(HttpStatusCode.BadRequest, badLabelRaw);
        badLabelRaw.Should().Contain("key=value");
        theirCluster.Should().Be(HttpStatusCode.NotFound);
        incidentsOnly.Should().Be(HttpStatusCode.Forbidden);
    }

    // ── Telemetry alert rules ──

    [Fact]
    public async Task ListTelemetryRules_ShowsWhoOwnsEach_AndHidesAStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/telemetry-alert-rules", ApiScopes.AlertsRead);
        (HttpStatusCode one, JsonElement shop, _) =
            await CallAsync("GET", $"/api/v1/telemetry-alert-rules/{shopLogsRuleId}", ApiScopes.AlertsRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/telemetry-alert-rules/{strangerTelemetryRuleId}", ApiScopes.AlertsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement[] ours = [.. body.GetProperty("rules").EnumerateArray().Where(r => r.GetProperty("name").GetString()!.EndsWith(suffix))];
        ours.Select(r => r.GetProperty("name").GetString()).Should().Equal($"checkout probe {suffix}", $"shop errors {suffix}");
        ours[0].GetProperty("managedBy").GetString().Should().Be("SyntheticCheck");
        ours[1].GetProperty("managedBy").ValueKind.Should().Be(JsonValueKind.Null);
        raw.Should().NotContain($"their errors {suffix}");

        one.Should().Be(HttpStatusCode.OK);
        shop.GetProperty("kind").GetString().Should().Be("LogErrorRate");
        shop.GetProperty("namespace").GetString().Should().Be("shop");
        shop.GetProperty("windowMinutes").GetInt32().Should().Be(10);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreateTelemetryRule_StoresOurs_AndRefusesAKindAPageOwns_AndAStrangersCluster()
    {
        string body = JsonSerializer.Serialize(new
        {
            name = $"checkout errors {suffix}", kind = "LogErrorRate", clusterId = productionId, @namespace = "checkout",
            threshold = 2.5, severity = "warning",
        });

        (HttpStatusCode readOnly, _, _) = await CallAsync("POST", "/api/v1/telemetry-alert-rules", ApiScopes.AlertsRead, body);
        (HttpStatusCode created, JsonElement rule, string raw) =
            await CallAsync("POST", "/api/v1/telemetry-alert-rules", ApiScopes.AlertsWrite, body);
        (HttpStatusCode ownedKind, _, _) = await CallAsync("POST", "/api/v1/telemetry-alert-rules", ApiScopes.AlertsWrite,
            JsonSerializer.Serialize(new { name = $"a probe {suffix}", kind = "SyntheticCheck", threshold = 3 }));
        (HttpStatusCode theirCluster, _, _) = await CallAsync("POST", "/api/v1/telemetry-alert-rules", ApiScopes.AlertsWrite,
            JsonSerializer.Serialize(new { name = $"on theirs {suffix}", kind = "LogErrorRate", clusterId = strangerClusterId, threshold = 1 }));

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        created.Should().Be(HttpStatusCode.OK, raw);
        TelemetryAlertRule stored = StoredTelemetryRule(rule.GetProperty("id").GetGuid())!;
        stored.TenantId.Should().Be(fixture.TokenTenantId);
        stored.Kind.Should().Be(TelemetryAlertKind.LogErrorRate);
        stored.Namespace.Should().Be("checkout");
        stored.Threshold.Should().Be(2.5);
        stored.WindowMinutes.Should().Be(5, "the window the page starts with");
        stored.IsEnabled.Should().BeTrue();

        ownedKind.Should().Be(HttpStatusCode.BadRequest, "a synthetic check's rule is made by adding the check");
        theirCluster.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.TelemetryAlertRules.Count(r => r.Name == $"a probe {suffix}" || r.Name == $"on theirs {suffix}")
            .Should().Be(0, "nothing refused may be stored");
    }

    [Fact]
    public async Task ChangingATelemetryRule_WorksOnOurs_IsRefusedOnOneACheckOwns_AndCannotReachAStrangers()
    {
        string replacement = JsonSerializer.Serialize(new
        {
            name = $"shop errors, stricter {suffix}", kind = "LogErrorRate", clusterId = productionId, @namespace = "shop", threshold = 1,
        });
        string off = JsonSerializer.Serialize(new { enabled = false });

        (HttpStatusCode updated, _, string raw) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{shopLogsRuleId}", ApiScopes.AlertsWrite, replacement);
        (HttpStatusCode switchedOff, _, string offRaw) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{shopLogsRuleId}/enabled", ApiScopes.AlertsWrite, off);
        (HttpStatusCode noAnswer, _, _) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{shopLogsRuleId}/enabled", ApiScopes.AlertsWrite, "{}");
        (HttpStatusCode readOnly, _, _) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{shopLogsRuleId}/enabled", ApiScopes.AlertsRead, off);

        updated.Should().Be(HttpStatusCode.OK, raw);
        switchedOff.Should().Be(HttpStatusCode.NoContent, offRaw);
        TelemetryAlertRule stored = StoredTelemetryRule(shopLogsRuleId)!;
        stored.Name.Should().Be($"shop errors, stricter {suffix}");
        stored.Threshold.Should().Be(1);
        stored.IsEnabled.Should().BeFalse();
        noAnswer.Should().Be(HttpStatusCode.BadRequest);
        readOnly.Should().Be(HttpStatusCode.Forbidden);

        (HttpStatusCode updateOwned, _, string updateOwnedRaw) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{checkRuleId}", ApiScopes.AlertsWrite, replacement);
        (HttpStatusCode enableOwned, _, _) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{checkRuleId}/enabled", ApiScopes.AlertsWrite, off);
        (HttpStatusCode deleteOwned, _, _) =
            await CallAsync("DELETE", $"/api/v1/telemetry-alert-rules/{checkRuleId}", ApiScopes.AlertsWrite);

        updateOwned.Should().Be(HttpStatusCode.Conflict, updateOwnedRaw);
        enableOwned.Should().Be(HttpStatusCode.Conflict);
        deleteOwned.Should().Be(HttpStatusCode.Conflict);
        TelemetryAlertRule owned = StoredTelemetryRule(checkRuleId)!;
        owned.Name.Should().Be($"checkout probe {suffix}");
        owned.IsEnabled.Should().BeTrue();

        (HttpStatusCode updateTheirs, _, _) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{strangerTelemetryRuleId}", ApiScopes.AlertsWrite, replacement);
        (HttpStatusCode enableTheirs, _, _) =
            await CallAsync("PUT", $"/api/v1/telemetry-alert-rules/{strangerTelemetryRuleId}/enabled", ApiScopes.AlertsWrite, off);
        (HttpStatusCode deleteTheirs, _, _) =
            await CallAsync("DELETE", $"/api/v1/telemetry-alert-rules/{strangerTelemetryRuleId}", ApiScopes.AlertsWrite);

        updateTheirs.Should().Be(HttpStatusCode.NotFound);
        enableTheirs.Should().Be(HttpStatusCode.NotFound);
        deleteTheirs.Should().Be(HttpStatusCode.NotFound);
        TelemetryAlertRule theirs = StoredTelemetryRule(strangerTelemetryRuleId)!;
        theirs.Name.Should().Be($"their errors {suffix}");
        theirs.IsEnabled.Should().BeTrue();

        (HttpStatusCode deleted, _, _) = await CallAsync("DELETE", $"/api/v1/telemetry-alert-rules/{shopLogsRuleId}", ApiScopes.AlertsWrite);

        deleted.Should().Be(HttpStatusCode.NoContent);
        StoredTelemetryRule(shopLogsRuleId).Should().BeNull();
    }
}
