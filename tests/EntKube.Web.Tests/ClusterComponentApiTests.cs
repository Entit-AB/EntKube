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
/// The components on a cluster — cert-manager, Traefik, KEDA, Kyverno and the rest of the catalog —
/// read, configured, applied, added and removed through the API, so an agent can run a cluster's
/// platform the way an operator does on the cluster page.
///
/// <para>The story: one tenant has a cluster with three components on it — Reloader installed at
/// 1.2.0, Kured in the middle of an install, and Longhorn registered but never installed. A second
/// tenant has a cluster with a component of its own, which every route here must treat as though it
/// does not exist.</para>
///
/// <para>⚠️ The test cluster has no kubeconfig, on purpose. Every route that would run Helm gets as
/// far as the cluster and is told there is no way in — which proves it reached the real install,
/// upgrade and uninstall paths, and that nothing here ever touches a cluster.</para>
///
/// <para>Two levels, as on the page. Configuring and applying a component is the everyday level,
/// <c>components:write</c>. Adding one, removing one, and an apply that cannot be walked back — across
/// a major chart version, or one that takes workloads offline — is the top level,
/// <c>components:manage</c>, and the everyday routes refuse those by naming the route that can.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class ClusterComponentApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid otherClusterId = Guid.NewGuid();

    private readonly Guid reloaderId = Guid.NewGuid();
    private readonly Guid kuredId = Guid.NewGuid();
    private readonly Guid longhornId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerComponentId = Guid.NewGuid();

    private const string ReloaderValues = "reloader:\n  watchGlobally: false\n";

    public ClusterComponentApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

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
            new Environment { Id = environmentId, TenantId = fixture.TokenTenantId, Name = $"cmp-env-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"cmp-senv-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            Cluster(clusterId, fixture.TokenTenantId, environmentId, "cmp-cluster"),
            Cluster(otherClusterId, fixture.TokenTenantId, environmentId, "cmp-other"),
            Cluster(strangerClusterId, strangerTenantId, strangerEnvironmentId, "cmp-scluster"));
        db.SaveChanges();

        db.ClusterComponents.AddRange(
            new ClusterComponent
            {
                Id = reloaderId, ClusterId = clusterId, Name = "reloader", ComponentType = "HelmChart",
                Namespace = "reloader", ReleaseName = "reloader",
                HelmRepoUrl = "https://stakater.github.io/stakater-charts", HelmChartName = "reloader",
                HelmChartVersion = "1.2.0", HelmValues = ReloaderValues,
                Status = ComponentStatus.Installed, InstalledAt = new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc),
                LastError = "an old failure",
            },
            new ClusterComponent
            {
                Id = kuredId, ClusterId = clusterId, Name = "kured", ComponentType = "HelmChart",
                HelmChartName = "kured", HelmChartVersion = "5.0.0", Status = ComponentStatus.Installing,
            },
            new ClusterComponent
            {
                Id = longhornId, ClusterId = clusterId, Name = "longhorn", ComponentType = "HelmChart",
                HelmChartName = "longhorn", HelmChartVersion = "1.7.0", Status = ComponentStatus.NotInstalled,
            },
            new ClusterComponent
            {
                Id = strangerComponentId, ClusterId = strangerClusterId, Name = "reloader", ComponentType = "HelmChart",
                HelmChartName = "reloader", HelmChartVersion = "1.0.0", HelmValues = "theirs: true\n",
                Status = ComponentStatus.Installed,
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
        Guid[] clusters = [clusterId, otherClusterId, strangerClusterId];

        db.ClusterComponents.RemoveRange(db.ClusterComponents.Where(c => clusters.Contains(c.ClusterId)));
        db.SaveChanges();
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => clusters.Contains(c.Id)));
        db.SaveChanges();
        db.Environments.RemoveRange(db.Environments.Where(e => e.Id == environmentId || e.Id == strangerEnvironmentId));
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

    private ClusterComponent Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.ClusterComponents.AsNoTracking().Single(c => c.Id == id);
    }

    private List<ClusterComponent> OnCluster(Guid id)
    {
        using ApplicationDbContext db = Db();
        return [.. db.ClusterComponents.AsNoTracking().Where(c => c.ClusterId == id)];
    }

    private string Component(Guid componentId, Guid? cluster = null) =>
        $"/api/v1/clusters/{cluster ?? clusterId}/components/{componentId}";

    // ── The catalog ──

    [Fact]
    public async Task The_catalog_says_which_components_the_api_can_add_and_why_not()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", "/api/v1/catalog", ApiScopes.FleetRead);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        Dictionary<string, JsonElement> byKey = body.EnumerateArray()
            .ToDictionary(e => e.GetProperty("key").GetString()!);

        JsonElement traefik = byKey["traefik"];
        traefik.GetProperty("addableByApi").GetBoolean().Should().BeTrue();
        traefik.GetProperty("dependencies").EnumerateArray().Select(d => d.GetString()).Should().Equal("gateway-api-crds");
        traefik.GetProperty("chartName").GetString().Should().Be("traefik");

        JsonElement harbor = byKey["harbor"];
        harbor.GetProperty("addableByApi").GetBoolean().Should().BeFalse();
        harbor.GetProperty("addOnlyOnTheClusterPageBecause").GetString().Should().Contain("cluster page");

        byKey.Should().NotContainKey("minio-operator", "a retired component is not offered");
    }

    [Fact]
    public async Task A_catalog_entry_shows_the_values_it_starts_from_and_its_fields()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", "/api/v1/catalog/traefik", ApiScopes.FleetRead);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("startingValues").GetString().Should().Contain("gatewayAPI",
            "the form's field defaults are part of what an install starts from");

        JsonElement port = body.GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("key").GetString() == "https-port");
        port.GetProperty("yamlPath").GetString().Should().Be("ports.websecure.exposedPort");
        port.GetProperty("type").GetString().Should().Be("Number");
        port.GetProperty("defaultValue").GetString().Should().Be("443");
    }

    [Theory]
    [InlineData("no-such-component")]
    [InlineData("minio-operator")]
    public async Task An_unknown_or_retired_catalog_key_is_not_found(string key)
    {
        (HttpStatusCode status, _) = await CallAsync("GET", $"/api/v1/catalog/{key}", ApiScopes.FleetRead);

        status.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Reading a component ──

    [Fact]
    public async Task A_component_shows_its_chart_values_status_and_last_error()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", Component(reloaderId), ApiScopes.FleetRead);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("name").GetString().Should().Be("reloader");
        body.GetProperty("catalogKey").GetString().Should().Be("reloader");
        body.GetProperty("status").GetString().Should().Be("Installed");
        body.GetProperty("chartName").GetString().Should().Be("reloader");
        body.GetProperty("chartVersion").GetString().Should().Be("1.2.0");
        body.GetProperty("values").GetString().Should().Be(ReloaderValues);
        body.GetProperty("lastError").GetString().Should().Be("an old failure");
        body.GetProperty("cluster").GetString().Should().Be($"cmp-cluster-{suffix}");
    }

    [Fact]
    public async Task Another_tenants_component_is_not_found_even_under_its_own_cluster()
    {
        (HttpStatusCode viaTheirs, _) = await CallAsync("GET", Component(strangerComponentId, strangerClusterId), ApiScopes.FleetRead);
        (HttpStatusCode viaOurs, _) = await CallAsync("GET", Component(strangerComponentId), ApiScopes.FleetRead);

        viaTheirs.Should().Be(HttpStatusCode.NotFound);
        viaOurs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_component_asked_for_under_the_wrong_cluster_is_not_found()
    {
        (HttpStatusCode status, _) = await CallAsync("GET", Component(reloaderId, otherClusterId), ApiScopes.FleetRead);

        status.Should().Be(HttpStatusCode.NotFound, "the cluster in the path is part of the address, not decoration");
    }

    // ── Configuring a component ──

    [Fact]
    public async Task Setting_values_stores_them_and_answers_with_what_they_replaced()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("PUT", Component(reloaderId) + "/values",
            ApiScopes.ComponentsWrite, """{"values":"reloader:\n  watchGlobally: true\n","chartVersion":"1.3.0"}""");

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("previous").GetProperty("values").GetString().Should().Be(ReloaderValues);
        body.GetProperty("previous").GetProperty("chartVersion").GetString().Should().Be("1.2.0");
        body.GetProperty("current").GetProperty("chartVersion").GetString().Should().Be("1.3.0");

        ClusterComponent stored = Stored(reloaderId);
        stored.HelmValues.Should().Be("reloader:\n  watchGlobally: true\n");
        stored.HelmChartVersion.Should().Be("1.3.0");
        stored.Status.Should().Be(ComponentStatus.Installed, "storing values changes nothing on the cluster");
    }

    [Fact]
    public async Task A_component_addressed_under_the_wrong_cluster_is_not_changed()
    {
        // The same tenant's other cluster: the tenant check passes, so only the cluster in the path
        // stops this — a caller who mixed up two clusters' ids changes nothing.
        (HttpStatusCode status, _) = await CallAsync("PUT", Component(reloaderId, otherClusterId) + "/values",
            ApiScopes.ComponentsWrite, """{"values":"wrong: cluster\n"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        Stored(reloaderId).HelmValues.Should().Be(ReloaderValues);
    }

    [Fact]
    public async Task Setting_only_a_chart_version_keeps_the_values()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("PUT", Component(reloaderId) + "/values",
            ApiScopes.ComponentsWrite, """{"chartVersion":"1.2.5"}""");

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        Stored(reloaderId).HelmValues.Should().Be(ReloaderValues);
        Stored(reloaderId).HelmChartVersion.Should().Be("1.2.5");
    }

    [Fact]
    public async Task Setting_neither_values_nor_a_version_is_a_bad_request()
    {
        (HttpStatusCode status, _) = await CallAsync("PUT", Component(reloaderId) + "/values", ApiScopes.ComponentsWrite, "{}");

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_version_across_a_major_is_refused_here_and_the_route_that_can_is_named()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("PUT", Component(reloaderId) + "/values",
            ApiScopes.ComponentsWrite, """{"chartVersion":"2.0.0"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("ApplyBreakingComponentChange");
        Stored(reloaderId).HelmChartVersion.Should().Be("1.2.0");
    }

    [Fact]
    public async Task A_component_in_the_middle_of_an_install_is_not_reconfigured()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("PUT", Component(kuredId) + "/values",
            ApiScopes.ComponentsWrite, """{"values":"x: 1\n"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("in progress");
        Stored(kuredId).HelmValues.Should().BeNull();
    }

    [Fact]
    public async Task Another_tenants_component_is_not_reconfigured()
    {
        (HttpStatusCode status, _) = await CallAsync("PUT", Component(strangerComponentId, strangerClusterId) + "/values",
            ApiScopes.ComponentsWrite, """{"values":"mine: true\n"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerComponentId).HelmValues.Should().Be("theirs: true\n");
    }

    // ── Applying a component ──

    [Fact]
    public async Task Applying_reaches_the_upgrade_path_and_reports_why_it_could_not_run()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", Component(reloaderId) + "/apply",
            ApiScopes.ComponentsWrite, "{}");

        // The runner's own refusal: it got as far as asking for a way into the cluster.
        status.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
    }

    [Fact]
    public async Task Applying_across_a_major_version_is_refused_at_the_everyday_level()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", Component(reloaderId) + "/apply",
            ApiScopes.ComponentsWrite, """{"chartVersion":"2.0.0"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("ApplyBreakingComponentChange");
        Stored(reloaderId).HelmChartVersion.Should().Be("1.2.0", "a refused apply pins nothing");
    }

    [Fact]
    public async Task A_component_that_has_never_run_is_not_applied_but_sent_to_install()
    {
        // Running a component for the first time is an install, which is the top level; an everyday
        // apply must not be a way round that.
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", Component(longhornId) + "/apply",
            ApiScopes.ComponentsWrite, "{}");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("InstallComponent");
        Stored(longhornId).Status.Should().Be(ComponentStatus.NotInstalled);
    }

    [Fact]
    public async Task Another_tenants_component_is_not_applied()
    {
        (HttpStatusCode status, _) = await CallAsync("POST", Component(strangerComponentId, strangerClusterId) + "/apply",
            ApiScopes.ComponentsWrite, "{}");

        status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_breaking_apply_needs_the_top_level_scope()
    {
        (HttpStatusCode status, _) = await CallAsync("POST", Component(reloaderId) + "/apply-breaking",
            ApiScopes.ComponentsWrite, """{"chartVersion":"2.0.0"}""");

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_breaking_apply_with_the_top_level_scope_reaches_the_upgrade_path()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", Component(reloaderId) + "/apply-breaking",
            ApiScopes.ComponentsManage, """{"chartVersion":"2.0.0","allowDowntime":true}""");

        status.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
    }

    // ── Adding a component ──

    [Fact]
    public async Task Adding_a_component_registers_it_with_its_starting_values_and_runs_the_install()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"descheduler"}""");

        // The install ran, and failed where any install on this cluster would: there is no way in.
        status.Should().Be(HttpStatusCode.UnprocessableEntity, body.ToString());
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");

        ClusterComponent added = OnCluster(clusterId).Single(c => c.Name == "descheduler");
        added.Status.Should().Be(ComponentStatus.Failed);
        added.HelmValues.Should().Be(EntKube.Web.Services.ComponentCatalog.GetByKey("descheduler")!.StartingValues());
        body.GetProperty("componentId").GetGuid().Should().Be(added.Id,
            "a caller has to be able to find the component it just added to retry it");
    }

    [Fact]
    public async Task Adding_a_component_with_values_registers_those_values()
    {
        (HttpStatusCode status, _) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"descheduler","values":"kind: Deployment\n","namespace":"kube-system"}""");

        status.Should().Be(HttpStatusCode.UnprocessableEntity);
        ClusterComponent added = OnCluster(clusterId).Single(c => c.Name == "descheduler");
        added.HelmValues.Should().Be("kind: Deployment\n");
        added.Namespace.Should().Be("kube-system");
    }

    [Fact]
    public async Task A_component_the_page_has_to_set_up_is_not_added()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"harbor"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("cluster page");
        OnCluster(clusterId).Should().NotContain(c => c.Name == "harbor");
    }

    [Fact]
    public async Task A_component_whose_dependencies_are_missing_is_not_added_and_they_are_named()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"trust-manager"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("cert-manager");
        OnCluster(clusterId).Should().NotContain(c => c.Name == "trust-manager");
    }

    [Fact]
    public async Task A_component_already_on_the_cluster_is_not_added_twice()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"reloader"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("already");
        OnCluster(clusterId).Count(c => c.Name == "reloader").Should().Be(1);
    }

    [Fact]
    public async Task Adding_a_component_that_is_registered_but_never_ran_retries_its_install()
    {
        // How a caller whose install failed tries again: the same call, now with values that work.
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"longhorn","values":"persistence:\n  defaultClassReplicaCount: 1\n"}""");

        status.Should().Be(HttpStatusCode.UnprocessableEntity, body.ToString());
        body.GetProperty("componentId").GetGuid().Should().Be(longhornId);

        ClusterComponent retried = Stored(longhornId);
        retried.Status.Should().Be(ComponentStatus.Failed, "the install ran again");
        retried.HelmValues.Should().Be("persistence:\n  defaultClassReplicaCount: 1\n");
        OnCluster(clusterId).Count(c => c.Name == "longhorn").Should().Be(1, "it was retried, not added again");
    }

    [Fact]
    public async Task An_unknown_catalog_key_is_a_bad_request()
    {
        (HttpStatusCode status, _) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"no-such-component"}""");

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Nothing_is_added_to_another_tenants_cluster()
    {
        (HttpStatusCode status, _) = await CallAsync("POST", $"/api/v1/clusters/{strangerClusterId}/components",
            ApiScopes.ComponentsManage, """{"catalogKey":"descheduler"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        OnCluster(strangerClusterId).Should().NotContain(c => c.Name == "descheduler");
    }

    [Fact]
    public async Task Adding_needs_the_top_level_scope()
    {
        (HttpStatusCode status, _) = await CallAsync("POST", $"/api/v1/clusters/{clusterId}/components",
            ApiScopes.ComponentsWrite, """{"catalogKey":"descheduler"}""");

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    // ── Removing a component ──

    [Fact]
    public async Task Uninstalling_runs_the_uninstall_and_records_how_it_ended()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", Component(reloaderId) + "/uninstall",
            ApiScopes.ComponentsManage);

        status.Should().Be(HttpStatusCode.UnprocessableEntity, body.ToString());
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");

        ClusterComponent after = Stored(reloaderId);
        after.Status.Should().Be(ComponentStatus.Failed, "an uninstall that could not run is not left Uninstalling");
        after.LastError.Should().Contain("kubeconfig");
    }

    [Fact]
    public async Task A_component_that_is_not_installed_has_nothing_to_uninstall()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", Component(longhornId) + "/uninstall",
            ApiScopes.ComponentsManage);

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("not installed");
    }

    [Fact]
    public async Task Another_tenants_component_is_not_uninstalled()
    {
        (HttpStatusCode status, _) = await CallAsync("POST", Component(strangerComponentId, strangerClusterId) + "/uninstall",
            ApiScopes.ComponentsManage);

        status.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerComponentId).Status.Should().Be(ComponentStatus.Installed);
    }
}
