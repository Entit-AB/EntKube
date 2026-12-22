using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The RabbitMQ API's own decisions, on requests that get all the way to the cluster.
///
/// <para><see cref="RabbitMQApiTests"/> cannot see these: none of its Kubernetes clusters has a
/// kubeconfig, so every request that passes the API's checks ends there with "no way in". Here the
/// cluster has one, and Kubernetes is a mock that accepts what it is sent and keeps it to look at.</para>
///
/// <para>The story: the app "shop" has a deployment "web" on a cluster that runs the RabbitMQ Cluster
/// Operator, next to "mq", a broker adopted from a Helm chart — driven through rabbitmqctl, so the test
/// can watch every command it is sent.</para>
/// </summary>
public sealed class RabbitMQThroughTheApiTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new();

    /// <summary>Every manifest applied, in order.</summary>
    private readonly List<string> applied = [];

    /// <summary>Every rabbitmqctl command, up to its fourth word; add_user only up to its user, so a password is never kept.</summary>
    private readonly List<string> ctl = [];

    /// <summary>The keys written into the app's Secret by the last sync.</summary>
    private IReadOnlyDictionary<string, string?>? secretKeys;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid mqId = Guid.NewGuid();
    private readonly Guid deploymentId = Guid.NewGuid();

    public RabbitMQThroughTheApiTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        fleet.Setup(f => f.GetClustersAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        fleet.Setup(f => f.GetClusterAsync(tenantId, clusterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntKube.Contracts.Fleet.ClusterSummary(
                clusterId, tenantId, environmentId, "production", "production-k8s", "https://production.example",
                EntKube.Contracts.Fleet.ClusterProvisioningStatus.Registered));

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((manifest, _, _) => applied.Add(manifest))
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyDictionary<string, string?>, IReadOnlyDictionary<string, string>?, string, string?, CancellationToken>(
                (_, _, keys, _, _, _, _) => secretKeys = keys)
            .ReturnsAsync(string.Empty);
        k8s.Setup(x => x.RunCommandOnPodAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<bool>()))
            .Callback((string _, string _, IReadOnlyList<string> command, string _, ChangeIntent _,
                       IReadOnlyDictionary<string, string>? _, CancellationToken _, int _, bool _) =>
                ctl.Add(string.Join(' ', command.Take(command.Contains("add_user") ? 3 : 4))))
            .ReturnsAsync(string.Empty);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A create with nothing but where and what to call it takes the form's defaults: three replicas
    /// of RabbitMQ 3.13 in the rabbitmq namespace, ten gigabytes each. The answer is the record.
    /// </summary>
    [Fact]
    public async Task A_create_with_only_a_name_takes_the_forms_defaults()
    {
        await SeedAsync();

        RabbitMQChange<RabbitMQClusterView> created = await Api().CreateClusterAsync(tenantId,
            new NewRabbitMQCluster(clusterId, "events", null, null, null, null, null));

        created.Outcome.Should().Be(RabbitMQOutcome.Done, created.Refusal);
        created.Value!.Namespace.Should().Be("rabbitmq");
        created.Value.RabbitMQVersion.Should().Be("3.13");
        created.Value.Replicas.Should().Be(3);
        created.Value.StorageSize.Should().Be("10Gi");
        created.Value.ManagedByEntKube.Should().BeTrue();

        string broker = applied.Single(m => m.Contains("kind: RabbitmqCluster"));
        broker.Should().Contain("name: events").And.Contain("namespace: rabbitmq").And.Contain("replicas: 3")
            .And.Contain("image: rabbitmq:3.13-management").And.Contain("storage: 10Gi");
    }

    /// <summary>
    /// A binding sent with no vhost is on /, as on the page: its own user is made there with full
    /// rights, and the app's Secret is told the vhost, the user, and no queue or exchange.
    /// </summary>
    [Fact]
    public async Task A_binding_without_a_vhost_is_on_the_root_vhost_as_its_own_user()
    {
        await SeedAsync();

        RabbitMQChange<RabbitMQBindingView> added = await Api().AddBindingAsync(
            tenantId, deploymentId, new NewRabbitMQBinding(mqId, Vhost: null, Queue: null, Exchange: null, "shop-amqp"));

        added.Outcome.Should().Be(RabbitMQOutcome.Done, added.Refusal);
        RabbitMQBindingView binding = added.Value!;
        binding.Vhost.Should().Be("/");
        binding.Username.Should().Be($"mb-{binding.Id:N}");
        binding.SecretName.Should().Be("shop-amqp");

        ctl.Should().Contain($"rabbitmqctl add_user mb-{binding.Id:N}");
        ctl.Should().Contain("rabbitmqctl set_permissions --vhost /");

        secretKeys!["RABBITMQ_VHOST"].Should().Be("/");
        secretKeys["RABBITMQ_USERNAME"].Should().Be(binding.Username);
        secretKeys["RABBITMQ_QUEUE"].Should().BeNull("no queue was named, so none is left in the Secret");
        secretKeys["RABBITMQ_EXCHANGE"].Should().BeNull();
    }

    // ── Helpers ──

    private RabbitMQService Rabbit() => new(
        testDb.Factory, new ClusterClientFactory(testDb.Factory, k8s.Object), vault,
        new CatalogApi(testDb.Factory), new DeliveryApi(testDb.Factory), logger: null, gate: TestServices.NewGate());

    private RabbitMQOperationsApi Api() => new(
        testDb.Factory, Rabbit(), new ClusterClientFactory(testDb.Factory, k8s.Object), fleet.Object,
        new CatalogApi(testDb.Factory), new DeliveryApi(testDb.Factory));

    /// <summary>
    /// The tenant, its production cluster with a kubeconfig and the Cluster Operator, the adopted broker
    /// "mq", and shop's "web" deployment.
    /// </summary>
    private async Task SeedAsync()
    {
        Guid customerId = Guid.NewGuid(), appId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "production-k8s", ApiServerUrl = "https://production.example",
        });
        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Shop Ltd" });
        await db.SaveChangesAsync();

        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "shop" });
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = Guid.NewGuid(), ClusterId = clusterId, Name = "rabbitmq-cluster-operator",
            ReleaseName = "rabbitmq-cluster-operator", HelmChartName = "rabbitmq-cluster-operator",
            ComponentType = "HelmChart", Status = ComponentStatus.Installed, Namespace = "rabbitmq-system",
        });
        db.RabbitMQClusters.Add(new RabbitMQCluster
        {
            Id = mqId, TenantId = tenantId, KubernetesClusterId = clusterId, Name = "mq", Namespace = "messaging",
            RabbitMQVersion = "3.13.7", Replicas = 1, StorageSize = "20Gi", Status = RabbitMQClusterStatus.Running,
            IsOperatorManaged = false, StatefulSetName = "mq-rabbitmq",
        });
        await db.SaveChangesAsync();

        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = "web", EnvironmentId = environmentId,
            ClusterId = clusterId, Namespace = "shop", Type = DeploymentType.Yaml,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }
}
