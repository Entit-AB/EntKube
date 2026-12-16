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
/// What a deployment is made of — its chart, its values, its Git source, its manifests — read and
/// changed through the API, so an agent can do what the deployment page does: look at how a
/// deployment is configured, change what it deploys, and then apply it with <c>SyncDeployment</c>.
///
/// <para>The story: one tenant has four deployments, one of each source a deployment can have — a
/// Helm chart, a chart kept in Git, pasted YAML, and YAML kept in Git. A second tenant has a Helm
/// deployment of its own, which every route here must treat as though it does not exist.</para>
///
/// <para>⚠️ Every write answers with the value it replaced. These routes change what the next sync
/// applies, and a model that changed the wrong thing needs the old value to put it back — so the
/// previous value is the response, rather than something the caller had to remember to read
/// first.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class DeploymentSourceApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid appId = Guid.NewGuid();

    private readonly Guid helmId = Guid.NewGuid();
    private readonly Guid gitHelmId = Guid.NewGuid();
    private readonly Guid yamlId = Guid.NewGuid();
    private readonly Guid gitYamlId = Guid.NewGuid();

    private readonly Guid configMapManifestId = Guid.NewGuid();
    private readonly Guid workloadManifestId = Guid.NewGuid();
    private readonly Guid gitManifestId = Guid.NewGuid();

    private readonly Guid workloadResourceId = Guid.NewGuid();
    private readonly Guid podResourceId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerHelmId = Guid.NewGuid();
    private readonly Guid strangerYamlId = Guid.NewGuid();
    private readonly Guid strangerManifestId = Guid.NewGuid();

    public DeploymentSourceApiTests(GeneratedOpenApiDocumentFixture fixture)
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

        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"src-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"src-stranger-{suffix}" });
        db.Environments.AddRange(
            new Environment { Id = environmentId, TenantId = fixture.TokenTenantId, Name = $"src-env-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"src-senv-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = clusterId, TenantId = fixture.TokenTenantId, EnvironmentId = environmentId,
                Name = $"src-cluster-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"src-scluster-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.SaveChanges();

        db.Apps.AddRange(
            new App { Id = appId, CustomerId = customerId, Name = $"src-app-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"src-sapp-{suffix}" });
        db.SaveChanges();

        AppDeployment helm = Deployment(helmId, "helm", DeploymentType.HelmChart);
        helm.HelmRepoUrl = "https://charts.example/stable";
        helm.HelmChartName = "web";
        helm.HelmChartVersion = "1.2.0";
        helm.HelmValues = "replicas: 2\n";

        AppDeployment gitHelm = Deployment(gitHelmId, "git-helm", DeploymentType.GitHelm);
        gitHelm.GitUrl = "https://git.example/team/web.git";
        gitHelm.GitPath = "charts/web";
        gitHelm.GitRevision = "main";
        gitHelm.HelmValues = "fromGit: true\n";

        AppDeployment gitYaml = Deployment(gitYamlId, "git-yaml", DeploymentType.GitYaml);
        gitYaml.GitUrl = "https://git.example/team/api.git";
        gitYaml.GitPath = "deploy";
        gitYaml.GitRevision = "release";
        gitYaml.GitAutoSync = true;
        gitYaml.GitLastSyncedCommit = "abc1234";
        gitYaml.GitLastSyncedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        AppDeployment strangerHelm = Deployment(strangerHelmId, "stranger-helm", DeploymentType.HelmChart);
        strangerHelm.AppId = strangerAppId;
        strangerHelm.EnvironmentId = strangerEnvironmentId;
        strangerHelm.ClusterId = strangerClusterId;
        strangerHelm.HelmChartName = "theirs";
        strangerHelm.HelmChartVersion = "9.9.9";
        strangerHelm.HelmValues = "secret: theirs\n";

        AppDeployment strangerYaml = Deployment(strangerYamlId, "stranger-yaml", DeploymentType.Yaml);
        strangerYaml.AppId = strangerAppId;
        strangerYaml.EnvironmentId = strangerEnvironmentId;
        strangerYaml.ClusterId = strangerClusterId;

        db.AppDeployments.AddRange(
            helm, gitHelm, Deployment(yamlId, "yaml", DeploymentType.Yaml), gitYaml, strangerHelm, strangerYaml);
        db.SaveChanges();

        // Inserted out of their apply order, so an answer in sort order is the route's doing.
        db.DeploymentManifests.AddRange(
            Manifest(workloadManifestId, yamlId, "Deployment", "web", 20, "kind: Deployment\n"),
            Manifest(configMapManifestId, yamlId, "ConfigMap", "web-config", 10, "kind: ConfigMap\n"),
            Manifest(gitManifestId, gitYamlId, "Deployment", "api", 10, "kind: Deployment\n"),
            Manifest(strangerManifestId, strangerYamlId, "Secret", "theirs", 10, "kind: Secret\n"));
        db.SaveChanges();

        db.DeploymentResources.Add(new DeploymentResource
        {
            Id = workloadResourceId, DeploymentId = helmId, Group = "apps", Version = "v1",
            Kind = "Deployment", Name = "web", Namespace = $"ns-{suffix}",
            SyncStatus = SyncStatus.Synced, HealthStatus = HealthStatus.Degraded,
            StatusMessage = "1 of 2 replicas available",
        });
        db.SaveChanges();

        db.DeploymentResources.Add(new DeploymentResource
        {
            Id = podResourceId, DeploymentId = helmId, Group = "", Version = "v1",
            Kind = "Pod", Name = "web-7d9f", Namespace = $"ns-{suffix}",
            SyncStatus = SyncStatus.Synced, HealthStatus = HealthStatus.Healthy,
            ParentResourceId = workloadResourceId,
        });
        db.SaveChanges();
    }

    private AppDeployment Deployment(Guid id, string name, DeploymentType type) => new()
    {
        Id = id,
        AppId = appId,
        Name = $"{name}-{suffix}",
        EnvironmentId = environmentId,
        ClusterId = clusterId,
        Namespace = $"ns-{suffix}",
        Type = type,
    };

    private static DeploymentManifest Manifest(
        Guid id, Guid deploymentId, string kind, string name, int order, string yaml) => new()
    {
        Id = id, DeploymentId = deploymentId, Kind = kind, Name = name, SortOrder = order, YamlContent = yaml,
    };

    public void Dispose()
    {
        using ApplicationDbContext db = Db();
        Guid[] apps = [appId, strangerAppId];

        db.DeploymentResources.RemoveRange(db.DeploymentResources.Where(r => r.ParentResourceId != null && r.Deployment.AppId == appId));
        db.SaveChanges();
        db.DeploymentResources.RemoveRange(db.DeploymentResources.Where(r => apps.Contains(r.Deployment.AppId)));
        db.DeploymentManifests.RemoveRange(db.DeploymentManifests.Where(m => apps.Contains(m.Deployment.AppId)));
        db.SaveChanges();
        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => apps.Contains(d.AppId)));
        db.SaveChanges();
        db.Apps.RemoveRange(db.Apps.Where(a => apps.Contains(a.Id)));
        db.SaveChanges();
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => c.Id == clusterId || c.Id == strangerClusterId));
        db.SaveChanges();
        db.Customers.RemoveRange(db.Customers.Where(c => c.Id == customerId || c.Id == strangerCustomerId));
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

    private AppDeployment Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.AppDeployments.AsNoTracking().Single(d => d.Id == id);
    }

    private string StoredManifest(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.DeploymentManifests.AsNoTracking().Single(m => m.Id == id).YamlContent;
    }

    // ── Reading a deployment ──

    [Fact]
    public async Task A_helm_deployment_shows_its_chart_and_values()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", $"/api/v1/deployments/{helmId}", ApiScopes.AppsRead);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("type").GetString().Should().Be("HelmChart");
        body.GetProperty("cluster").GetString().Should().Be($"src-cluster-{suffix}");

        JsonElement helm = body.GetProperty("helm");
        helm.GetProperty("repoUrl").GetString().Should().Be("https://charts.example/stable");
        helm.GetProperty("chartName").GetString().Should().Be("web");
        helm.GetProperty("chartVersion").GetString().Should().Be("1.2.0");
        helm.GetProperty("values").GetString().Should().Be("replicas: 2\n");

        body.GetProperty("git").ValueKind.Should().Be(JsonValueKind.Null, "a chart from a repository has no Git source");
        body.GetProperty("manifests").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_yaml_deployment_shows_its_manifests_in_the_order_they_are_applied()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", $"/api/v1/deployments/{yamlId}", ApiScopes.AppsRead);

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("helm").ValueKind.Should().Be(JsonValueKind.Null);

        List<JsonElement> manifests = [.. body.GetProperty("manifests").EnumerateArray()];
        manifests.Select(m => m.GetProperty("name").GetString()).Should().Equal("web-config", "web");
        manifests[0].GetProperty("id").GetGuid().Should().Be(configMapManifestId);
        manifests[0].GetProperty("kind").GetString().Should().Be("ConfigMap");
        manifests[0].GetProperty("yaml").GetString().Should().Be("kind: ConfigMap\n");
    }

    [Fact]
    public async Task A_git_deployment_shows_where_it_is_synced_from_and_what_it_last_saw()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", $"/api/v1/deployments/{gitYamlId}", ApiScopes.AppsRead);

        status.Should().Be(HttpStatusCode.OK, body.ToString());

        JsonElement git = body.GetProperty("git");
        git.GetProperty("url").GetString().Should().Be("https://git.example/team/api.git");
        git.GetProperty("path").GetString().Should().Be("deploy");
        git.GetProperty("revision").GetString().Should().Be("release");
        git.GetProperty("autoSync").GetBoolean().Should().BeTrue();
        git.GetProperty("lastSyncedCommit").GetString().Should().Be("abc1234");
    }

    [Fact]
    public async Task A_strangers_deployment_cannot_be_read()
    {
        (HttpStatusCode status, _) = await CallAsync("GET", $"/api/v1/deployments/{strangerHelmId}", ApiScopes.AppsRead);

        status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_deployment_shows_what_is_running_and_how_healthy_it_is()
    {
        (HttpStatusCode status, JsonElement body) =
            await CallAsync("GET", $"/api/v1/deployments/{helmId}/resources", ApiScopes.AppsRead);

        status.Should().Be(HttpStatusCode.OK, body.ToString());

        List<JsonElement> resources = [.. body.EnumerateArray()];
        resources.Should().HaveCount(2);

        JsonElement workload = resources.Single(r => r.GetProperty("kind").GetString() == "Deployment");
        workload.GetProperty("healthStatus").GetString().Should().Be("Degraded");
        workload.GetProperty("statusMessage").GetString().Should().Be("1 of 2 replicas available");

        JsonElement pod = resources.Single(r => r.GetProperty("kind").GetString() == "Pod");
        pod.GetProperty("parentId").GetGuid().Should().Be(workloadResourceId, "the tree is how a pod is traced to its workload");
    }

    [Fact]
    public async Task A_strangers_deployment_resources_cannot_be_listed()
    {
        (HttpStatusCode status, _) =
            await CallAsync("GET", $"/api/v1/deployments/{strangerHelmId}/resources", ApiScopes.AppsRead);

        status.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Changing the chart ──

    [Fact]
    public async Task Changing_the_chart_version_keeps_the_repository_and_answers_with_what_it_replaced()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/deployments/{helmId}/chart", ApiScopes.AppsWrite, """{"version":"1.3.0"}""");

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("previous").GetProperty("chartVersion").GetString().Should().Be("1.2.0");
        body.GetProperty("current").GetProperty("chartVersion").GetString().Should().Be("1.3.0");
        body.GetProperty("current").GetProperty("repoUrl").GetString().Should().Be("https://charts.example/stable");

        AppDeployment stored = Stored(helmId);
        stored.HelmChartVersion.Should().Be("1.3.0");
        stored.HelmChartName.Should().Be("web", "an omitted chart name is unchanged, not cleared");
        stored.HelmRepoUrl.Should().Be("https://charts.example/stable");
    }

    [Fact]
    public async Task A_chart_needs_a_version()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{helmId}/chart", ApiScopes.AppsWrite, """{"version":"  "}""");

        status.Should().Be(HttpStatusCode.BadRequest);
        Stored(helmId).HelmChartVersion.Should().Be("1.2.0");
    }

    /// <summary>
    /// A chart kept in Git is versioned by its Git revision. Setting a version here would be
    /// stored and never used, which is worse than refusing.
    /// </summary>
    [Theory]
    [InlineData("yaml")]
    [InlineData("git-helm")]
    public async Task Only_a_chart_from_a_repository_has_a_version_to_change(string which)
    {
        Guid id = which == "yaml" ? yamlId : gitHelmId;

        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/deployments/{id}/chart", ApiScopes.AppsWrite, """{"version":"1.3.0"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain(which == "yaml" ? "Yaml" : "GitHelm");
    }

    [Fact]
    public async Task A_strangers_chart_cannot_be_changed()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{strangerHelmId}/chart", ApiScopes.AppsWrite, """{"version":"0.0.1"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerHelmId).HelmChartVersion.Should().Be("9.9.9");
    }

    // ── Changing Helm values ──

    [Fact]
    public async Task Helm_values_are_replaced_and_the_old_values_come_back()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/deployments/{helmId}/helm-values", ApiScopes.AppsWrite, """{"values":"replicas: 3\n"}""");

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("previous").GetProperty("values").GetString().Should().Be("replicas: 2\n");
        body.GetProperty("current").GetProperty("values").GetString().Should().Be("replicas: 3\n");
        Stored(helmId).HelmValues.Should().Be("replicas: 3\n");
    }

    /// <summary>The next Git sync overwrites a Git chart's values, so an edit here would silently vanish.</summary>
    [Fact]
    public async Task A_git_charts_values_come_from_git_and_are_not_changed_here()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/deployments/{gitHelmId}/helm-values", ApiScopes.AppsWrite, """{"values":"x: 1\n"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("detail").GetString().Should().Contain("Git");
        Stored(gitHelmId).HelmValues.Should().Be("fromGit: true\n");
    }

    [Fact]
    public async Task A_strangers_values_cannot_be_changed()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{strangerHelmId}/helm-values", ApiScopes.AppsWrite, """{"values":"x: 1\n"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerHelmId).HelmValues.Should().Be("secret: theirs\n");
    }

    // ── Changing the Git source ──

    /// <summary>
    /// A new revision is a new thing to deploy, so what the deployment last synced no longer
    /// describes it: the record of the last commit is cleared, as the deployment page does.
    /// </summary>
    [Fact]
    public async Task Changing_the_revision_keeps_the_rest_and_forgets_the_last_synced_commit()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/deployments/{gitYamlId}/git", ApiScopes.AppsWrite, """{"revision":"v2.0.0"}""");

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("previous").GetProperty("revision").GetString().Should().Be("release");
        body.GetProperty("previous").GetProperty("lastSyncedCommit").GetString().Should().Be("abc1234");
        body.GetProperty("current").GetProperty("revision").GetString().Should().Be("v2.0.0");

        AppDeployment stored = Stored(gitYamlId);
        stored.GitRevision.Should().Be("v2.0.0");
        stored.GitUrl.Should().Be("https://git.example/team/api.git", "an omitted URL is unchanged, not cleared");
        stored.GitPath.Should().Be("deploy");
        stored.GitAutoSync.Should().BeTrue();
        stored.GitLastSyncedCommit.Should().BeNull();
    }

    [Fact]
    public async Task A_deployment_not_kept_in_git_has_no_git_source_to_change()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{helmId}/git", ApiScopes.AppsWrite, """{"revision":"main"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        Stored(helmId).GitRevision.Should().BeNull();
    }

    [Fact]
    public async Task A_strangers_git_source_cannot_be_changed()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{strangerHelmId}/git", ApiScopes.AppsWrite, """{"revision":"main"}""");

        status.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Changing a manifest ──

    [Fact]
    public async Task A_manifest_is_replaced_and_the_old_yaml_comes_back()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"/api/v1/deployments/{yamlId}/manifests/{workloadManifestId}", ApiScopes.AppsWrite,
            """{"yaml":"kind: Deployment\nspec: {}\n"}""");

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("previous").GetProperty("yaml").GetString().Should().Be("kind: Deployment\n");
        body.GetProperty("current").GetProperty("yaml").GetString().Should().Be("kind: Deployment\nspec: {}\n");
        StoredManifest(workloadManifestId).Should().Be("kind: Deployment\nspec: {}\n");
    }

    /// <summary>
    /// The manifest must belong to the deployment named in the path. Otherwise the path's
    /// deployment is only decoration, and the check of whose deployment it is checks nothing.
    /// </summary>
    [Fact]
    public async Task A_manifest_is_found_only_under_its_own_deployment()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{helmId}/manifests/{workloadManifestId}", ApiScopes.AppsWrite,
            """{"yaml":"kind: Nothing\n"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        StoredManifest(workloadManifestId).Should().Be("kind: Deployment\n");
    }

    [Fact]
    public async Task A_git_deployments_manifests_come_from_git_and_are_not_changed_here()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{gitYamlId}/manifests/{gitManifestId}", ApiScopes.AppsWrite,
            """{"yaml":"kind: Nothing\n"}""");

        status.Should().Be(HttpStatusCode.Conflict);
        StoredManifest(gitManifestId).Should().Be("kind: Deployment\n");
    }

    [Fact]
    public async Task A_strangers_manifest_cannot_be_changed()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{strangerYamlId}/manifests/{strangerManifestId}", ApiScopes.AppsWrite,
            """{"yaml":"kind: Nothing\n"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        StoredManifest(strangerManifestId).Should().Be("kind: Secret\n");
    }

    [Fact]
    public async Task Changing_what_a_deployment_deploys_needs_the_write_scope()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "PUT", $"/api/v1/deployments/{helmId}/chart", ApiScopes.AppsRead, """{"version":"1.3.0"}""");

        status.Should().Be(HttpStatusCode.Forbidden);
        Stored(helmId).HelmChartVersion.Should().Be("1.2.0");
    }
}
