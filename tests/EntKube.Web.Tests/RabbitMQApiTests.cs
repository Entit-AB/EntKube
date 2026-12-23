using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's RabbitMQ brokers through the API, so an agent can do what an operator does on the
/// Messaging tab: create and delete a broker, bind it to an app's deployment, sync and unbind it,
/// without ever being handed a password.
///
/// <para>The story: one tenant runs production on a cluster with the RabbitMQ Cluster Operator, and a
/// lab cluster without it. Production holds "events", a broker EntKube made, with the app "shop" bound
/// to its vhost /shop; "adopted", a broker from a Helm chart that EntKube only adopted, with the shop's
/// worker bound to it; and "spare", another adopted broker nobody is bound to. A second tenant has a
/// cluster, a broker and a deployment of its own, which every route here must treat as though they
/// do not exist.</para>
///
/// <para>None of the Kubernetes clusters has a kubeconfig. So whatever reaches a live cluster ends with
/// EntKube saying it has no way in. That is how the tests know the request got all the way through
/// the API's own checks and into the service.</para>
///
/// <para>The page's levels: reading is <c>messaging:read</c> (Messaging: View); binding, unbinding and
/// syncing an app are <c>messaging:write</c> (Edit); creating and deleting a broker is
/// <c>messaging:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class RabbitMQApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid productionClusterId = Guid.NewGuid();
    private readonly Guid labClusterId = Guid.NewGuid();
    private readonly Guid eventsId = Guid.NewGuid();
    private readonly Guid adoptedId = Guid.NewGuid();
    private readonly Guid spareId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid shopDeploymentId = Guid.NewGuid();
    private readonly Guid shopWorkerDeploymentId = Guid.NewGuid();
    private readonly Guid shopBindingId = Guid.NewGuid();
    private readonly Guid workerBindingId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerBrokerId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerDeploymentId = Guid.NewGuid();
    private readonly Guid strangerBindingId = Guid.NewGuid();

    private const string AdminPassword = "admin-password-never-shown";
    private const string AppPassword = "app-password-never-shown";

    public RabbitMQApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private SecretsDbContext SecretsDb() =>
        fixture.Services.GetRequiredService<IDbContextFactory<SecretsDbContext>>().CreateDbContext();

    private string Events => $"events-{suffix}";

    private string Adopted => $"adopted-{suffix}";

    private string Spare => $"spare-{suffix}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"mqstranger-{suffix}", Slug = $"mqstranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"mqprod-{suffix}" },
            new Environment { Id = labId, TenantId = fixture.TokenTenantId, Name = $"mqlab-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"mqtheirs-{suffix}" });
        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"mq-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"mq-scust-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Name = $"mq-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = labClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = labId,
                Name = $"mq-lab-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"mq-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.Apps.AddRange(
            new App { Id = shopId, CustomerId = customerId, Name = $"mqshop-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"mqtheirs-{suffix}" });
        db.SaveChanges();

        // Production runs the Cluster Operator; the lab does not. The stranger's cluster does too.
        db.ClusterComponents.AddRange(
            new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = productionClusterId, Name = "rabbitmq-cluster-operator",
                ReleaseName = "rabbitmq-cluster-operator", HelmChartName = "rabbitmq-cluster-operator",
                ComponentType = "HelmChart", Status = ComponentStatus.Installed, Namespace = "rabbitmq-system",
            },
            new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = strangerClusterId, Name = "rabbitmq-cluster-operator",
                ReleaseName = "rabbitmq-cluster-operator", HelmChartName = "rabbitmq-cluster-operator",
                ComponentType = "HelmChart", Status = ComponentStatus.Installed, Namespace = "rabbitmq-system",
            });
        db.RabbitMQClusters.AddRange(
            new RabbitMQCluster
            {
                Id = eventsId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Events, Namespace = "messaging", RabbitMQVersion = "3.13", Replicas = 3, StorageSize = "10Gi",
                StorageClass = "fast", Status = RabbitMQClusterStatus.Running,
            },
            new RabbitMQCluster
            {
                Id = adoptedId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Adopted, Namespace = "messaging", RabbitMQVersion = "3.13.7", Replicas = 1, StorageSize = "20Gi",
                Status = RabbitMQClusterStatus.Running, IsOperatorManaged = false, StatefulSetName = Adopted,
            },
            new RabbitMQCluster
            {
                Id = spareId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Spare, Namespace = "messaging", RabbitMQVersion = "3.13.7", Replicas = 1, StorageSize = "20Gi",
                Status = RabbitMQClusterStatus.Running, IsOperatorManaged = false, StatefulSetName = Spare,
            },
            new RabbitMQCluster
            {
                Id = strangerBrokerId, TenantId = strangerTenantId, KubernetesClusterId = strangerClusterId,
                Name = $"theirs-{suffix}", Namespace = "messaging", RabbitMQVersion = "3.13", StorageSize = "10Gi",
                Status = RabbitMQClusterStatus.Running,
            });
        db.AppDeployments.AddRange(
            new AppDeployment
            {
                Id = shopDeploymentId, AppId = shopId, Name = $"mqshop-web-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shop-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = shopWorkerDeploymentId, AppId = shopId, Name = $"mqshop-worker-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shopw-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = strangerDeploymentId, AppId = strangerAppId, Name = $"mqtheirs-web-{suffix}",
                EnvironmentId = strangerEnvironmentId, ClusterId = strangerClusterId,
                Namespace = $"theirs-{suffix}", Type = DeploymentType.Yaml,
            });
        db.SaveChanges();

        db.MessagingBindings.AddRange(
            new MessagingBinding
            {
                Id = shopBindingId, TenantId = fixture.TokenTenantId, RabbitMQClusterId = eventsId,
                AppDeploymentId = shopDeploymentId, Vhost = "/shop", QueueName = "orders",
                KubernetesSecretName = "shop-amqp", LastSyncedAt = DateTime.UtcNow.AddDays(-1),
            },
            new MessagingBinding
            {
                Id = workerBindingId, TenantId = fixture.TokenTenantId, RabbitMQClusterId = adoptedId,
                AppDeploymentId = shopWorkerDeploymentId, Vhost = "/", ExchangeName = "jobs",
                KubernetesSecretName = "worker-amqp",
            },
            new MessagingBinding
            {
                Id = strangerBindingId, TenantId = strangerTenantId, RabbitMQClusterId = strangerBrokerId,
                AppDeploymentId = strangerDeploymentId, Vhost = "/", KubernetesSecretName = "theirs-amqp",
            });
        db.SaveChanges();

        // The admin password and the shop's own password are in the vault, so a route that let
        // either out would be caught.
        using IServiceScope scope = fixture.Services.CreateScope();
        VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();
        vault.InitializeVaultAsync(fixture.TokenTenantId).GetAwaiter().GetResult();
        vault.SetRabbitMQClusterSecretAsync(fixture.TokenTenantId, eventsId, "RABBITMQ_PASSWORD", AdminPassword).GetAwaiter().GetResult();
        vault.SetRabbitMQClusterSecretAsync(fixture.TokenTenantId, eventsId,
            RabbitMQService.BindingPasswordVaultKey(shopBindingId), AppPassword).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Guid[] kubernetes = [productionClusterId, labClusterId, strangerClusterId];

        using (SecretsDbContext secrets = SecretsDb())
        {
            using ApplicationDbContext read = Db();
            List<Guid> brokers = [.. read.RabbitMQClusters.Where(c => kubernetes.Contains(c.KubernetesClusterId)).Select(c => c.Id)];
            List<Guid> ids = [.. secrets.VaultSecrets
                .Where(s => s.RabbitMQClusterId != null && brokers.Contains(s.RabbitMQClusterId.Value))
                .Select(s => s.Id)];
            secrets.VaultSecretVersions.RemoveRange(secrets.VaultSecretVersions.Where(v => ids.Contains(v.SecretId)));
            secrets.SaveChanges();
            secrets.VaultSecrets.RemoveRange(secrets.VaultSecrets.Where(s => ids.Contains(s.Id)));
            secrets.SaveChanges();
        }

        using ApplicationDbContext db = Db();
        Guid[] deployments = [shopDeploymentId, shopWorkerDeploymentId, strangerDeploymentId];

        db.MessagingBindings.RemoveRange(db.MessagingBindings.Where(b => deployments.Contains(b.AppDeploymentId)));
        db.SaveChanges();
        db.RabbitMQClusters.RemoveRange(db.RabbitMQClusters.Where(c => kubernetes.Contains(c.KubernetesClusterId)));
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

    private RabbitMQCluster? Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.RabbitMQClusters.AsNoTracking().SingleOrDefault(c => c.Id == id);
    }

    private MessagingBinding? StoredBinding(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.MessagingBindings.AsNoTracking().SingleOrDefault(b => b.Id == id);
    }

    private int BindingsOf(Guid deploymentId)
    {
        using ApplicationDbContext db = Db();
        return db.MessagingBindings.Count(b => b.AppDeploymentId == deploymentId);
    }

    private int BrokersNamed(string name)
    {
        using ApplicationDbContext db = Db();
        return db.RabbitMQClusters.Count(c => c.Name == name);
    }

    private string CreateBody(
        string? name = null, Guid? kubernetesClusterId = null, string ns = "messaging", int? replicas = null,
        string? rabbitMQVersion = null, string? storageSize = null, string? storageClass = null) =>
        JsonSerializer.Serialize(new
        {
            kubernetesClusterId = kubernetesClusterId ?? productionClusterId,
            name = name ?? $"fresh-{suffix}",
            @namespace = ns,
            replicas,
            rabbitMQVersion,
            storageSize,
            storageClass,
        });

    // ── Reading ──

    /// <summary>
    /// The brokers as EntKube records them: where each runs, its size and version, whether EntKube
    /// made it or only adopted it, and how many apps are bound to it. Never its admin password.
    /// </summary>
    [Fact]
    public async Task ListRabbitMQClusters_ShowsTheTenantsBrokers_AndNoStrangers_AndNeverAPassword()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/rabbitmq-clusters", ApiScopes.MessagingRead);
        (HttpStatusCode inLab, JsonElement lab, _) =
            await CallAsync("GET", $"/api/v1/rabbitmq-clusters?environmentId={labId}", ApiScopes.MessagingRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement clusters = body.GetProperty("clusters");
        clusters.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain([eventsId, adoptedId, spareId])
            .And.NotContain(strangerBrokerId);

        JsonElement events = Named(clusters, Events);
        events.GetProperty("kubernetesClusterId").GetGuid().Should().Be(productionClusterId);
        events.GetProperty("environmentId").GetGuid().Should().Be(productionId);
        events.GetProperty("replicas").GetInt32().Should().Be(3);
        events.GetProperty("rabbitMQVersion").GetString().Should().Be("3.13");
        events.GetProperty("storageClass").GetString().Should().Be("fast");
        events.GetProperty("managedByEntKube").GetBoolean().Should().BeTrue();
        events.GetProperty("bindingCount").GetInt32().Should().Be(1);
        events.GetProperty("status").GetString().Should().Be("Running");
        Named(clusters, Adopted).GetProperty("managedByEntKube").GetBoolean().Should().BeFalse();
        raw.Should().NotContain(AdminPassword).And.NotContain(AppPassword);

        inLab.Should().Be(HttpStatusCode.OK);
        lab.GetProperty("clusters").EnumerateArray().Should().BeEmpty("no broker runs in the lab");
    }

    /// <summary>
    /// One broker: where applications reach it, which apps are bound and as which user, and its live
    /// state. When the cluster cannot be read the stored half still answers, and says why.
    /// </summary>
    [Fact]
    public async Task GetRabbitMQCluster_ListsItsBindings_AndSaysWhyTheLiveStateIsMissing_AndNeverAPassword()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/rabbitmq-clusters/{eventsId}", ApiScopes.MessagingRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/rabbitmq-clusters/{strangerBrokerId}", ApiScopes.MessagingRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("cluster").GetProperty("name").GetString().Should().Be(Events);
        body.GetProperty("host").GetString().Should().Be($"{Events}-svc.messaging.svc.cluster.local");
        body.GetProperty("port").GetInt32().Should().Be(5672);

        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("deploymentId").GetGuid().Should().Be(shopDeploymentId);
        binding.GetProperty("vhost").GetString().Should().Be("/shop");
        binding.GetProperty("queue").GetString().Should().Be("orders");
        binding.GetProperty("secretName").GetString().Should().Be("shop-amqp");
        binding.GetProperty("username").GetString().Should().Be($"mb-{shopBindingId:N}");

        body.GetProperty("live").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("liveError").GetString().Should().Contain("kubeconfig");
        raw.Should().NotContain(AdminPassword).And.NotContain(AppPassword);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListRabbitMQBindings_ShowsWhatTheDeploymentIsBoundTo_AndNotAStrangersDeployment()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/deployments/{strangerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("rabbitMQClusterId").GetGuid().Should().Be(eventsId);
        binding.GetProperty("rabbitMQClusterName").GetString().Should().Be(Events);
        binding.GetProperty("exchange").ValueKind.Should().Be(JsonValueKind.Null);
        raw.Should().NotContain(AppPassword);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The deployment being the tenant's is not enough: a row that joins it to another tenant's broker
    /// names a broker and a Secret this tenant has no claim to, so the list leaves it out.
    /// </summary>
    [Fact]
    public async Task ListRabbitMQBindings_LeavesOutARowThatJoinsTheDeploymentToAStrangersBroker()
    {
        using (ApplicationDbContext db = Db())
        {
            db.MessagingBindings.Add(new MessagingBinding
            {
                Id = Guid.NewGuid(), TenantId = strangerTenantId, RabbitMQClusterId = strangerBrokerId,
                AppDeploymentId = shopWorkerDeploymentId, Vhost = "/", KubernetesSecretName = "stray-amqp",
            });
            db.SaveChanges();
        }

        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("id").GetGuid())
            .Should().Equal([workerBindingId]);
        raw.Should().NotContain("stray-amqp");
    }

    /// <summary>
    /// A row stored under this tenant, on its own deployment, that names another tenant's broker. The
    /// tenant has no claim to that broker or to what its row holds, so it is neither listed nor reached:
    /// unbinding it would take a user off a stranger's broker, and syncing it would make one there.
    /// </summary>
    [Fact]
    public async Task ARowOfTheTenantsOwnThatNamesAStrangersBroker_IsNeitherListedNorReached()
    {
        Guid strayId = Guid.NewGuid();

        using (ApplicationDbContext db = Db())
        {
            db.MessagingBindings.Add(new MessagingBinding
            {
                Id = strayId, TenantId = fixture.TokenTenantId, RabbitMQClusterId = strangerBrokerId,
                AppDeploymentId = shopWorkerDeploymentId, Vhost = "/", KubernetesSecretName = "stray-amqp",
            });
            db.SaveChanges();
        }

        (HttpStatusCode listed, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingRead);
        (HttpStatusCode removed, _, string removedRaw) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings/{strayId}", ApiScopes.MessagingWrite);
        (HttpStatusCode synced, _, string syncedRaw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings/{strayId}/sync", ApiScopes.MessagingWrite);

        listed.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("id").GetGuid())
            .Should().Equal([workerBindingId]);
        raw.Should().NotContain("stray-amqp");
        removed.Should().Be(HttpStatusCode.NotFound, removedRaw);
        synced.Should().Be(HttpStatusCode.NotFound, syncedRaw);
        StoredBinding(strayId).Should().NotBeNull();
    }

    // ── Creating and deleting a broker ──

    /// <summary>
    /// What the form would not send, and what would leave its line of the manifest it is written into:
    /// the name becomes StatefulSets and Services, the version an image tag, the size and class a volume's.
    /// </summary>
    [Theory]
    [InlineData("name", "Events_Q")]
    [InlineData("name", "1events")]
    [InlineData("name", "a-broker-name-far-too-long-for-its-statefulset-x")]
    [InlineData("namespace", "Mess Aging")]
    [InlineData("replicas", "0")]
    [InlineData("replicas", "10")]
    [InlineData("rabbitMQVersion", "2.8")]
    [InlineData("rabbitMQVersion", "latest")]
    [InlineData("rabbitMQVersion", "3.13\n  override: {}")]
    [InlineData("storageSize", "ten gigabytes")]
    [InlineData("storageClass", "fast\n    storage: 1Ti")]
    public async Task CreateRabbitMQCluster_RefusesWhatThePageWouldNotOffer(string field, string value)
    {
        string body = field switch
        {
            "name" => CreateBody(name: value),
            "namespace" => CreateBody(ns: value),
            "replicas" => CreateBody(replicas: int.Parse(value)),
            "rabbitMQVersion" => CreateBody(rabbitMQVersion: value),
            "storageSize" => CreateBody(storageSize: value),
            _ => CreateBody(storageClass: value),
        };

        (HttpStatusCode status, _, string raw) =
            await CallAsync("POST", "/api/v1/rabbitmq-clusters", ApiScopes.MessagingManage, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(field);
        BrokersNamed(value).Should().Be(0);
        BrokersNamed($"fresh-{suffix}").Should().Be(0);
    }

    /// <summary>
    /// Where it is to run must be the tenant's, run the Cluster Operator, and not already hold a broker
    /// of that name there. A request past all that reaches the service, which says it has no way in,
    /// and leaves nothing behind.
    /// </summary>
    [Fact]
    public async Task CreateRabbitMQCluster_NeedsTheTenantsClusterAndTheOperator_AndAFreeName_ThenReachesTheService()
    {
        (HttpStatusCode theirs, _, _) = await CallAsync("POST", "/api/v1/rabbitmq-clusters", ApiScopes.MessagingManage,
            CreateBody(kubernetesClusterId: strangerClusterId));
        (HttpStatusCode lab, _, string labRaw) = await CallAsync("POST", "/api/v1/rabbitmq-clusters", ApiScopes.MessagingManage,
            CreateBody(kubernetesClusterId: labClusterId));
        (HttpStatusCode taken, _, string takenRaw) = await CallAsync("POST", "/api/v1/rabbitmq-clusters", ApiScopes.MessagingManage,
            CreateBody(name: Events));
        (HttpStatusCode reached, _, string reachedRaw) = await CallAsync("POST", "/api/v1/rabbitmq-clusters", ApiScopes.MessagingManage,
            CreateBody());

        theirs.Should().Be(HttpStatusCode.NotFound);
        lab.Should().Be(HttpStatusCode.Conflict, labRaw);
        labRaw.Should().Contain("rabbitmq-cluster-operator");
        taken.Should().Be(HttpStatusCode.Conflict, takenRaw);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, reachedRaw);
        reachedRaw.Should().Contain("kubeconfig");
        BrokersNamed($"fresh-{suffix}").Should().Be(0, "a broker EntKube could not reach is not recorded");
    }

    /// <summary>
    /// Deleting a broker EntKube made needs a way into the cluster: without one it is refused before
    /// anything changes, and the broker is not marked Failed for a delete that never started.
    /// </summary>
    [Fact]
    public async Task DeleteRabbitMQCluster_RefusesWithoutAWayIn_AndChangesNothing_AndNotAStrangers()
    {
        (HttpStatusCode status, _, string raw) =
            await CallAsync("DELETE", $"/api/v1/rabbitmq-clusters/{eventsId}", ApiScopes.MessagingManage);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("DELETE", $"/api/v1/rabbitmq-clusters/{strangerBrokerId}", ApiScopes.MessagingManage);

        status.Should().Be(HttpStatusCode.Conflict, raw);
        raw.Should().Contain("kubeconfig");
        Stored(eventsId)!.Status.Should().Be(RabbitMQClusterStatus.Running);
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerBrokerId).Should().NotBeNull();
    }

    /// <summary>
    /// An adopted broker is only forgotten, and keeps running. With apps still bound that is refused:
    /// forgetting it would drop their bindings and passwords from EntKube while their users stayed on
    /// the broker. Nobody bound, it is forgotten, and the answer says the broker was not deleted.
    /// </summary>
    [Fact]
    public async Task DeleteRabbitMQCluster_ForgetsAnAdoptedBroker_OnlyWhenNoAppIsBoundToIt()
    {
        (HttpStatusCode bound, _, string boundRaw) =
            await CallAsync("DELETE", $"/api/v1/rabbitmq-clusters/{adoptedId}", ApiScopes.MessagingManage);
        (HttpStatusCode free, JsonElement body, string freeRaw) =
            await CallAsync("DELETE", $"/api/v1/rabbitmq-clusters/{spareId}", ApiScopes.MessagingManage);

        bound.Should().Be(HttpStatusCode.Conflict, boundRaw);
        boundRaw.Should().Contain("bound");
        Stored(adoptedId).Should().NotBeNull();
        StoredBinding(workerBindingId).Should().NotBeNull();

        free.Should().Be(HttpStatusCode.OK, freeRaw);
        body.GetProperty("brokerDeleted").GetBoolean().Should().BeFalse();
        Stored(spareId).Should().BeNull();
    }

    // ── Bindings ──

    private string BindingBody(
        Guid? rabbitMQClusterId = null, string secretName = "worker-events", string? vhost = null,
        string? queue = null, string? exchange = null)
        => JsonSerializer.Serialize(new { rabbitMQClusterId = rabbitMQClusterId ?? eventsId, vhost, queue, exchange, secretName });

    /// <summary>
    /// A binding names a Secret Kubernetes takes, a vhost that stays on its line of the Permission it is
    /// written into, and a queue and exchange AMQP could name.
    /// </summary>
    [Theory]
    [InlineData("secretName", "Worker Events")]
    [InlineData("vhost", "shop\n  user: admin")]
    [InlineData("vhost", "shop: all")]
    [InlineData("queue", "orders\u0007")]
    [InlineData("exchange", "long")]
    public async Task AddRabbitMQBinding_RefusesWhatThePageWouldNotSend(string field, string value)
    {
        string body = field switch
        {
            "secretName" => BindingBody(secretName: value),
            "vhost" => BindingBody(vhost: value),
            "queue" => BindingBody(queue: value),
            _ => BindingBody(exchange: new string('x', 256)),
        };

        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingWrite, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(field);
        BindingsOf(shopWorkerDeploymentId).Should().Be(1, "only the worker's existing binding");
    }

    /// <summary>
    /// Two bindings of one deployment writing one Secret would overwrite each other's RABBITMQ_* keys,
    /// and unbinding one would take the other's away.
    /// </summary>
    [Fact]
    public async Task AddRabbitMQBinding_RefusesASecretAnotherBindingOfTheDeploymentWrites()
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingWrite,
            BindingBody(secretName: "worker-amqp"));

        status.Should().Be(HttpStatusCode.Conflict, raw);
        raw.Should().Contain("worker-amqp");
        BindingsOf(shopWorkerDeploymentId).Should().Be(1);
    }

    [Fact]
    public async Task AddRabbitMQBinding_ReachesTheService_AndLeavesNothing_AndNeitherAStrangersBrokerNorDeployment()
    {
        (HttpStatusCode theirBroker, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingWrite,
            BindingBody(rabbitMQClusterId: strangerBrokerId));
        (HttpStatusCode theirDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingWrite, BindingBody());
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings", ApiScopes.MessagingWrite,
            BindingBody(vhost: "/shop", queue: "orders"));

        theirBroker.Should().Be(HttpStatusCode.NotFound);
        theirDeployment.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        BindingsOf(shopWorkerDeploymentId).Should().Be(1, "a binding whose first sync fails is not kept");
        BindingsOf(strangerDeploymentId).Should().Be(1, "the stranger's own binding is untouched");
    }

    /// <summary>
    /// A binding is reached through its own deployment, and unbinding takes the app's user off the
    /// broker first: without a way in, the binding and its password are kept.
    /// </summary>
    [Fact]
    public async Task RemoveRabbitMQBinding_OnlyThroughItsDeployment_AndKeepsItWhenTheUserCannotBeRemoved()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings/{shopBindingId}", ApiScopes.MessagingWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{strangerDeploymentId}/rabbitmq-bindings/{strangerBindingId}", ApiScopes.MessagingWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopDeploymentId}/rabbitmq-bindings/{shopBindingId}", ApiScopes.MessagingWrite);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kept").And.NotContain(AppPassword);
        StoredBinding(shopBindingId).Should().NotBeNull();
        StoredBinding(strangerBindingId).Should().NotBeNull();
    }

    [Fact]
    public async Task SyncRabbitMQBinding_OnlyThroughItsDeployment_ThenReachesTheService()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerDeploymentId}/rabbitmq-bindings/{shopBindingId}/sync", ApiScopes.MessagingWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/rabbitmq-bindings/{strangerBindingId}/sync", ApiScopes.MessagingWrite);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopDeploymentId}/rabbitmq-bindings/{shopBindingId}/sync", ApiScopes.MessagingWrite);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig").And.NotContain(AppPassword).And.NotContain(AdminPassword);
    }
}
