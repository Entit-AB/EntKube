using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Binding an app to an Elasticsearch cluster asks everything it needs before it records anything.
///
/// <para>The binding used to be saved first, with only its user checked, and synced after. A
/// deployment of another tenant's was bound without a question — the row named an app this tenant
/// has no claim to — and when either Kubernetes cluster could not be reached, the binding stayed
/// behind having never written anything into the app.</para>
/// </summary>
public class ElasticsearchBindChecksFirstTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ElasticsearchService sut;

    /// <summary>Every Secret key write into an app's namespace, as "namespace/secret".</summary>
    private readonly List<string> written = [];

    public ElasticsearchBindChecksFirstTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8s.Setup(x => x.GetSecretValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("the-password");
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string name, string ns, IReadOnlyDictionary<string, string?> _,
                       IReadOnlyDictionary<string, string>? _, string _, string? _, CancellationToken _) => written.Add($"{ns}/{name}"))
            .ReturnsAsync("patched");

        sut = new ElasticsearchService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            vault,
            new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
            TestServices.NewGate(),
            NullLogger<ElasticsearchService>.Instance);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed record Seeded(Guid TenantId, Guid ClusterId, Guid UserId, Guid DeploymentId);

    /// <summary>
    /// A tenant with an Elasticsearch cluster and a user on it, and an app deployed on a Kubernetes
    /// cluster of its own. EntKube has a way into each Kubernetes cluster only when it says so.
    /// </summary>
    private async Task<Seeded> SeedAsync(string label, bool searchReachable = true, bool appsReachable = true)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), searchK8s = Guid.NewGuid(), appsK8s = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = searchK8s, TenantId = tenantId, EnvironmentId = envId, Name = $"{label}-search", ApiServerUrl = $"https://search.{label}.example",
        });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = appsK8s, TenantId = tenantId, EnvironmentId = envId, Name = $"{label}-apps", ApiServerUrl = $"https://apps.{label}.example",
        });

        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = $"{label} customer" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        Data.App app = new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Name = label };
        db.Apps.Add(app);
        await db.SaveChangesAsync();

        AppDeployment deployment = new()
        {
            Id = Guid.NewGuid(), AppId = app.Id, ClusterId = appsK8s, EnvironmentId = envId, Name = "web", Namespace = label,
        };
        ElasticsearchCluster cluster = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = searchK8s,
            Name = "search", Namespace = "search", Status = ElasticsearchClusterStatus.Running,
        };
        db.AppDeployments.Add(deployment);
        db.ElasticsearchClusters.Add(cluster);
        await db.SaveChangesAsync();

        ElasticsearchUser user = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = cluster.Id, Username = label, IndexPattern = $"{label}-*",
        };
        db.ElasticsearchUsers.Add(user);
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);

        if (searchReachable)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, searchK8s, TestKubeconfig.Valid);
        }

        if (appsReachable)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, appsK8s, TestKubeconfig.Valid);
        }

        return new Seeded(tenantId, cluster.Id, user.Id, deployment.Id);
    }

    private async Task<int> BindingsAsync()
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.ElasticsearchBindings.CountAsync();
    }

    [Fact]
    public async Task Another_tenants_deployment_records_nothing_and_writes_nothing()
    {
        Seeded ours = await SeedAsync("shop");
        Seeded theirs = await SeedAsync("theirs");

        Func<Task> bind = () => sut.CreateBindingAsync(ours.TenantId, ours.ClusterId, theirs.DeploymentId, ours.UserId, "elasticsearch");

        await bind.Should().ThrowAsync<InvalidOperationException>();

        (await BindingsAsync()).Should().Be(0);
        written.Should().BeEmpty();
    }

    /// <summary>
    /// A user row of this tenant's that names another tenant's Elasticsearch cluster gives no claim
    /// to that cluster, nor to the password in its namespace.
    /// </summary>
    [Fact]
    public async Task Another_tenants_Elasticsearch_records_nothing_and_writes_nothing()
    {
        Seeded ours = await SeedAsync("shop");
        Seeded theirs = await SeedAsync("theirs");

        Guid strayUser = Guid.NewGuid();
        db.ElasticsearchUsers.Add(new ElasticsearchUser
        {
            Id = strayUser, TenantId = ours.TenantId, ElasticsearchClusterId = theirs.ClusterId, Username = "stray", IndexPattern = "*",
        });
        await db.SaveChangesAsync();

        Func<Task> bind = () => sut.CreateBindingAsync(ours.TenantId, theirs.ClusterId, ours.DeploymentId, strayUser, "elasticsearch");

        await bind.Should().ThrowAsync<InvalidOperationException>();

        (await BindingsAsync()).Should().Be(0);
        written.Should().BeEmpty();
        k8s.Verify(x => x.GetSecretValueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Either_cluster_with_no_kubeconfig_records_nothing(bool searchReachable, bool appsReachable)
    {
        Seeded ours = await SeedAsync("shop", searchReachable, appsReachable);

        Func<Task> bind = () => sut.CreateBindingAsync(ours.TenantId, ours.ClusterId, ours.DeploymentId, ours.UserId, "elasticsearch");

        (await bind.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("kubeconfig");

        (await BindingsAsync()).Should().Be(0);
        written.Should().BeEmpty();
    }

    [Fact]
    public async Task A_binding_that_can_reach_both_clusters_is_recorded_and_written()
    {
        Seeded ours = await SeedAsync("shop");

        ElasticsearchBinding made = await sut.CreateBindingAsync(ours.TenantId, ours.ClusterId, ours.DeploymentId, ours.UserId, "elasticsearch");

        (await BindingsAsync()).Should().Be(1);
        written.Should().Equal(["shop/elasticsearch"]);
        made.KubernetesSecretName.Should().Be("elasticsearch");
    }
}
