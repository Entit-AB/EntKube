using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Unbinding an app from a bucket takes the bucket's credentials out of the app, or keeps the binding.
///
/// <para>A storage binding writes the link's access key and secret key into the app's Secret. Those
/// keys belong to the storage link, not to the app: a link can carry a whole MinIO tenant's keys or an
/// OpenStack project's, which open other customers' buckets too. Unbinding only turned the vault sync
/// flags off and deleted the row, so an "unbound" app went on holding working keys to the bucket.</para>
///
/// <para>Now the binding goes only once its keys are out of the app's Secret. When the app's cluster
/// cannot be reached, or the Secret will not take the change, the binding is kept as it was and the
/// reason comes back.</para>
/// </summary>
public class StorageUnbindTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly StorageService sut;

    /// <summary>Every patch of a Secret: which one, where, and the keys it set (a removed key is null).</summary>
    private readonly List<(string Name, string Namespace, IReadOnlyDictionary<string, string?> Keys)> patched = [];

    public StorageUnbindTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        // The app's Secret, with the keys a storage binding wrote recorded on it as the storage writer's.
        k8s.Setup(x => x.GetResourceJsonAsync("secret", "storage", "orders", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HelmExecutionResult
            {
                Success = true,
                Output = """
                    {"metadata":{"annotations":{"entkube.io/keys.storage":"STORAGE_ACCESS_KEY,STORAGE_BUCKET,STORAGE_ENDPOINT,STORAGE_REGION,STORAGE_SECRET_KEY"}}}
                    """,
            });
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string name, string ns, IReadOnlyDictionary<string, string?> keys,
                       IReadOnlyDictionary<string, string>? _, string _, string? _, CancellationToken _) => patched.Add((name, ns, keys)))
            .ReturnsAsync("patched");

        Mock<IHttpClientFactory> http = new();
        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(http.Object, agents);
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, testDb.Factory);
        OpenStackS3Service s3 = new(vault, httpFactory, keystone);
        StorageLinkClientFactory clients = new(vault, testDb.Factory, httpFactory, keystone);

        sut = new StorageService(
            testDb.Factory, vault, s3, keystone, relay, tunnel, agents, k8s.Object,
            new ClusterClientFactory(testDb.Factory, k8s.Object), new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory), clients);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed record Seeded(Guid TenantId, Guid EnvironmentId, Guid ClusterId, Guid DeploymentId, Guid LinkId, Guid BindingId);

    /// <summary>
    /// A tenant whose app "orders" runs in the namespace "orders" on a cluster EntKube can reach only
    /// when <paramref name="reachable"/>, bound to a bucket whose keys are in the vault. The binding
    /// writes into the Secret "storage".
    /// </summary>
    private async Task<Seeded> SeedAsync(bool reachable = true)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), clusterId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "shop", Slug = $"shop-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId, Name = "apps", ApiServerUrl = "https://apps.example",
        });

        Customer customer = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Acme" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        App app = new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Name = "orders" };
        db.Apps.Add(app);
        await db.SaveChangesAsync();

        AppDeployment deployment = new()
        {
            Id = Guid.NewGuid(), AppId = app.Id, ClusterId = clusterId, EnvironmentId = envId,
            Name = "web", Namespace = "orders", Type = DeploymentType.Manual,
        };
        db.AppDeployments.Add(deployment);
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);

        if (reachable)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        }

        Guid linkId = await SeedLinkAsync(tenantId, envId, "invoices");
        StorageBinding binding = await sut.BindStorageToDeploymentAsync(tenantId, linkId, deployment.Id, "storage");

        return new Seeded(tenantId, envId, clusterId, deployment.Id, linkId, binding.Id);
    }

    /// <summary>A bucket of the tenant's, with its access key and secret key in the vault.</summary>
    private async Task<Guid> SeedLinkAsync(Guid tenantId, Guid envId, string bucket)
    {
        Guid linkId = Guid.NewGuid();

        db.StorageLinks.Add(new StorageLink
        {
            Id = linkId, TenantId = tenantId, EnvironmentId = envId, Name = bucket, Provider = StorageProvider.MinIO,
            Endpoint = "http://minio.minio.svc.cluster.local:9000", BucketName = bucket,
        });
        await db.SaveChangesAsync();

        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "ACCESS_KEY", $"AK-{bucket}");
        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "SECRET_KEY", $"SK-{bucket}");

        return linkId;
    }

    private async Task<bool> StillBoundAsync(Guid bindingId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.Set<StorageBinding>().AnyAsync(b => b.Id == bindingId);
    }

    /// <summary>Whether the link's vault entries are still set to sync into the app's Secret.</summary>
    private async Task<bool> StillSyncingAsync(Seeded seeded)
    {
        List<VaultSecret> secrets = await vault.GetStorageLinkSecretsAsync(seeded.TenantId, seeded.LinkId);

        secrets.Should().HaveCount(2);

        return secrets.All(s => s.SyncToKubernetes && s.KubernetesSecretName == "storage" && s.KubernetesNamespace == "orders");
    }

    // ════════════════════════════════════════════════════════════════
    //  When the keys cannot come out, the binding stays as it was
    // ════════════════════════════════════════════════════════════════

    [Fact]
    public async Task An_app_on_a_cluster_EntKube_cannot_reach_stays_bound()
    {
        Seeded seeded = await SeedAsync(reachable: false);

        Func<Task> unbind = () => sut.UnbindStorageAsync(seeded.TenantId, seeded.BindingId);

        (await unbind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kept").And.Contain("kubeconfig").And.Contain("'storage'");

        (await StillBoundAsync(seeded.BindingId)).Should().BeTrue();
        (await StillSyncingAsync(seeded)).Should().BeTrue("a kept binding is left exactly as it was");
        patched.Should().BeEmpty();
    }

    [Fact]
    public async Task An_app_whose_Secret_will_not_take_the_change_stays_bound()
    {
        Seeded seeded = await SeedAsync();
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secrets \"storage\" is forbidden"));

        Func<Task> unbind = () => sut.UnbindStorageAsync(seeded.TenantId, seeded.BindingId);

        (await unbind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kept").And.Contain("forbidden");

        (await StillBoundAsync(seeded.BindingId)).Should().BeTrue();
        (await StillSyncingAsync(seeded)).Should().BeTrue("a kept binding is left exactly as it was");
    }

    // ════════════════════════════════════════════════════════════════
    //  When they can, they come out and the binding goes
    // ════════════════════════════════════════════════════════════════

    [Fact]
    public async Task An_app_whose_keys_come_out_is_unbound()
    {
        Seeded seeded = await SeedAsync();

        bool removed = await sut.UnbindStorageAsync(seeded.TenantId, seeded.BindingId);

        removed.Should().BeTrue();
        (await StillBoundAsync(seeded.BindingId)).Should().BeFalse();
        (await StillSyncingAsync(seeded)).Should().BeFalse("the link's vault entries no longer sync into the app");

        (string name, string ns, IReadOnlyDictionary<string, string?> keys) = patched.Should().ContainSingle().Subject;
        name.Should().Be("storage");
        ns.Should().Be("orders");
        keys["STORAGE_ACCESS_KEY"].Should().BeNull("the access key is taken out of the app");
        keys["STORAGE_SECRET_KEY"].Should().BeNull("the secret key is taken out of the app");
        keys.Keys.Should().AllSatisfy(k => k.Should().StartWith("STORAGE_"), "the app's other keys in that Secret are not touched");
    }

    /// <summary>
    /// SharedSecretKeys counts a Secret it cannot read as holding nothing of this writer's — deleting
    /// keys it cannot see is the worse mistake — and the unbind goes by what it decides.
    /// </summary>
    [Fact]
    public async Task A_Secret_that_cannot_be_read_holds_nothing_to_take_out()
    {
        Seeded seeded = await SeedAsync();
        k8s.Setup(x => x.GetResourceJsonAsync("secret", "storage", "orders", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HelmExecutionResult { Success = false, ExitCode = 1, Output = "" });

        await sut.UnbindStorageAsync(seeded.TenantId, seeded.BindingId);

        (await StillBoundAsync(seeded.BindingId)).Should().BeFalse();
        patched.Should().BeEmpty();
    }

    // ════════════════════════════════════════════════════════════════
    //  Another binding writing into the same Secret
    // ════════════════════════════════════════════════════════════════

    /// <summary>
    /// The storage writer owns the STORAGE_* names in a Secret, not one binding's copy of them, so
    /// two bindings into one Secret share those keys. When the other binding is of the same bucket,
    /// the keys in the Secret are its keys too: taking them out would cut off an app that is still
    /// bound.
    /// </summary>
    [Fact]
    public async Task Keys_another_binding_of_the_same_bucket_still_hands_the_app_stay()
    {
        Seeded seeded = await SeedAsync();
        StorageBinding other = await sut.BindStorageToDeploymentAsync(seeded.TenantId, seeded.LinkId, seeded.DeploymentId, "storage");

        await sut.UnbindStorageAsync(seeded.TenantId, seeded.BindingId);

        (await StillBoundAsync(seeded.BindingId)).Should().BeFalse();
        (await StillBoundAsync(other.Id)).Should().BeTrue();
        patched.Should().BeEmpty("the keys in the Secret are the ones the other binding hands the app");
    }

    /// <summary>
    /// When the other binding is of another bucket, the Secret holds whichever of the two synced last
    /// — possibly ours. So the other binding writes its own keys over them: ours are gone, and the app
    /// keeps the bucket it is still bound to.
    /// </summary>
    [Fact]
    public async Task Keys_shared_with_another_bucket_are_written_back_as_that_buckets()
    {
        Seeded seeded = await SeedAsync();
        Guid otherLink = await SeedLinkAsync(seeded.TenantId, seeded.EnvironmentId, "archive");
        StorageBinding other = await sut.BindStorageToDeploymentAsync(seeded.TenantId, otherLink, seeded.DeploymentId, "storage");

        await sut.UnbindStorageAsync(seeded.TenantId, seeded.BindingId);

        (await StillBoundAsync(seeded.BindingId)).Should().BeFalse();
        (await StillBoundAsync(other.Id)).Should().BeTrue();

        (string name, string ns, IReadOnlyDictionary<string, string?> keys) = patched.Should().ContainSingle().Subject;
        name.Should().Be("storage");
        ns.Should().Be("orders");
        keys["STORAGE_ACCESS_KEY"].Should().Be("AK-archive");
        keys["STORAGE_SECRET_KEY"].Should().Be("SK-archive");
        keys["STORAGE_BUCKET"].Should().Be("archive");
        keys.Values.Should().NotContain("AK-invoices", "the unbound bucket's keys are written over")
            .And.NotContain("SK-invoices", "the unbound bucket's keys are written over");
    }

    // ════════════════════════════════════════════════════════════════
    //  Component bindings, and whose binding it is
    // ════════════════════════════════════════════════════════════════

    /// <summary>
    /// A component binding never had keys written into a Secret by the sync — only its vault entries
    /// were set to sync — so there is nothing in a cluster to take back, and it unbinds without one.
    /// </summary>
    [Fact]
    public async Task A_component_binding_unbinds_without_reaching_a_cluster()
    {
        Seeded seeded = await SeedAsync(reachable: false);
        ClusterComponent loki = new()
        {
            Id = Guid.NewGuid(), ClusterId = seeded.ClusterId, Name = "loki", ComponentType = "helm", Namespace = "monitoring",
        };
        db.ClusterComponents.Add(loki);
        await db.SaveChangesAsync();

        StorageBinding component = await sut.BindStorageToComponentAsync(seeded.TenantId, seeded.LinkId, loki.Id, "loki-s3");

        bool removed = await sut.UnbindStorageAsync(seeded.TenantId, component.Id);

        removed.Should().BeTrue();
        (await StillBoundAsync(component.Id)).Should().BeFalse();
        patched.Should().BeEmpty();
    }

    /// <summary>
    /// Unbinding takes keys out of an app's Secret and turns the link's vault sync off, so a bare
    /// binding id would let one tenant cut the credentials out from under another's running workload.
    /// </summary>
    [Fact]
    public async Task A_stranger_cannot_unbind_another_tenants_storage()
    {
        Seeded seeded = await SeedAsync();
        Guid stranger = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = stranger, Name = "stranger", Slug = $"stranger-{stranger:N}" });
        await db.SaveChangesAsync();

        (await sut.UnbindStorageAsync(stranger, seeded.BindingId)).Should().BeFalse();

        (await StillBoundAsync(seeded.BindingId)).Should().BeTrue(
            "a false return with the row gone would be the same answer for the wrong reason");
        (await StillSyncingAsync(seeded)).Should().BeTrue("the workload's credentials are still being projected");
        patched.Should().BeEmpty("nothing is taken out of the owner's Secret");

        // And the owner can still unbind, so "false" above was a refusal.
        (await sut.UnbindStorageAsync(seeded.TenantId, seeded.BindingId)).Should().BeTrue();
    }
}
