using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Unbinding an app from Elasticsearch takes its credentials out of the app, or keeps the binding.
///
/// <para>A binding hands the app the endpoint and the password of a user that outlives it: the user
/// is the cluster's, and other apps may connect as it too. So the binding's own undoing is the keys
/// it wrote into the app's Secret. Their removal was best effort, and the binding went whatever
/// happened: an app on a cluster EntKube could not reach, or whose Secret would not take the change,
/// was shown unbound while it still held a working password.</para>
/// </summary>
public class ElasticsearchUnbindTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ElasticsearchService sut;

    /// <summary>Every patch of the app's Secret, as the keys it set (a removed key is null).</summary>
    private readonly List<IReadOnlyDictionary<string, string?>> patched = [];

    public ElasticsearchUnbindTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        // The app's Secret, with the keys this binding wrote recorded on it as the search writer's.
        k8s.Setup(x => x.GetResourceJsonAsync("secret", "elasticsearch", "orders", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HelmExecutionResult
            {
                Success = true,
                Output = """
                    {"metadata":{"annotations":{"entkube.io/keys.search":"ELASTICSEARCH_URL,ELASTICSEARCH_USERNAME,ELASTICSEARCH_PASSWORD"}}}
                    """,
            });
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, IReadOnlyDictionary<string, string?> keys,
                       IReadOnlyDictionary<string, string>? _, string _, string? _, CancellationToken _) => patched.Add(keys))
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

    /// <summary>
    /// A tenant with an Elasticsearch cluster and a user on it, and the app "orders" bound to it
    /// from a Kubernetes cluster of its own, which EntKube can reach only when <paramref name="appsReachable"/>.
    /// </summary>
    private async Task<(Guid TenantId, Guid BindingId)> SeedAsync(bool appsReachable = true)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), searchK8s = Guid.NewGuid(), appsK8s = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "shop", Slug = $"shop-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = searchK8s, TenantId = tenantId, EnvironmentId = envId, Name = "search", ApiServerUrl = "https://search.example",
        });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = appsK8s, TenantId = tenantId, EnvironmentId = envId, Name = "apps", ApiServerUrl = "https://apps.example",
        });

        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Acme" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        Data.App app = new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Name = "orders" };
        db.Apps.Add(app);
        await db.SaveChangesAsync();

        AppDeployment deployment = new()
        {
            Id = Guid.NewGuid(), AppId = app.Id, ClusterId = appsK8s, EnvironmentId = envId, Name = "web", Namespace = "orders",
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
            Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = cluster.Id, Username = "orders", IndexPattern = "orders-*",
        };
        db.ElasticsearchUsers.Add(user);
        await db.SaveChangesAsync();

        ElasticsearchBinding binding = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = cluster.Id, AppDeploymentId = deployment.Id,
            ElasticsearchUserId = user.Id, KubernetesSecretName = "elasticsearch", LastSyncedAt = DateTime.UtcNow,
        };
        db.ElasticsearchBindings.Add(binding);
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, searchK8s, TestKubeconfig.Valid);

        if (appsReachable)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, appsK8s, TestKubeconfig.Valid);
        }

        return (tenantId, binding.Id);
    }

    private async Task<bool> StillBoundAsync(Guid bindingId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.ElasticsearchBindings.AnyAsync(b => b.Id == bindingId);
    }

    [Fact]
    public async Task An_app_on_a_cluster_EntKube_cannot_reach_stays_bound()
    {
        (Guid tenantId, Guid bindingId) = await SeedAsync(appsReachable: false);

        Func<Task> unbind = () => sut.DeleteBindingAsync(tenantId, bindingId);

        (await unbind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kept").And.Contain("kubeconfig");

        (await StillBoundAsync(bindingId)).Should().BeTrue();
    }

    [Fact]
    public async Task An_app_whose_Secret_will_not_take_the_change_stays_bound()
    {
        (Guid tenantId, Guid bindingId) = await SeedAsync();
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secrets \"elasticsearch\" is forbidden"));

        Func<Task> unbind = () => sut.DeleteBindingAsync(tenantId, bindingId);

        (await unbind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kept").And.Contain("forbidden");

        (await StillBoundAsync(bindingId)).Should().BeTrue();
    }

    [Fact]
    public async Task An_app_whose_keys_come_out_is_unbound()
    {
        (Guid tenantId, Guid bindingId) = await SeedAsync();

        await sut.DeleteBindingAsync(tenantId, bindingId);

        (await StillBoundAsync(bindingId)).Should().BeFalse();
        patched.Should().ContainSingle().Which["ELASTICSEARCH_PASSWORD"].Should().BeNull("the password is taken out of the app");
    }
}
