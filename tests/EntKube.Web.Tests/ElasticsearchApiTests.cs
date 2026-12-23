using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's Elasticsearch clusters through the API, so an agent can do what an operator does on the
/// Search tab: create and delete a cluster, make its users and change what they may do, bind apps to it,
/// sync and unbind them — without ever being handed a password.
///
/// <para>The story: one tenant runs production on a Kubernetes cluster with the ECK operator, and a lab
/// cluster without it. Production holds "logs", with the users "shop" (a writer on shop-*) and
/// "reader", and the shop's web deployment bound to it as shop. The lab holds "archive", a single
/// all-roles node with the user "archiver" and no Kibana. A second tenant has a Kubernetes cluster, an
/// Elasticsearch cluster, a user, a deployment and a binding of its own, which every route here must
/// treat as though they do not exist.</para>
///
/// <para>None of the Kubernetes clusters has a kubeconfig. So whatever reaches a live cluster ends with
/// EntKube saying it has no way in. That is how the tests know the request got all the way through the
/// API's own checks and into the service.</para>
///
/// <para>The page's levels: reading is <c>databases:read</c> (Databases: View); users, their access and
/// bindings are <c>databases:write</c> (Edit); creating and deleting a cluster is
/// <c>databases:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class ElasticsearchApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid productionClusterId = Guid.NewGuid();
    private readonly Guid labClusterId = Guid.NewGuid();
    private readonly Guid logsId = Guid.NewGuid();
    private readonly Guid archiveId = Guid.NewGuid();
    private readonly Guid shopUserId = Guid.NewGuid();
    private readonly Guid readerUserId = Guid.NewGuid();
    private readonly Guid archiverUserId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid shopDeploymentId = Guid.NewGuid();
    private readonly Guid shopWorkerDeploymentId = Guid.NewGuid();
    private readonly Guid shopBindingId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerSearchId = Guid.NewGuid();
    private readonly Guid strangerUserId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerDeploymentId = Guid.NewGuid();
    private readonly Guid strangerBindingId = Guid.NewGuid();

    public ElasticsearchApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private string Logs => $"logs-{suffix}";

    private string Archive => $"archive-{suffix}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"esstranger-{suffix}", Slug = $"esstranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"esprod-{suffix}" },
            new Environment { Id = labId, TenantId = fixture.TokenTenantId, Name = $"eslab-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"estheirs-{suffix}" });
        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"es-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"es-scust-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Name = $"es-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = labClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = labId,
                Name = $"es-lab-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"es-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.Apps.AddRange(
            new App { Id = shopId, CustomerId = customerId, Name = $"esshop-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"estheirs-{suffix}" });
        db.SaveChanges();

        // Production runs the ECK operator; the lab does not. The stranger's cluster does too.
        db.ClusterComponents.AddRange(
            new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = productionClusterId, Name = "eck-operator",
                ReleaseName = "elastic-operator", HelmChartName = "eck-operator",
                ComponentType = "HelmChart", Status = ComponentStatus.Installed, Namespace = "elastic-system",
            },
            new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = strangerClusterId, Name = "eck-operator",
                ReleaseName = "elastic-operator", HelmChartName = "eck-operator",
                ComponentType = "HelmChart", Status = ComponentStatus.Installed, Namespace = "elastic-system",
            });
        db.ElasticsearchClusters.AddRange(
            new ElasticsearchCluster
            {
                Id = logsId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Logs, Namespace = "search", StorageClass = "fast",
                Status = ElasticsearchClusterStatus.Running, Health = "green",
            },
            new ElasticsearchCluster
            {
                Id = archiveId, TenantId = fixture.TokenTenantId, KubernetesClusterId = labClusterId,
                Name = Archive, Namespace = "search", MasterCount = 1, MasterStorageSize = "50Gi", HotCount = 0,
                KibanaEnabled = false, Status = ElasticsearchClusterStatus.Running,
            },
            new ElasticsearchCluster
            {
                Id = strangerSearchId, TenantId = strangerTenantId, KubernetesClusterId = strangerClusterId,
                Name = $"theirs-{suffix}", Namespace = "search", Status = ElasticsearchClusterStatus.Running,
            });
        db.AppDeployments.AddRange(
            new AppDeployment
            {
                Id = shopDeploymentId, AppId = shopId, Name = $"esshop-web-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shop-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = shopWorkerDeploymentId, AppId = shopId, Name = $"esshop-worker-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shopw-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = strangerDeploymentId, AppId = strangerAppId, Name = $"estheirs-web-{suffix}",
                EnvironmentId = strangerEnvironmentId, ClusterId = strangerClusterId,
                Namespace = $"theirs-{suffix}", Type = DeploymentType.Yaml,
            });
        db.SaveChanges();

        db.ElasticsearchUsers.AddRange(
            new ElasticsearchUser
            {
                Id = shopUserId, TenantId = fixture.TokenTenantId, ElasticsearchClusterId = logsId,
                Username = "shop", IndexPattern = "shop-*", Access = ElasticsearchAccess.Writer,
                LastAppliedAt = DateTime.UtcNow.AddDays(-1),
            },
            new ElasticsearchUser
            {
                Id = readerUserId, TenantId = fixture.TokenTenantId, ElasticsearchClusterId = logsId,
                Username = "reader", IndexPattern = "logs-*", Access = ElasticsearchAccess.Viewer,
                KibanaAccess = ElasticsearchKibanaAccess.Read,
            },
            new ElasticsearchUser
            {
                Id = archiverUserId, TenantId = fixture.TokenTenantId, ElasticsearchClusterId = archiveId,
                Username = "archiver", IndexPattern = "archive-*", Access = ElasticsearchAccess.Manager,
            },
            new ElasticsearchUser
            {
                Id = strangerUserId, TenantId = strangerTenantId, ElasticsearchClusterId = strangerSearchId,
                Username = "theirs", IndexPattern = "*", Access = ElasticsearchAccess.Writer,
            });
        db.SaveChanges();

        db.ElasticsearchBindings.AddRange(
            new ElasticsearchBinding
            {
                Id = shopBindingId, TenantId = fixture.TokenTenantId, ElasticsearchClusterId = logsId,
                AppDeploymentId = shopDeploymentId, ElasticsearchUserId = shopUserId,
                KubernetesSecretName = "shop-es", LastSyncedAt = DateTime.UtcNow.AddDays(-1),
            },
            new ElasticsearchBinding
            {
                Id = strangerBindingId, TenantId = strangerTenantId, ElasticsearchClusterId = strangerSearchId,
                AppDeploymentId = strangerDeploymentId, ElasticsearchUserId = strangerUserId,
                KubernetesSecretName = "theirs-es",
            });
        db.SaveChanges();
    }

    public void Dispose()
    {
        Guid[] kubernetes = [productionClusterId, labClusterId, strangerClusterId];
        Guid[] deployments = [shopDeploymentId, shopWorkerDeploymentId, strangerDeploymentId];

        using ApplicationDbContext db = Db();
        List<Guid> searches = [.. db.ElasticsearchClusters.Where(c => kubernetes.Contains(c.KubernetesClusterId)).Select(c => c.Id)];

        db.ElasticsearchBindings.RemoveRange(db.ElasticsearchBindings.Where(
            b => deployments.Contains(b.AppDeploymentId) || searches.Contains(b.ElasticsearchClusterId)));
        db.SaveChanges();
        db.ElasticsearchUsers.RemoveRange(db.ElasticsearchUsers.Where(u => searches.Contains(u.ElasticsearchClusterId)));
        db.SaveChanges();
        db.ElasticsearchClusters.RemoveRange(db.ElasticsearchClusters.Where(c => searches.Contains(c.Id)));
        db.ClusterComponents.RemoveRange(db.ClusterComponents.Where(c => kubernetes.Contains(c.ClusterId)));
        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => deployments.Contains(d.Id)));
        db.SaveChanges();
        db.Apps.RemoveRange(db.Apps.Where(a => a.Id == shopId || a.Id == strangerAppId));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => kubernetes.Contains(c.Id)));
        db.SaveChanges();
        db.Customers.RemoveRange(db.Customers.Where(c => c.Id == customerId || c.Id == strangerCustomerId));
        db.Environments.RemoveRange(db.Environments.Where(e => e.Id == productionId || e.Id == labId || e.Id == strangerEnvironmentId));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    private static JsonElement Named(JsonElement array, string name) =>
        array.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);

    /// <summary>Every property name anywhere in an answer, so one called "password" cannot hide in a nested object.</summary>
    private static IEnumerable<string> PropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                yield return property.Name;

                foreach (string inner in PropertyNames(property.Value))
                {
                    yield return inner;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                foreach (string inner in PropertyNames(item))
                {
                    yield return inner;
                }
            }
        }
    }

    private ElasticsearchCluster? Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.ElasticsearchClusters.AsNoTracking().SingleOrDefault(c => c.Id == id);
    }

    private ElasticsearchUser? StoredUser(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.ElasticsearchUsers.AsNoTracking().SingleOrDefault(u => u.Id == id);
    }

    private ElasticsearchBinding? StoredBinding(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.ElasticsearchBindings.AsNoTracking().SingleOrDefault(b => b.Id == id);
    }

    private int ClustersNamed(string name)
    {
        using ApplicationDbContext db = Db();
        return db.ElasticsearchClusters.Count(c => c.Name == name);
    }

    private int UsersNamed(Guid clusterId, string username)
    {
        using ApplicationDbContext db = Db();
        return db.ElasticsearchUsers.Count(u => u.ElasticsearchClusterId == clusterId && u.Username == username);
    }

    private int BindingsOf(Guid deploymentId)
    {
        using ApplicationDbContext db = Db();
        return db.ElasticsearchBindings.Count(b => b.AppDeploymentId == deploymentId);
    }

    /// <summary>A create body; <paramref name="field"/> set to <paramref name="value"/> when given, the rest left to the defaults.</summary>
    private string CreateBody(string? name = null, Guid? kubernetesClusterId = null, string? field = null, object? value = null)
    {
        Dictionary<string, object?> body = new()
        {
            ["kubernetesClusterId"] = kubernetesClusterId ?? productionClusterId,
            ["name"] = name ?? $"fresh-{suffix}",
        };

        if (field is not null)
        {
            // "hot.memory" sets the hot tier's memory; "kibana.count" Kibana's count.
            string[] path = field.Split('.');

            if (path.Length == 2)
            {
                body[path[0]] = new Dictionary<string, object?> { [path[1]] = value };
            }
            else
            {
                body[field] = value;
            }
        }

        return JsonSerializer.Serialize(body);
    }

    private static string UserBody(
        string? username = "fresh", string? indexPattern = "fresh-*", string? access = "Writer",
        string? kibanaAccess = null, string? kibanaSpaceId = null) =>
        JsonSerializer.Serialize(new { username, indexPattern, access, kibanaAccess, kibanaSpaceId });

    private string BindingBody(Guid? elasticsearchClusterId = null, Guid? userId = null, string? secretName = "worker-es") =>
        JsonSerializer.Serialize(new { elasticsearchClusterId = elasticsearchClusterId ?? logsId, userId = userId ?? readerUserId, secretName });

    // ── Reading ──

    [Fact]
    public async Task ListElasticsearchClusters_ShowsTheTenantsClusters_InOneEnvironmentWhenAsked_AndNoStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/elasticsearch-clusters", ApiScopes.DatabasesRead);
        (HttpStatusCode inProduction, JsonElement production, _) =
            await CallAsync("GET", $"/api/v1/elasticsearch-clusters?environmentId={productionId}", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement clusters = body.GetProperty("clusters");
        clusters.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain([logsId, archiveId])
            .And.NotContain(strangerSearchId);

        JsonElement logs = Named(clusters, Logs);
        logs.GetProperty("version").GetString().Should().Be("9.5.0");
        logs.GetProperty("master").GetProperty("count").GetInt32().Should().Be(3);
        logs.GetProperty("hot").GetProperty("memory").GetString().Should().Be("4Gi");
        logs.GetProperty("warm").GetProperty("count").GetInt32().Should().Be(0);
        logs.GetProperty("kibana").GetProperty("enabled").GetBoolean().Should().BeTrue();
        logs.GetProperty("health").GetString().Should().Be("green");
        logs.GetProperty("userCount").GetInt32().Should().Be(2);
        logs.GetProperty("bindingCount").GetInt32().Should().Be(1);
        logs.GetProperty("environmentName").GetString().Should().Be($"esprod-{suffix}");

        inProduction.Should().Be(HttpStatusCode.OK);
        production.GetProperty("clusters").EnumerateArray().Select(c => c.GetProperty("id").GetGuid())
            .Should().Contain(logsId).And.NotContain(archiveId);
        PropertyNames(body).Should().NotContain(n => n.Equals("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetElasticsearchCluster_ShowsItsUsersBindingsAndEndpoints_AndSaysWhyTheLiveStateIsMissing_AndNeverAPassword()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/elasticsearch-clusters/{logsId}", ApiScopes.DatabasesRead);
        (HttpStatusCode archived, JsonElement archive, _) =
            await CallAsync("GET", $"/api/v1/elasticsearch-clusters/{archiveId}", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/elasticsearch-clusters/{strangerSearchId}", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("endpoint").GetString().Should().Be($"https://{Logs}-es-http.search.svc:9200");
        body.GetProperty("kibanaEndpoint").GetString().Should().Be($"https://{Logs}-kb-http.search.svc:5601");
        body.GetProperty("users").EnumerateArray().Select(u => u.GetProperty("username").GetString())
            .Should().BeEquivalentTo(["shop", "reader"]);
        JsonElement shop = body.GetProperty("users").EnumerateArray().Single(u => u.GetProperty("username").GetString() == "shop");
        shop.GetProperty("access").GetString().Should().Be("Writer");
        shop.GetProperty("credentialsSecretName").GetString().Should().Be("es-user-shop");
        body.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("id").GetGuid()).Should().Equal([shopBindingId]);
        body.GetProperty("live").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("liveError").GetString().Should().Contain("kubeconfig");
        PropertyNames(body).Should().NotContain(n => n.Equals("password", StringComparison.OrdinalIgnoreCase));

        archived.Should().Be(HttpStatusCode.OK);
        archive.GetProperty("kibanaEndpoint").ValueKind.Should().Be(JsonValueKind.Null, "the archive runs no Kibana");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListElasticsearchUsers_OfTheTenantsCluster_AndNotAStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/elasticsearch-clusters/{logsId}/users", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/elasticsearch-clusters/{strangerSearchId}/users", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement reader = body.GetProperty("users").EnumerateArray().Single(u => u.GetProperty("id").GetGuid() == readerUserId);
        reader.GetProperty("indexPattern").GetString().Should().Be("logs-*");
        reader.GetProperty("access").GetString().Should().Be("Viewer");
        reader.GetProperty("kibanaAccess").GetString().Should().Be("Read");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListElasticsearchBindings_ShowsWhatTheDeploymentIsBoundTo_AndNotAStrangersDeployment()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopDeploymentId}/elasticsearch-bindings", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/deployments/{strangerDeploymentId}/elasticsearch-bindings", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("elasticsearchClusterName").GetString().Should().Be(Logs);
        binding.GetProperty("username").GetString().Should().Be("shop");
        binding.GetProperty("secretName").GetString().Should().Be("shop-es");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A row stored under this tenant, on its own deployment, that names another tenant's cluster and
    /// user. The tenant has no claim to them, so the row is neither listed nor reached: syncing it would
    /// read a stranger's password, and unbinding it would touch what it delivered.
    /// </summary>
    [Fact]
    public async Task ARowOfTheTenantsOwnThatNamesAStrangersCluster_IsNeitherListedNorReached()
    {
        Guid strayId = Guid.NewGuid();

        using (ApplicationDbContext db = Db())
        {
            db.ElasticsearchBindings.Add(new ElasticsearchBinding
            {
                Id = strayId, TenantId = fixture.TokenTenantId, ElasticsearchClusterId = strangerSearchId,
                AppDeploymentId = shopWorkerDeploymentId, ElasticsearchUserId = strangerUserId, KubernetesSecretName = "stray-es",
            });
            db.SaveChanges();
        }

        (HttpStatusCode listed, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings", ApiScopes.DatabasesRead);
        (HttpStatusCode removed, _, string removedRaw) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings/{strayId}", ApiScopes.DatabasesWrite);
        (HttpStatusCode synced, _, string syncedRaw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings/{strayId}/sync", ApiScopes.DatabasesWrite);

        listed.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("bindings").GetArrayLength().Should().Be(0);
        raw.Should().NotContain("stray-es");
        removed.Should().Be(HttpStatusCode.NotFound, removedRaw);
        synced.Should().Be(HttpStatusCode.NotFound, syncedRaw);
        StoredBinding(strayId).Should().NotBeNull();
    }

    // ── Creating and deleting a cluster ──

    /// <summary>
    /// What the form would not send, and what would leave its line of the manifest it is written into:
    /// the name becomes StatefulSets and Services, the version an image tag, the sizes and class volumes',
    /// and the shape one Elasticsearch could not run.
    /// </summary>
    [Theory]
    [InlineData("name", "Logs_Q")]
    [InlineData("name", "1logs")]
    [InlineData("name", "a-search-name-far-too-long-for-eck-xy")]
    [InlineData("namespace", "Sea Rch")]
    [InlineData("version", "latest")]
    [InlineData("version", "7.17.0")]
    [InlineData("version", "9.5.0\n  http: {}")]
    [InlineData("storageClass", "fast\n    storage: 1Ti")]
    [InlineData("master.count", 2)]
    [InlineData("master.count", 11)]
    [InlineData("hot.count", 51)]
    [InlineData("hot.memory", "lots")]
    [InlineData("hot.memory", "4Gi\n  x: y")]
    [InlineData("hot.memory", "512Mi")]
    [InlineData("hot.cpu", "fast")]
    [InlineData("hot.cpu", "4Gi")]
    [InlineData("kibana.cpu", "1e3")]
    [InlineData("warm.storage", "a lot")]
    [InlineData("kibana.count", 11)]
    [InlineData("kibana.memory", "1 Gi")]
    public async Task CreateElasticsearchCluster_RefusesWhatThePageWouldNotOffer(string field, object value)
    {
        string? name = field == "name" ? (string)value : null;

        (HttpStatusCode status, _, string raw) = await CallAsync("POST", "/api/v1/elasticsearch-clusters", ApiScopes.DatabasesManage,
            field == "name" ? CreateBody(name: name) : CreateBody(field: field, value: value));

        // The refusal says which part of the cluster the caller has to change: the field, or the tier
        // it belongs to. A size given as a CPU ("4Gi") or an exponent ("1e3") would pass the service's
        // looser quantity check, so only the API's own shape check stops those two.
        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().ContainEquivalentOf(field.Split('.')[0]);
        ClustersNamed(name ?? $"fresh-{suffix}").Should().Be(0);
    }

    [Fact]
    public async Task CreateElasticsearchCluster_NeedsTheTenantsClusterAndTheOperator_AndAFreeName_ThenReachesTheService()
    {
        (HttpStatusCode theirs, _, _) = await CallAsync("POST", "/api/v1/elasticsearch-clusters", ApiScopes.DatabasesManage,
            CreateBody(kubernetesClusterId: strangerClusterId));
        (HttpStatusCode noOperator, _, string noOperatorRaw) = await CallAsync("POST", "/api/v1/elasticsearch-clusters", ApiScopes.DatabasesManage,
            CreateBody(kubernetesClusterId: labClusterId));
        (HttpStatusCode taken, _, string takenRaw) = await CallAsync("POST", "/api/v1/elasticsearch-clusters", ApiScopes.DatabasesManage,
            CreateBody(name: Logs, field: "namespace", value: "search"));
        (HttpStatusCode reached, _, string reachedRaw) = await CallAsync("POST", "/api/v1/elasticsearch-clusters", ApiScopes.DatabasesManage,
            CreateBody());

        theirs.Should().Be(HttpStatusCode.NotFound);
        noOperator.Should().Be(HttpStatusCode.Conflict, noOperatorRaw);
        noOperatorRaw.Should().Contain("eck-operator");
        taken.Should().Be(HttpStatusCode.Conflict, takenRaw);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, reachedRaw);
        reachedRaw.Should().Contain("kubeconfig");
        ClustersNamed($"fresh-{suffix}").Should().Be(0, "a cluster that could not be reached leaves nothing");
    }

    [Fact]
    public async Task DeleteElasticsearchCluster_RefusesWithoutAWayIn_AndChangesNothing_AndNotAStrangers()
    {
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE", $"/api/v1/elasticsearch-clusters/{strangerSearchId}", ApiScopes.DatabasesManage);
        (HttpStatusCode refused, _, string raw) = await CallAsync("DELETE", $"/api/v1/elasticsearch-clusters/{logsId}", ApiScopes.DatabasesManage);

        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerSearchId).Should().NotBeNull();
        refused.Should().Be(HttpStatusCode.Conflict, raw);
        raw.Should().Contain("kubeconfig");
        Stored(logsId)!.Status.Should().Be(ElasticsearchClusterStatus.Running);
        StoredBinding(shopBindingId).Should().NotBeNull();
    }

    // ── Users ──

    [Theory]
    [InlineData("username", "Fresh")]
    [InlineData("username", "-fresh")]
    [InlineData("username", "fresh.user")]
    [InlineData("username", "")]
    [InlineData("indexPattern", "")]
    [InlineData("indexPattern", "fresh *")]
    [InlineData("indexPattern", "fresh-\"*")]
    [InlineData("access", "Admin")]
    [InlineData("access", null)]
    [InlineData("kibanaAccess", "Some")]
    [InlineData("kibanaSpaceId", "Bad Space")]
    public async Task CreateElasticsearchUser_RefusesWhatThePageWouldNotSend(string field, string? value)
    {
        string body = field switch
        {
            "username" => UserBody(username: value),
            "indexPattern" => UserBody(indexPattern: value),
            "access" => UserBody(access: value),
            "kibanaAccess" => UserBody(kibanaAccess: value),
            _ => UserBody(kibanaAccess: "Read", kibanaSpaceId: value),
        };

        (HttpStatusCode status, _, string raw) =
            await CallAsync("POST", $"/api/v1/elasticsearch-clusters/{logsId}/users", ApiScopes.DatabasesWrite, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        UsersNamed(logsId, "fresh").Should().Be(0);
    }

    /// <summary>
    /// A name another user has, one of Elasticsearch's own, or one of EntKube's exporter's — its user,
    /// or "exporter", whose role would be the exporter's role.
    /// </summary>
    [Theory]
    [InlineData("shop")]
    [InlineData("elastic")]
    [InlineData("exporter")]
    [InlineData("{logs}-exporter")]
    public async Task CreateElasticsearchUser_RefusesANameThatIsSomeoneElses(string username)
    {
        username = username.Replace("{logs}", Logs);

        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/elasticsearch-clusters/{logsId}/users", ApiScopes.DatabasesWrite, UserBody(username: username));

        status.Should().Be(HttpStatusCode.Conflict, raw);
        UsersNamed(logsId, username).Should().Be(username == "shop" ? 1 : 0);
    }

    [Fact]
    public async Task CreateElasticsearchUser_OnTheTenantsCluster_ReachesTheService_AndNotOnAStrangers()
    {
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "POST", $"/api/v1/elasticsearch-clusters/{strangerSearchId}/users", ApiScopes.DatabasesWrite, UserBody());
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/elasticsearch-clusters/{logsId}/users", ApiScopes.DatabasesWrite,
            UserBody(kibanaAccess: "Read", kibanaSpaceId: "shop-space"));

        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        UsersNamed(logsId, "fresh").Should().Be(0);
    }

    [Fact]
    public async Task SetElasticsearchUserAccess_OnlyThroughItsCluster_AndKeepsWhatTheClusterGrantsWhenItCannotReachIt()
    {
        string narrower = JsonSerializer.Serialize(new { indexPattern = "shop-public-*", access = "Viewer" });

        (HttpStatusCode wrongCluster, _, _) = await CallAsync(
            "PUT", $"/api/v1/elasticsearch-clusters/{archiveId}/users/{shopUserId}/access", ApiScopes.DatabasesWrite, narrower);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "PUT", $"/api/v1/elasticsearch-clusters/{strangerSearchId}/users/{strangerUserId}/access", ApiScopes.DatabasesWrite, narrower);
        (HttpStatusCode invalid, _, string invalidRaw) = await CallAsync(
            "PUT", $"/api/v1/elasticsearch-clusters/{logsId}/users/{shopUserId}/access", ApiScopes.DatabasesWrite,
            JsonSerializer.Serialize(new { indexPattern = "shop-*", access = "Owner" }));
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "PUT", $"/api/v1/elasticsearch-clusters/{logsId}/users/{shopUserId}/access", ApiScopes.DatabasesWrite, narrower);

        wrongCluster.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        invalid.Should().Be(HttpStatusCode.BadRequest, invalidRaw);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");

        ElasticsearchUser shop = StoredUser(shopUserId)!;
        shop.Access.Should().Be(ElasticsearchAccess.Writer, "nothing reached Elasticsearch, so the user still writes");
        shop.IndexPattern.Should().Be("shop-*");
    }

    [Fact]
    public async Task ApplyElasticsearchUser_OnlyThroughItsCluster_ThenReachesTheService()
    {
        (HttpStatusCode wrongCluster, _, _) = await CallAsync(
            "POST", $"/api/v1/elasticsearch-clusters/{logsId}/users/{archiverUserId}/apply", ApiScopes.DatabasesWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/elasticsearch-clusters/{archiveId}/users/{archiverUserId}/apply", ApiScopes.DatabasesWrite);

        wrongCluster.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
    }

    [Fact]
    public async Task DeleteElasticsearchUser_RefusesOneAppsConnectAs_AndKeepsOneItCannotTakeOff()
    {
        (HttpStatusCode bound, _, string boundRaw) = await CallAsync(
            "DELETE", $"/api/v1/elasticsearch-clusters/{logsId}/users/{shopUserId}", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "DELETE", $"/api/v1/elasticsearch-clusters/{strangerSearchId}/users/{strangerUserId}", ApiScopes.DatabasesWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "DELETE", $"/api/v1/elasticsearch-clusters/{logsId}/users/{readerUserId}", ApiScopes.DatabasesWrite);

        bound.Should().Be(HttpStatusCode.Conflict, boundRaw);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        StoredUser(shopUserId).Should().NotBeNull();
        StoredUser(readerUserId).Should().NotBeNull();
        StoredUser(strangerUserId).Should().NotBeNull();
    }

    // ── Bindings ──

    [Theory]
    [InlineData("Worker ES")]
    [InlineData("worker_es")]
    [InlineData("-worker")]
    public async Task AddElasticsearchBinding_RefusesASecretNameKubernetesWouldNotTake(string secretName)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings", ApiScopes.DatabasesWrite,
            BindingBody(secretName: secretName));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        BindingsOf(shopWorkerDeploymentId).Should().Be(0);
    }

    [Fact]
    public async Task AddElasticsearchBinding_NeedsTheTenantsDeploymentClusterAndAUserOnThatCluster()
    {
        string url = $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings";

        (HttpStatusCode theirDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/elasticsearch-bindings", ApiScopes.DatabasesWrite, BindingBody());
        (HttpStatusCode theirCluster, _, _) = await CallAsync(
            "POST", url, ApiScopes.DatabasesWrite, BindingBody(elasticsearchClusterId: strangerSearchId, userId: strangerUserId));
        (HttpStatusCode userElsewhere, _, _) = await CallAsync(
            "POST", url, ApiScopes.DatabasesWrite, BindingBody(userId: archiverUserId));

        theirDeployment.Should().Be(HttpStatusCode.NotFound);
        theirCluster.Should().Be(HttpStatusCode.NotFound);
        userElsewhere.Should().Be(HttpStatusCode.NotFound);
        BindingsOf(shopWorkerDeploymentId).Should().Be(0);
        BindingsOf(strangerDeploymentId).Should().Be(1);
    }

    [Fact]
    public async Task AddElasticsearchBinding_RefusesASecretAnotherBindingOfTheDeploymentWrites()
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopDeploymentId}/elasticsearch-bindings", ApiScopes.DatabasesWrite,
            BindingBody(secretName: "shop-es"));

        status.Should().Be(HttpStatusCode.Conflict, raw);
        BindingsOf(shopDeploymentId).Should().Be(1);
    }

    [Fact]
    public async Task AddElasticsearchBinding_ReachesTheService_AndLeavesNothing()
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings", ApiScopes.DatabasesWrite, BindingBody());

        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        BindingsOf(shopWorkerDeploymentId).Should().Be(0);
    }

    [Fact]
    public async Task RemoveElasticsearchBinding_OnlyThroughItsDeployment_AndKeepsItWhileTheAppStillHoldsThePassword()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings/{shopBindingId}", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{strangerDeploymentId}/elasticsearch-bindings/{strangerBindingId}", ApiScopes.DatabasesWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopDeploymentId}/elasticsearch-bindings/{shopBindingId}", ApiScopes.DatabasesWrite);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kept");
        StoredBinding(shopBindingId).Should().NotBeNull();
        StoredBinding(strangerBindingId).Should().NotBeNull();
    }

    [Fact]
    public async Task SyncElasticsearchBinding_OnlyThroughItsDeployment_ThenReachesTheService()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/elasticsearch-bindings/{shopBindingId}/sync", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/elasticsearch-bindings/{strangerBindingId}/sync", ApiScopes.DatabasesWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopDeploymentId}/elasticsearch-bindings/{shopBindingId}/sync", ApiScopes.DatabasesWrite);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
    }
}
