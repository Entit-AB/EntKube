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
/// Cluster blueprints through the API — the ordered recipes of components and services that set a
/// cluster up — so an agent can write a recipe, bootstrap a cluster with it, and roll a changed
/// recipe out to the clusters built from it, the way an operator does on the Blueprints page.
///
/// <para>The story: one tenant has two environments, dev and prod, and a cluster in each. Its
/// "baseline" blueprint installs kube-prometheus-stack (with a Grafana password and a retention
/// that comes from a variable) and then a CNPG database. The dev cluster was bootstrapped from it
/// once already; the prod cluster never was. Beside it are an empty blueprint and one that
/// provisions its own OpenStack cluster. A second tenant has a blueprint, a cluster and a run of
/// its own, which every route here must treat as though they do not exist.</para>
///
/// <para>⚠️ Nothing here reaches a cluster. Bootstrapping and rolling out only queue runs; the
/// runner that executes them does not run in this host.</para>
///
/// <para>The page's levels, one scope each. Reading is <c>blueprints:read</c>. Changing a recipe's
/// steps and variables, and cancelling a rollout, is <c>blueprints:write</c>, the page's Lifecycle:
/// Edit. Bringing a blueprint into being or deleting it is <c>blueprints:manage</c>, Lifecycle:
/// Manage. Bootstrapping a cluster is <c>blueprints:bootstrap</c>, Clusters: Manage; resuming or
/// cancelling a run is <c>blueprints:runs</c>, Clusters: Edit; starting or promoting a rollout is
/// <c>blueprints:rollout</c>, Manage on both Lifecycle and Clusters.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class BlueprintApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid devId = Guid.NewGuid();
    private readonly Guid prodId = Guid.NewGuid();
    private readonly Guid devClusterId = Guid.NewGuid();
    private readonly Guid prodClusterId = Guid.NewGuid();

    private readonly Guid baselineId = Guid.NewGuid();
    private readonly Guid monitoringStepId = Guid.NewGuid();
    private readonly Guid databaseStepId = Guid.NewGuid();
    private readonly Guid retentionVariableId = Guid.NewGuid();
    private readonly Guid emptyBlueprintId = Guid.NewGuid();
    private readonly Guid provisioningBlueprintId = Guid.NewGuid();
    private readonly Guid devRunId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerBlueprintId = Guid.NewGuid();
    private readonly Guid strangerStepId = Guid.NewGuid();
    private readonly Guid strangerVariableId = Guid.NewGuid();
    private readonly Guid strangerRunId = Guid.NewGuid();

    private const string GrafanaPassword = "hunter2-not-for-agents";

    public BlueprintApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private string Baseline => $"baseline-{suffix}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"stranger-{suffix}", Slug = $"stranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = devId, TenantId = fixture.TokenTenantId, Name = $"bp-dev-{suffix}" },
            new Environment { Id = prodId, TenantId = fixture.TokenTenantId, Name = $"bp-prod-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"bp-senv-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            Cluster(devClusterId, fixture.TokenTenantId, devId, "bp-dev"),
            Cluster(prodClusterId, fixture.TokenTenantId, prodId, "bp-prod"),
            Cluster(strangerClusterId, strangerTenantId, strangerEnvironmentId, "bp-stranger"));
        db.SaveChanges();

        db.ClusterBlueprints.AddRange(
            new ClusterBlueprint { Id = baselineId, TenantId = fixture.TokenTenantId, Name = Baseline, Description = "monitoring and a database" },
            new ClusterBlueprint { Id = emptyBlueprintId, TenantId = fixture.TokenTenantId, Name = $"empty-{suffix}" },
            new ClusterBlueprint
            {
                Id = provisioningBlueprintId, TenantId = fixture.TokenTenantId, Name = $"openstack-{suffix}",
                ProvisioningProvider = "openstack", ProvisioningConfig = "{}",
            },
            new ClusterBlueprint { Id = strangerBlueprintId, TenantId = strangerTenantId, Name = $"theirs-{suffix}" });
        db.SaveChanges();

        db.BlueprintSteps.AddRange(
            new BlueprintStep
            {
                Id = monitoringStepId, BlueprintId = baselineId, Order = 0, StepType = BlueprintStepType.Component,
                Key = "kube-prometheus-stack", Name = "kube-prometheus-stack", Namespace = "monitoring",
                ParametersJson = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["grafana-password"] = GrafanaPassword,
                    ["retention"] = "${retention}",
                }),
            },
            new BlueprintStep
            {
                Id = databaseStepId, BlueprintId = baselineId, Order = 1, StepType = BlueprintStepType.Service,
                Key = "cnpg", Name = "app-db", Namespace = "data",
                ParametersJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["instances"] = "1" }),
            },
            new BlueprintStep
            {
                Id = Guid.NewGuid(), BlueprintId = provisioningBlueprintId, Order = 0, StepType = BlueprintStepType.Service,
                Key = "redis", Name = "cache",
            },
            new BlueprintStep
            {
                Id = strangerStepId, BlueprintId = strangerBlueprintId, Order = 0, StepType = BlueprintStepType.Service,
                Key = "redis", Name = "their-cache",
            });
        db.BlueprintVariables.AddRange(
            new BlueprintVariable { Id = retentionVariableId, BlueprintId = baselineId, Name = "retention", DefaultValue = "7d" },
            new BlueprintVariable { Id = strangerVariableId, BlueprintId = strangerBlueprintId, Name = "theirs", DefaultValue = "x" });
        db.SaveChanges();

        db.BlueprintVariableValues.Add(
            new BlueprintVariableValue { Id = Guid.NewGuid(), VariableId = retentionVariableId, EnvironmentId = prodId, Value = "30d" });
        db.BootstrapRuns.AddRange(
            new BootstrapRun
            {
                Id = devRunId, ClusterId = devClusterId, BlueprintId = baselineId, BlueprintName = Baseline,
                Status = BootstrapRunStatus.Succeeded, TriggeredBy = "someone",
                FinishedAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            },
            new BootstrapRun
            {
                Id = strangerRunId, ClusterId = strangerClusterId, BlueprintId = strangerBlueprintId,
                BlueprintName = "theirs", Status = BootstrapRunStatus.Failed,
            });
        db.SaveChanges();

        db.BootstrapStepRuns.Add(new BootstrapStepRun
        {
            Id = Guid.NewGuid(), BootstrapRunId = devRunId, Order = 0, StepType = BlueprintStepType.Component,
            Key = "kube-prometheus-stack", Name = "kube-prometheus-stack", Status = BootstrapStepStatus.Succeeded,
            ResolvedParametersJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["grafana-password"] = GrafanaPassword }),
            Output = "installed",
        });
        db.SaveChanges();
    }

    private KubernetesCluster Cluster(Guid id, Guid tenantId, Guid environment, string name) => new()
    {
        Id = id, TenantId = tenantId, EnvironmentId = environment,
        Name = $"{name}-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
    };

    public void Dispose()
    {
        using ApplicationDbContext db = Db();
        Guid[] clusters = [devClusterId, prodClusterId, strangerClusterId];

        // Every blueprint this class made, the generated and created ones included: they all carry the suffix.
        List<Guid> blueprints =
        [
            .. db.ClusterBlueprints
                .Where(b => b.TenantId == strangerTenantId || (b.TenantId == fixture.TokenTenantId && b.Name.Contains(suffix)))
                .Select(b => b.Id),
        ];

        List<Guid> runs = [.. db.BootstrapRuns.Where(r => clusters.Contains(r.ClusterId) || blueprints.Contains(r.BlueprintId)).Select(r => r.Id)];
        db.BootstrapStepRuns.RemoveRange(db.BootstrapStepRuns.Where(s => runs.Contains(s.BootstrapRunId)));
        db.SaveChanges();
        db.BootstrapRuns.RemoveRange(db.BootstrapRuns.Where(r => runs.Contains(r.Id)));
        db.SaveChanges();

        db.BlueprintRolloutTargets.RemoveRange(db.BlueprintRolloutTargets.Where(t => blueprints.Contains(t.Rollout.BlueprintId)));
        db.SaveChanges();
        db.BlueprintRollouts.RemoveRange(db.BlueprintRollouts.Where(r => blueprints.Contains(r.BlueprintId)));
        db.SaveChanges();

        db.BlueprintVariableValues.RemoveRange(db.BlueprintVariableValues.Where(v => blueprints.Contains(v.Variable.BlueprintId)));
        db.SaveChanges();
        db.BlueprintVariables.RemoveRange(db.BlueprintVariables.Where(v => blueprints.Contains(v.BlueprintId)));
        db.BlueprintSteps.RemoveRange(db.BlueprintSteps.Where(s => blueprints.Contains(s.BlueprintId)));
        db.SaveChanges();
        db.ClusterBlueprints.RemoveRange(db.ClusterBlueprints.Where(b => blueprints.Contains(b.Id)));
        db.SaveChanges();

        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => clusters.Contains(c.Id)));
        db.SaveChanges();
        db.Environments.RemoveRange(db.Environments.Where(e => e.Id == devId || e.Id == prodId || e.Id == strangerEnvironmentId));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed);
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private Dictionary<string, string> StoredParameters(Guid stepId)
    {
        using ApplicationDbContext db = Db();
        string? json = db.BlueprintSteps.AsNoTracking().Single(s => s.Id == stepId).ParametersJson;
        return json is null ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
    }

    private static string[] Names(JsonElement array, string property) =>
        [.. array.EnumerateArray().Select(e => e.GetProperty(property).GetString()!)];

    // ── Who may hand out each scope ──

    /// <summary>
    /// A token carries no more than whoever minted it, and each blueprint scope asks exactly what the
    /// page asks for the same action — no more, so someone who can bootstrap on the page can hand a
    /// pipeline that power alone; and no less, so a token never outranks its minter.
    /// </summary>
    [Theory]
    [InlineData(ApiScopes.BlueprintsRead, "Lifecycle:View", "Clusters:View")]
    [InlineData(ApiScopes.BlueprintsWrite, "Lifecycle:Edit")]
    [InlineData(ApiScopes.BlueprintsManage, "Lifecycle:Manage", "Clusters:View")]
    [InlineData(ApiScopes.BlueprintsBootstrap, "Clusters:Manage")]
    [InlineData(ApiScopes.BlueprintsRuns, "Clusters:Edit")]
    [InlineData(ApiScopes.BlueprintsRollout, "Lifecycle:Manage", "Clusters:Manage")]
    public void BlueprintScopes_AskWhatThePageAsksForTheSameAction(string scope, params string[] page)
    {
        ApiScopes.RolesNeededFor(scope).Select(r => $"{r.Feature}:{r.Level}")
            .Should().BeEquivalentTo(page);
    }

    // ── Reading ──

    [Fact]
    public async Task ListBlueprints_ShowsTheTenantsOwnAndNotAStrangers()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", "/api/v1/blueprints", ApiScopes.BlueprintsRead);

        status.Should().Be(HttpStatusCode.OK);
        string[] names = Names(body, "name");
        names.Should().Contain([Baseline, $"empty-{suffix}", $"openstack-{suffix}"]);
        names.Should().NotContain($"theirs-{suffix}");

        JsonElement openstack = body.EnumerateArray().Single(b => b.GetProperty("name").GetString() == $"openstack-{suffix}");
        openstack.GetProperty("provisionsItsCluster").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task GetBlueprint_ShowsTheStepsInOrderAndTheVariablesPerEnvironment()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", $"/api/v1/blueprints/{baselineId}", ApiScopes.BlueprintsRead);

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("description").GetString().Should().Be("monitoring and a database");

        JsonElement[] steps = [.. body.GetProperty("steps").EnumerateArray()];
        steps.Select(s => s.GetProperty("name").GetString()).Should().Equal("kube-prometheus-stack", "app-db");
        steps[0].GetProperty("type").GetString().Should().Be("Component");
        steps[1].GetProperty("type").GetString().Should().Be("Service");
        steps[1].GetProperty("parameters").GetProperty("instances").GetString().Should().Be("1");

        JsonElement retention = body.GetProperty("variables").EnumerateArray().Single();
        retention.GetProperty("name").GetString().Should().Be("retention");
        retention.GetProperty("defaultValue").GetString().Should().Be("7d");
        JsonElement prodValue = retention.GetProperty("values").EnumerateArray().Single();
        prodValue.GetProperty("environmentId").GetGuid().Should().Be(prodId);
        prodValue.GetProperty("value").GetString().Should().Be("30d");
    }

    /// <summary>
    /// The page opens a step holding a password only for someone who may see secrets. A token is
    /// never that person, so the password stays behind and the step says which parameter it kept.
    /// </summary>
    [Fact]
    public async Task GetBlueprint_WithholdsAPasswordParameterAndNamesIt()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", $"/api/v1/blueprints/{baselineId}", ApiScopes.BlueprintsRead);

        status.Should().Be(HttpStatusCode.OK);
        body.GetRawText().Should().NotContain(GrafanaPassword);

        JsonElement monitoring = body.GetProperty("steps")[0];
        monitoring.GetProperty("parameters").TryGetProperty("grafana-password", out _).Should().BeFalse();
        monitoring.GetProperty("parameters").GetProperty("retention").GetString().Should().Be("${retention}");
        monitoring.GetProperty("withheldParameters").EnumerateArray().Select(n => n.GetString())
            .Should().Equal("grafana-password");

        JsonElement database = body.GetProperty("steps")[1];
        database.GetProperty("withheldParameters").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task GetBlueprint_OfAStranger_IsNotFound()
    {
        (HttpStatusCode status, _) = await CallAsync("GET", $"/api/v1/blueprints/{strangerBlueprintId}", ApiScopes.BlueprintsRead);

        status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PreviewBlueprintVariables_ResolvesForTheClustersEnvironment()
    {
        (HttpStatusCode prodStatus, JsonElement prod) = await CallAsync(
            "GET", $"/api/v1/blueprints/{baselineId}/preview/{prodClusterId}", ApiScopes.BlueprintsRead);
        (HttpStatusCode devStatus, JsonElement dev) = await CallAsync(
            "GET", $"/api/v1/blueprints/{baselineId}/preview/{devClusterId}", ApiScopes.BlueprintsRead);

        prodStatus.Should().Be(HttpStatusCode.OK);
        devStatus.Should().Be(HttpStatusCode.OK);
        prod.GetProperty("variables")[0].GetProperty("value").GetString().Should().Be("30d");
        dev.GetProperty("variables")[0].GetProperty("value").GetString().Should().Be("7d", "dev has no value of its own, so the default");
        prod.GetProperty("unresolvedReferences").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task PreviewBlueprintVariables_AgainstAStrangersCluster_IsNotFound()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "GET", $"/api/v1/blueprints/{baselineId}/preview/{strangerClusterId}", ApiScopes.BlueprintsRead);

        status.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Changing a recipe ──

    [Fact]
    public async Task UpdateBlueprint_RenamesIt_AndRefusesANameAnotherBlueprintHas()
    {
        (HttpStatusCode renamed, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{emptyBlueprintId}", ApiScopes.BlueprintsWrite,
            Json(new { name = $"renamed-{suffix}", description = "now with a description" }));
        (HttpStatusCode taken, _) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{emptyBlueprintId}", ApiScopes.BlueprintsWrite,
            Json(new { name = Baseline }));
        (HttpStatusCode stranger, _) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{strangerBlueprintId}", ApiScopes.BlueprintsWrite,
            Json(new { name = $"mine-now-{suffix}" }));

        renamed.Should().Be(HttpStatusCode.OK);
        body.GetProperty("name").GetString().Should().Be($"renamed-{suffix}");
        taken.Should().Be(HttpStatusCode.Conflict);
        stranger.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AddBlueprintStep_StartsAComponentFromItsFormDefaults()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "POST", $"/api/v1/blueprints/{emptyBlueprintId}/steps", ApiScopes.BlueprintsWrite,
            Json(new { type = "component", key = "kube-prometheus-stack", parameters = new Dictionary<string, string> { ["retention"] = "14d" } }));

        status.Should().Be(HttpStatusCode.OK);
        JsonElement step = body.GetProperty("steps").EnumerateArray().Single();
        step.GetProperty("name").GetString().Should().Be("kube-prometheus-stack", "the catalog's release name");
        step.GetProperty("namespace").GetString().Should().Be("monitoring", "the catalog's namespace");
        step.GetProperty("parameters").GetProperty("retention").GetString().Should().Be("14d");
        step.GetProperty("parameters").GetProperty("grafana-enabled").GetString().Should().NotBeNullOrEmpty(
            "a field with a default starts from it, as on the page");
    }

    [Fact]
    public async Task AddBlueprintStep_RefusesWhatTheRunnerCannotRun()
    {
        string url = $"/api/v1/blueprints/{emptyBlueprintId}/steps";

        (HttpStatusCode unknownComponent, JsonElement why) = await CallAsync("POST", url, ApiScopes.BlueprintsWrite,
            Json(new { type = "component", key = "no-such-chart" }));
        (HttpStatusCode unknownParameter, JsonElement typo) = await CallAsync("POST", url, ApiScopes.BlueprintsWrite,
            Json(new { type = "component", key = "kube-prometheus-stack", parameters = new Dictionary<string, string> { ["retension"] = "14d" } }));
        (HttpStatusCode unknownService, _) = await CallAsync("POST", url, ApiScopes.BlueprintsWrite,
            Json(new { type = "service", key = "oracle", name = "db" }));
        (HttpStatusCode provisioning, _) = await CallAsync("POST", url, ApiScopes.BlueprintsWrite,
            Json(new { type = "provisionCluster", key = "openstack", name = "cluster" }));
        (HttpStatusCode stranger, _) = await CallAsync("POST", $"/api/v1/blueprints/{strangerBlueprintId}/steps", ApiScopes.BlueprintsWrite,
            Json(new { type = "service", key = "redis", name = "cache" }));

        unknownComponent.Should().Be(HttpStatusCode.BadRequest);
        why.GetProperty("detail").GetString().Should().Contain("no-such-chart");
        unknownParameter.Should().Be(HttpStatusCode.BadRequest);
        typo.GetProperty("detail").GetString().Should().Contain("retension");
        unknownService.Should().Be(HttpStatusCode.BadRequest);
        provisioning.Should().Be(HttpStatusCode.BadRequest);
        stranger.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A withheld password cannot be sent back, because it was never sent. So a change that leaves
    /// it out keeps it — otherwise every edit an agent made would quietly erase Grafana's password.
    /// </summary>
    [Fact]
    public async Task UpdateBlueprintStep_KeepsAWithheldPasswordItWasNotSent()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{baselineId}/steps/{monitoringStepId}", ApiScopes.BlueprintsWrite,
            Json(new { parameters = new Dictionary<string, string> { ["retention"] = "${retention}", ["grafana-enabled"] = "false" } }));

        status.Should().Be(HttpStatusCode.OK);
        body.GetRawText().Should().NotContain(GrafanaPassword);

        Dictionary<string, string> stored = StoredParameters(monitoringStepId);
        stored["grafana-password"].Should().Be(GrafanaPassword);
        stored["grafana-enabled"].Should().Be("false");
    }

    [Fact]
    public async Task UpdateBlueprintStep_ReplacesAPasswordItIsSent()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{baselineId}/steps/{monitoringStepId}", ApiScopes.BlueprintsWrite,
            Json(new { parameters = new Dictionary<string, string> { ["grafana-password"] = "a-new-one" } }));

        status.Should().Be(HttpStatusCode.OK);
        StoredParameters(monitoringStepId)["grafana-password"].Should().Be("a-new-one");
    }

    [Fact]
    public async Task UpdateBlueprintStep_NamedThroughTheWrongBlueprintOrAStrangers_IsNotFound()
    {
        (HttpStatusCode wrongBlueprint, _) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{emptyBlueprintId}/steps/{monitoringStepId}", ApiScopes.BlueprintsWrite,
            Json(new { name = "moved" }));
        (HttpStatusCode stranger, _) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{strangerBlueprintId}/steps/{strangerStepId}", ApiScopes.BlueprintsWrite,
            Json(new { name = "mine" }));

        wrongBlueprint.Should().Be(HttpStatusCode.NotFound);
        stranger.Should().Be(HttpStatusCode.NotFound);
        StoredParameters(strangerStepId).Should().BeEmpty();
    }

    [Fact]
    public async Task MoveBlueprintStep_SwapsItWithItsNeighbour()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "POST", $"/api/v1/blueprints/{baselineId}/steps/{databaseStepId}/move", ApiScopes.BlueprintsWrite,
            Json(new { direction = "up" }));
        (HttpStatusCode sideways, _) = await CallAsync(
            "POST", $"/api/v1/blueprints/{baselineId}/steps/{databaseStepId}/move", ApiScopes.BlueprintsWrite,
            Json(new { direction = "left" }));

        status.Should().Be(HttpStatusCode.OK);
        Names(body.GetProperty("steps"), "name").Should().Equal("app-db", "kube-prometheus-stack");
        sideways.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeleteBlueprintStep_RemovesOnlyTheTenantsOwn()
    {
        (HttpStatusCode stranger, _) = await CallAsync(
            "DELETE", $"/api/v1/blueprints/{strangerBlueprintId}/steps/{strangerStepId}", ApiScopes.BlueprintsWrite);
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "DELETE", $"/api/v1/blueprints/{baselineId}/steps/{databaseStepId}", ApiScopes.BlueprintsWrite);

        stranger.Should().Be(HttpStatusCode.NotFound);
        status.Should().Be(HttpStatusCode.OK);
        Names(body.GetProperty("steps"), "name").Should().Equal("kube-prometheus-stack");

        using ApplicationDbContext db = Db();
        db.BlueprintSteps.Any(s => s.Id == strangerStepId).Should().BeTrue();
    }

    [Fact]
    public async Task BlueprintVariables_AreAddedChangedSetPerEnvironmentAndRemoved()
    {
        string variables = $"/api/v1/blueprints/{baselineId}/variables";

        (HttpStatusCode added, JsonElement afterAdd) = await CallAsync("POST", variables, ApiScopes.BlueprintsWrite,
            Json(new { name = "domain", defaultValue = "dev.example.test" }));
        (HttpStatusCode duplicate, _) = await CallAsync("POST", variables, ApiScopes.BlueprintsWrite,
            Json(new { name = "domain" }));

        added.Should().Be(HttpStatusCode.OK);
        duplicate.Should().Be(HttpStatusCode.Conflict);
        Guid domainId = afterAdd.GetProperty("variables").EnumerateArray()
            .Single(v => v.GetProperty("name").GetString() == "domain").GetProperty("id").GetGuid();

        (HttpStatusCode set, JsonElement afterSet) = await CallAsync(
            "PUT", $"{variables}/{domainId}/environments/{prodId}", ApiScopes.BlueprintsWrite,
            Json(new { value = "example.test" }));
        (HttpStatusCode strangerEnvironment, _) = await CallAsync(
            "PUT", $"{variables}/{domainId}/environments/{strangerEnvironmentId}", ApiScopes.BlueprintsWrite,
            Json(new { value = "example.test" }));

        set.Should().Be(HttpStatusCode.OK);
        afterSet.GetProperty("variables").EnumerateArray().Single(v => v.GetProperty("name").GetString() == "domain")
            .GetProperty("values")[0].GetProperty("value").GetString().Should().Be("example.test");
        strangerEnvironment.Should().Be(HttpStatusCode.NotFound);

        (HttpStatusCode changed, JsonElement afterChange) = await CallAsync(
            "PUT", $"{variables}/{domainId}", ApiScopes.BlueprintsWrite,
            Json(new { name = "base-domain", description = "where apps are published" }));
        (HttpStatusCode removed, JsonElement afterRemove) = await CallAsync(
            "DELETE", $"{variables}/{domainId}", ApiScopes.BlueprintsWrite);

        changed.Should().Be(HttpStatusCode.OK);
        Names(afterChange.GetProperty("variables"), "name").Should().Contain("base-domain");
        removed.Should().Be(HttpStatusCode.OK);
        Names(afterRemove.GetProperty("variables"), "name").Should().Equal("retention");
    }

    [Fact]
    public async Task BlueprintVariables_OfAStranger_AreNotFound()
    {
        (HttpStatusCode viaTheirs, _) = await CallAsync(
            "DELETE", $"/api/v1/blueprints/{strangerBlueprintId}/variables/{strangerVariableId}", ApiScopes.BlueprintsWrite);
        (HttpStatusCode viaOurs, _) = await CallAsync(
            "PUT", $"/api/v1/blueprints/{baselineId}/variables/{strangerVariableId}/environments/{prodId}", ApiScopes.BlueprintsWrite,
            Json(new { value = "mine" }));

        viaTheirs.Should().Be(HttpStatusCode.NotFound);
        viaOurs.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.BlueprintVariables.Any(v => v.Id == strangerVariableId).Should().BeTrue();
    }

    // ── Bringing blueprints into being ──

    [Fact]
    public async Task CreateBlueprint_RefusesABlankOrTakenName()
    {
        (HttpStatusCode created, JsonElement body) = await CallAsync("POST", "/api/v1/blueprints", ApiScopes.BlueprintsManage,
            Json(new { name = $"fresh-{suffix}", description = "made by an agent" }));
        (HttpStatusCode taken, _) = await CallAsync("POST", "/api/v1/blueprints", ApiScopes.BlueprintsManage,
            Json(new { name = Baseline }));
        (HttpStatusCode blank, _) = await CallAsync("POST", "/api/v1/blueprints", ApiScopes.BlueprintsManage,
            Json(new { name = "  " }));

        created.Should().Be(HttpStatusCode.OK);
        body.GetProperty("name").GetString().Should().Be($"fresh-{suffix}");
        body.GetProperty("steps").GetArrayLength().Should().Be(0);
        taken.Should().Be(HttpStatusCode.Conflict);
        blank.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeleteBlueprint_RemovesTheTenantsOwnAndNotAStrangers()
    {
        (HttpStatusCode stranger, _) = await CallAsync("DELETE", $"/api/v1/blueprints/{strangerBlueprintId}", ApiScopes.BlueprintsManage);
        (HttpStatusCode deleted, _) = await CallAsync("DELETE", $"/api/v1/blueprints/{emptyBlueprintId}", ApiScopes.BlueprintsManage);

        stranger.Should().Be(HttpStatusCode.NotFound);
        deleted.Should().Be(HttpStatusCode.NoContent);

        using ApplicationDbContext db = Db();
        db.ClusterBlueprints.Any(b => b.Id == strangerBlueprintId).Should().BeTrue();
        db.ClusterBlueprints.Any(b => b.Id == emptyBlueprintId).Should().BeFalse();
    }

    [Fact]
    public async Task CreateBlueprintFromCluster_CapturesTheTenantsOwnClusterOnly()
    {
        (HttpStatusCode stranger, _) = await CallAsync(
            "POST", $"/api/v1/clusters/{strangerClusterId}/blueprint", ApiScopes.BlueprintsManage,
            Json(new { name = $"captured-theirs-{suffix}" }));
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "POST", $"/api/v1/clusters/{devClusterId}/blueprint", ApiScopes.BlueprintsManage,
            Json(new { name = $"captured-{suffix}" }));

        stranger.Should().Be(HttpStatusCode.NotFound);
        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("blueprint").GetProperty("name").GetString().Should().Be($"captured-{suffix}");

        using ApplicationDbContext db = Db();
        db.ClusterBlueprints.Any(b => b.Name == $"captured-theirs-{suffix}").Should().BeFalse();
    }

    // ── Running a recipe against clusters ──

    [Fact]
    public async Task BootstrapCluster_QueuesARunOfTheBlueprintsSteps()
    {
        (HttpStatusCode status, JsonElement run) = await CallAsync(
            "POST", $"/api/v1/clusters/{prodClusterId}/bootstrap-runs", ApiScopes.BlueprintsBootstrap,
            Json(new { blueprintId = baselineId }));

        status.Should().Be(HttpStatusCode.OK);
        run.GetProperty("status").GetString().Should().Be("Queued");
        run.GetProperty("mode").GetString().Should().Be("Bootstrap");
        run.GetProperty("triggeredBy").GetString().Should().StartWith("api-token:");
        Names(run.GetProperty("steps"), "name").Should().Equal("kube-prometheus-stack", "app-db");

        (HttpStatusCode again, JsonElement why) = await CallAsync(
            "POST", $"/api/v1/clusters/{prodClusterId}/bootstrap-runs", ApiScopes.BlueprintsBootstrap,
            Json(new { blueprintId = baselineId }));

        again.Should().Be(HttpStatusCode.Conflict, "one run at a time per cluster");
        why.GetProperty("detail").GetString().Should().Contain("already in progress");
    }

    /// <summary>
    /// A blueprint's variables are resolved into the run for the cluster's environment, and an
    /// override is laid over a step's parameters for this run only.
    /// </summary>
    [Fact]
    public async Task BootstrapCluster_ResolvesVariablesAndOverridesForThisRunOnly()
    {
        (HttpStatusCode status, JsonElement run) = await CallAsync(
            "POST", $"/api/v1/clusters/{prodClusterId}/bootstrap-runs", ApiScopes.BlueprintsBootstrap,
            Json(new
            {
                blueprintId = baselineId,
                overrides = new Dictionary<Guid, Dictionary<string, string>> { [databaseStepId] = new() { ["instances"] = "3" } },
            }));

        status.Should().Be(HttpStatusCode.OK);
        Guid runId = run.GetProperty("id").GetGuid();

        using ApplicationDbContext db = Db();
        List<BootstrapStepRun> steps = [.. db.BootstrapStepRuns.AsNoTracking().Where(s => s.BootstrapRunId == runId).OrderBy(s => s.Order)];
        steps[0].ResolvedParametersJson.Should().Contain("30d", "prod's value of the retention variable");
        steps[1].ResolvedParametersJson.Should().Contain("\"3\"");
        StoredParameters(databaseStepId)["instances"].Should().Be("1", "the override is for this run, not the recipe");
    }

    [Fact]
    public async Task BootstrapCluster_RefusesWhatItCannotRun()
    {
        string prodRuns = $"/api/v1/clusters/{prodClusterId}/bootstrap-runs";

        (HttpStatusCode strangerCluster, _) = await CallAsync("POST", $"/api/v1/clusters/{strangerClusterId}/bootstrap-runs",
            ApiScopes.BlueprintsBootstrap, Json(new { blueprintId = baselineId }));
        (HttpStatusCode strangerBlueprint, _) = await CallAsync("POST", prodRuns, ApiScopes.BlueprintsBootstrap,
            Json(new { blueprintId = strangerBlueprintId }));
        (HttpStatusCode unknownStep, _) = await CallAsync("POST", prodRuns, ApiScopes.BlueprintsBootstrap, Json(new
        {
            blueprintId = baselineId,
            overrides = new Dictionary<Guid, Dictionary<string, string>> { [strangerStepId] = new() { ["x"] = "y" } },
        }));
        (HttpStatusCode empty, _) = await CallAsync("POST", prodRuns, ApiScopes.BlueprintsBootstrap,
            Json(new { blueprintId = emptyBlueprintId }));
        (HttpStatusCode provisions, JsonElement why) = await CallAsync("POST", prodRuns, ApiScopes.BlueprintsBootstrap,
            Json(new { blueprintId = provisioningBlueprintId }));

        strangerCluster.Should().Be(HttpStatusCode.NotFound);
        strangerBlueprint.Should().Be(HttpStatusCode.NotFound);
        unknownStep.Should().Be(HttpStatusCode.BadRequest);
        empty.Should().Be(HttpStatusCode.Conflict);
        provisions.Should().Be(HttpStatusCode.Conflict,
            "a blueprint that provisions its own cluster would prepend provisioning to a cluster that already exists");
        why.GetProperty("detail").GetString().Should().Contain("provision");

        using ApplicationDbContext db = Db();
        db.BootstrapRuns.Any(r => r.ClusterId == prodClusterId || r.ClusterId == strangerClusterId && r.Id != strangerRunId)
            .Should().BeFalse("nothing was queued");
    }

    [Fact]
    public async Task BootstrapRuns_AreReadThroughTheirOwnClusterOnly()
    {
        (HttpStatusCode listed, JsonElement runs) = await CallAsync(
            "GET", $"/api/v1/clusters/{devClusterId}/bootstrap-runs", ApiScopes.BlueprintsRead);
        (HttpStatusCode read, JsonElement run) = await CallAsync(
            "GET", $"/api/v1/clusters/{devClusterId}/bootstrap-runs/{devRunId}", ApiScopes.BlueprintsRead);
        (HttpStatusCode wrongCluster, _) = await CallAsync(
            "GET", $"/api/v1/clusters/{prodClusterId}/bootstrap-runs/{devRunId}", ApiScopes.BlueprintsRead);
        (HttpStatusCode stranger, _) = await CallAsync(
            "GET", $"/api/v1/clusters/{strangerClusterId}/bootstrap-runs/{strangerRunId}", ApiScopes.BlueprintsRead);
        (HttpStatusCode strangerList, _) = await CallAsync(
            "GET", $"/api/v1/clusters/{strangerClusterId}/bootstrap-runs", ApiScopes.BlueprintsRead);

        listed.Should().Be(HttpStatusCode.OK);
        runs.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).Should().Equal(devRunId);
        read.Should().Be(HttpStatusCode.OK);
        run.GetProperty("status").GetString().Should().Be("Succeeded");
        run.GetProperty("steps")[0].GetProperty("output").GetString().Should().Be("installed");
        run.GetRawText().Should().NotContain(GrafanaPassword, "a run's resolved parameters hold the recipe's passwords");
        wrongCluster.Should().Be(HttpStatusCode.NotFound);
        stranger.Should().Be(HttpStatusCode.NotFound);
        strangerList.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ResumeAndCancel_ActOnlyOnARunInAStateThatAllowsIt()
    {
        string devRun = $"/api/v1/clusters/{devClusterId}/bootstrap-runs/{devRunId}";

        (HttpStatusCode resumeSucceeded, _) = await CallAsync("POST", $"{devRun}/resume", ApiScopes.BlueprintsRuns);
        (HttpStatusCode cancelSucceeded, _) = await CallAsync("POST", $"{devRun}/cancel", ApiScopes.BlueprintsRuns);
        (HttpStatusCode resumeStranger, _) = await CallAsync(
            "POST", $"/api/v1/clusters/{strangerClusterId}/bootstrap-runs/{strangerRunId}/resume", ApiScopes.BlueprintsRuns);

        resumeSucceeded.Should().Be(HttpStatusCode.Conflict, "a run that succeeded has nothing to resume");
        cancelSucceeded.Should().Be(HttpStatusCode.Conflict, "a run that finished cannot be cancelled");
        resumeStranger.Should().Be(HttpStatusCode.NotFound);

        using (ApplicationDbContext db = Db())
        {
            db.BootstrapRuns.AsNoTracking().Single(r => r.Id == strangerRunId).Status.Should().Be(BootstrapRunStatus.Failed);
        }

        (HttpStatusCode queued, JsonElement run) = await CallAsync(
            "POST", $"/api/v1/clusters/{prodClusterId}/bootstrap-runs", ApiScopes.BlueprintsBootstrap, Json(new { blueprintId = baselineId }));
        queued.Should().Be(HttpStatusCode.OK);
        string prodRun = $"/api/v1/clusters/{prodClusterId}/bootstrap-runs/{run.GetProperty("id").GetGuid()}";

        (HttpStatusCode cancelled, JsonElement afterCancel) = await CallAsync("POST", $"{prodRun}/cancel", ApiScopes.BlueprintsRuns);
        (HttpStatusCode resumed, JsonElement afterResume) = await CallAsync("POST", $"{prodRun}/resume", ApiScopes.BlueprintsRuns);

        cancelled.Should().Be(HttpStatusCode.OK);
        afterCancel.GetProperty("status").GetString().Should().Be("Cancelled");
        resumed.Should().Be(HttpStatusCode.OK);
        afterResume.GetProperty("status").GetString().Should().Be("Queued");
    }

    /// <summary>
    /// A rollout pushes a changed recipe to clusters that were built from it, one at a time. The
    /// page offers only those clusters; a cluster never bootstrapped from the blueprint would have
    /// the whole recipe installed by an "update", so it is refused and pointed at bootstrapping.
    /// </summary>
    [Fact]
    public async Task StartBlueprintRollout_ReachesOnlyClustersBuiltFromTheBlueprint()
    {
        string rollouts = $"/api/v1/blueprints/{baselineId}/rollouts";

        (HttpStatusCode neverBuilt, JsonElement why) = await CallAsync("POST", rollouts, ApiScopes.BlueprintsRollout,
            Json(new { clusterIds = new[] { prodClusterId } }));
        (HttpStatusCode stranger, _) = await CallAsync("POST", rollouts, ApiScopes.BlueprintsRollout,
            Json(new { clusterIds = new[] { strangerClusterId } }));
        (HttpStatusCode none, _) = await CallAsync("POST", rollouts, ApiScopes.BlueprintsRollout,
            Json(new { clusterIds = Array.Empty<Guid>() }));

        neverBuilt.Should().Be(HttpStatusCode.Conflict);
        why.GetProperty("detail").GetString().Should().Contain("BootstrapCluster");
        stranger.Should().Be(HttpStatusCode.Conflict);
        none.Should().Be(HttpStatusCode.BadRequest);

        using ApplicationDbContext db = Db();
        db.BlueprintRollouts.Any(r => r.BlueprintId == baselineId).Should().BeFalse();
    }

    [Fact]
    public async Task BlueprintRollout_StartsItsFirstTarget_AndIsCancelledOnce()
    {
        string rollouts = $"/api/v1/blueprints/{baselineId}/rollouts";

        (HttpStatusCode started, JsonElement rollout) = await CallAsync("POST", rollouts, ApiScopes.BlueprintsRollout,
            Json(new { clusterIds = new[] { devClusterId }, autoAdvance = false }));

        started.Should().Be(HttpStatusCode.OK);
        rollout.GetProperty("status").GetString().Should().Be("InProgress");
        JsonElement target = rollout.GetProperty("targets").EnumerateArray().Single();
        target.GetProperty("clusterId").GetGuid().Should().Be(devClusterId);
        target.GetProperty("status").GetString().Should().Be("Running");
        target.GetProperty("runId").GetGuid().Should().NotBeEmpty();
        Guid rolloutId = rollout.GetProperty("id").GetGuid();

        (HttpStatusCode second, _) = await CallAsync("POST", rollouts, ApiScopes.BlueprintsRollout,
            Json(new { clusterIds = new[] { devClusterId } }));
        (HttpStatusCode promote, JsonElement promoteWhy) = await CallAsync("POST", $"{rollouts}/{rolloutId}/promote", ApiScopes.BlueprintsRollout);
        (HttpStatusCode listed, JsonElement list) = await CallAsync("GET", rollouts, ApiScopes.BlueprintsRead);

        second.Should().Be(HttpStatusCode.Conflict, "one rollout at a time per blueprint");
        promote.Should().Be(HttpStatusCode.Conflict, "a target is still running");
        promoteWhy.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        listed.Should().Be(HttpStatusCode.OK);
        list.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).Should().Equal(rolloutId);

        (HttpStatusCode cancelled, JsonElement afterCancel) = await CallAsync("POST", $"{rollouts}/{rolloutId}/cancel", ApiScopes.BlueprintsWrite);
        (HttpStatusCode again, _) = await CallAsync("POST", $"{rollouts}/{rolloutId}/cancel", ApiScopes.BlueprintsWrite);
        (HttpStatusCode viaAnother, _) = await CallAsync(
            "POST", $"/api/v1/blueprints/{emptyBlueprintId}/rollouts/{rolloutId}/cancel", ApiScopes.BlueprintsWrite);

        cancelled.Should().Be(HttpStatusCode.OK);
        afterCancel.GetProperty("status").GetString().Should().Be("Cancelled");
        again.Should().Be(HttpStatusCode.Conflict);
        viaAnother.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A rollout over two clusters, the first still running. Promoting would start the second while
    /// the first has not shown the change works — so it is refused, and the second stays pending.
    ///
    /// <para>With one target the refusal is also "none left to promote", which is why this needs two:
    /// the service itself does nothing, and says nothing, when asked to promote past a running one.</para>
    ///
    /// <para>⚠️ Seeded rather than started through the API: this host runs the bootstrap runner, which
    /// finishes a started run on a cluster it cannot reach before the promote arrives. A run already
    /// <c>Running</c> is not one the runner picks up, so the state holds.</para>
    /// </summary>
    [Fact]
    public async Task PromoteBlueprintRollout_WhileATargetRuns_IsRefusedAndStartsNothing()
    {
        Guid rolloutId = Guid.NewGuid();
        Guid runningRunId = Guid.NewGuid();

        using (ApplicationDbContext db = Db())
        {
            db.BootstrapRuns.Add(new BootstrapRun
            {
                Id = runningRunId, ClusterId = devClusterId, BlueprintId = baselineId, BlueprintName = Baseline,
                Status = BootstrapRunStatus.Running, TriggeredBy = "rollout",
            });
            db.BlueprintRollouts.Add(new BlueprintRollout
            {
                Id = rolloutId, BlueprintId = baselineId, BlueprintName = Baseline, AutoAdvance = false,
                Status = RolloutStatus.InProgress, TriggeredBy = "someone",
            });
            db.SaveChanges();

            db.BlueprintRolloutTargets.AddRange(
                new BlueprintRolloutTarget
                {
                    Id = Guid.NewGuid(), RolloutId = rolloutId, ClusterId = devClusterId, ClusterName = "bp-dev",
                    Order = 0, Status = RolloutTargetStatus.Running, BootstrapRunId = runningRunId,
                    StartedAt = DateTime.UtcNow,
                },
                new BlueprintRolloutTarget
                {
                    Id = Guid.NewGuid(), RolloutId = rolloutId, ClusterId = prodClusterId, ClusterName = "bp-prod",
                    Order = 1, Status = RolloutTargetStatus.Pending,
                });
            db.SaveChanges();
        }

        string rollouts = $"/api/v1/blueprints/{baselineId}/rollouts";

        (HttpStatusCode promote, JsonElement why) = await CallAsync("POST", $"{rollouts}/{rolloutId}/promote", ApiScopes.BlueprintsRollout);

        promote.Should().Be(HttpStatusCode.Conflict, "the first cluster is still running (answered {0})", why.ToString());
        why.GetProperty("detail").GetString().Should().Contain("still running");

        using ApplicationDbContext after = Db();
        after.BlueprintRolloutTargets.AsNoTracking().Where(t => t.RolloutId == rolloutId).OrderBy(t => t.Order)
            .Select(t => t.Status).ToList()
            .Should().Equal([RolloutTargetStatus.Running, RolloutTargetStatus.Pending], "nothing was started");
        after.BootstrapRuns.Count(r => r.ClusterId == prodClusterId).Should().Be(0, "no run was queued on prod");
    }

    [Fact]
    public async Task BlueprintRollouts_OfAStrangersBlueprint_AreNotFound()
    {
        (HttpStatusCode listed, _) = await CallAsync("GET", $"/api/v1/blueprints/{strangerBlueprintId}/rollouts", ApiScopes.BlueprintsRead);
        (HttpStatusCode started, _) = await CallAsync("POST", $"/api/v1/blueprints/{strangerBlueprintId}/rollouts", ApiScopes.BlueprintsRollout,
            Json(new { clusterIds = new[] { strangerClusterId } }));

        listed.Should().Be(HttpStatusCode.NotFound);
        started.Should().Be(HttpStatusCode.NotFound);
    }
}
