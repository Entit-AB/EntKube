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
/// Making a bucket on a tenant's CubeFS object gateway and remembering it as a storage link.
///
/// <para><b>What went wrong.</b> The link row and its five vaulted keys were written first, and
/// only then was the gateway asked to make the bucket. When the cluster could not be reached, or
/// the gateway said no, the method threw but the link stayed: the Storage tab listed a bucket that
/// did not exist, and anything bound to it was handed credentials to nothing. The component id was
/// never checked either, and it is the component that later decides whose cluster the gateway is
/// reached through.</para>
///
/// <para><b>What every test here pins.</b> When the bucket is not made, nothing is kept: no link
/// row, no vault secret for one.</para>
///
/// <para><b>What is NOT covered.</b> The real gateway call — a PutBucket through the Kubernetes
/// API-server proxy, signed with the supplied keys — needs a live cluster, so the tests that reach
/// the gateway hand in a <see cref="CubeFsBucketMaker"/> instead. That call is deliberately free of
/// decisions: what counts as success, and what is written when, all happens around it, here.</para>
/// </summary>
public class CubeFsBucketProvisionTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private const string Endpoint = "http://objectnode.cubefs-system.svc.cluster.local:17410";

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly StorageService sut;

    public CubeFsBucketProvisionTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();
        sut = NewService();
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    // ──────── Refused before anything is written ────────

    [Fact]
    public async Task Provision_ClusterHasNoKubeconfig_ThrowsAndKeepsNothing()
    {
        // A tenant whose CubeFS runs on a cluster EntKube holds no way into. The gateway cannot be
        // reached, so the bucket cannot be made — and the link must not be recorded either.

        (Guid tenantId, Guid envId, Guid componentId) = await SeedCubeFsAsync("ours", withKubeconfig: false);

        Func<Task> act = () => sut.ProvisionCubeFSBucketAsync(
            tenantId, envId, componentId, Endpoint, "AK", "SK", "backups", null, null);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*has no kubeconfig*nothing was saved*");

        await AssertNothingKeptAsync();
    }

    [Fact]
    public async Task Provision_AnotherTenantsComponent_IsRefusedBeforeAnythingIsWritten()
    {
        // Their CubeFS is perfectly reachable — which is exactly why it must be refused. The link's
        // component decides whose cluster the gateway is reached through, so an id that is not ours
        // must stop here, not after a row naming it has been written.

        (Guid ours, Guid ourEnv, _) = await SeedCubeFsAsync("ours");
        (_, _, Guid theirComponent) = await SeedCubeFsAsync("theirs");

        Func<Task> act = () => sut.ProvisionCubeFSBucketAsync(
            ours, ourEnv, theirComponent, Endpoint, "AK", "SK", "backups", null, null);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("CubeFS component not found*nothing was saved*");

        await AssertNothingKeptAsync();
    }

    [Fact]
    public async Task Provision_ComponentIsNotCubeFs_IsRefusedBeforeAnythingIsWritten()
    {
        // Our own component, but not a CubeFS one. Pointing a CubeFS link at it would send the
        // gateway calls to whatever cluster that component happens to live on.

        (Guid tenantId, Guid envId, _) = await SeedCubeFsAsync("ours");
        Guid lokiId = await SeedComponentAsync(tenantId, "loki");

        Func<Task> act = () => sut.ProvisionCubeFSBucketAsync(
            tenantId, envId, lokiId, Endpoint, "AK", "SK", "backups", null, null);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*'loki'*not a CubeFS component*nothing was saved*");

        await AssertNothingKeptAsync();
    }

    // ──────── The gateway's answer ────────

    [Fact]
    public async Task Provision_GatewayRefusesTheBucket_ThrowsAndKeepsNothing()
    {
        // Everything checks out — our CubeFS, a reachable cluster — but the gateway says no. The
        // bucket does not exist, so neither may a link to it, nor the keys that would be handed
        // to whatever binds to it.

        (Guid tenantId, Guid envId, Guid componentId) = await SeedCubeFsAsync("ours");
        int linksWhenAsked = -1;

        StorageService service = NewService(async (_, _, _, _) =>
        {
            // Also pins WHEN the gateway is asked: before anything has been recorded.
            using ApplicationDbContext probe = testDb.CreateContext();
            linksWhenAsked = await probe.StorageLinks.CountAsync();
            throw new Amazon.S3.AmazonS3Exception("Access Denied") { ErrorCode = "AccessDenied" };
        });

        Exception? thrown = await Record.ExceptionAsync(() => service.ProvisionCubeFSBucketAsync(
            tenantId, envId, componentId, Endpoint, "AK", "SK", "backups", null, null));

        // What is kept matters most, so it is asserted first; the message second.

        linksWhenAsked.Should().Be(0, "the bucket is made before anything is recorded");
        await AssertNothingKeptAsync();

        thrown.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().MatchEquivalentOf("*'backups'*not created*nothing was saved*Access Denied*");
    }

    [Fact]
    public async Task Provision_GatewayMakesTheBucket_RecordsTheLinkWithItsKeys()
    {
        // The happy path still ends where it always did: one CubeFS link pointing at the bucket
        // through our component, and its five keys in the vault.

        (Guid tenantId, Guid envId, Guid componentId) = await SeedCubeFsAsync("ours");
        List<(StorageLink Link, string AccessKey, string SecretKey)> asked = [];

        StorageService service = NewService((link, accessKey, secretKey, _) =>
        {
            asked.Add((link, accessKey, secretKey));
            return Task.CompletedTask;
        });

        StorageLink created = await service.ProvisionCubeFSBucketAsync(
            tenantId, envId, componentId, Endpoint, "AK-1", "SK-1", "backups", "Backups", "notes");

        // The gateway was asked once, with the keys the operator supplied, through our component.

        (StorageLink askedLink, string askedAk, string askedSk) = asked.Should().ContainSingle().Subject;
        askedLink.ComponentId.Should().Be(componentId);
        askedLink.BucketName.Should().Be("backups");
        askedAk.Should().Be("AK-1");
        askedSk.Should().Be("SK-1");

        // And afterwards the link exists with its keys.

        using ApplicationDbContext fresh = testDb.CreateContext();
        StorageLink stored = await fresh.StorageLinks.SingleAsync();
        stored.Id.Should().Be(created.Id);
        stored.Provider.Should().Be(StorageProvider.CubeFS);
        stored.ComponentId.Should().Be(componentId);
        stored.Name.Should().Be("Backups");

        (await vault.GetStorageLinkSecretValueAsync(tenantId, created.Id, "ACCESS_KEY")).Should().Be("AK-1");
        (await vault.GetStorageLinkSecretValueAsync(tenantId, created.Id, "SECRET_KEY")).Should().Be("SK-1");
        (await vault.GetStorageLinkSecretValueAsync(tenantId, created.Id, "ENDPOINT")).Should().Be(Endpoint);
        (await vault.GetStorageLinkSecretValueAsync(tenantId, created.Id, "BUCKET_NAME")).Should().Be("backups");
        (await vault.GetStorageLinkSecretValueAsync(tenantId, created.Id, "REGION")).Should().Be("us-east-1");
    }

    [Theory]
    [InlineData("BucketAlreadyOwnedByYou")]
    [InlineData("BucketAlreadyExists")]
    public async Task Provision_BucketIsAlreadyThere_IsStillASuccess(string errorCode)
    {
        // A retry, or a bucket made by hand earlier: the bucket exists, so the link may too.

        (Guid tenantId, Guid envId, Guid componentId) = await SeedCubeFsAsync("ours");

        StorageService service = NewService((_, _, _, _) =>
            throw new Amazon.S3.AmazonS3Exception("already there") { ErrorCode = errorCode });

        StorageLink created = await service.ProvisionCubeFSBucketAsync(
            tenantId, envId, componentId, Endpoint, "AK", "SK", "backups", null, null);

        using ApplicationDbContext fresh = testDb.CreateContext();
        (await fresh.StorageLinks.SingleAsync()).Id.Should().Be(created.Id);
        (await vault.GetStorageLinkSecretValueAsync(tenantId, created.Id, "ACCESS_KEY")).Should().Be("AK");
    }

    // ──────── Helpers ────────

    /// <summary>
    /// After a failed provision there is no CubeFS link for anyone, and no vaulted key belonging to
    /// any storage link — the method had nothing to leave behind.
    /// </summary>
    private async Task AssertNothingKeptAsync()
    {
        using ApplicationDbContext fresh = testDb.CreateContext();

        (await fresh.StorageLinks.CountAsync()).Should().Be(0, "a bucket that was not made must not be listed");
        (await fresh.VaultSecrets.CountAsync(s => s.StorageLinkId != null))
            .Should().Be(0, "no keys may be kept for a link that does not exist");
    }

    /// <summary>A tenant with an environment, a cluster and an installed CubeFS component on it.</summary>
    private async Task<(Guid TenantId, Guid EnvironmentId, Guid ComponentId)> SeedCubeFsAsync(
        string label, bool withKubeconfig = true)
    {
        Guid tenantId = Guid.NewGuid();
        Guid envId = Guid.NewGuid();
        Guid clusterId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{label}-cluster", ApiServerUrl = "https://k8s.example.com",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);

        if (withKubeconfig)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        }

        Guid componentId = await SeedComponentAsync(tenantId, "cubefs", clusterId);
        return (tenantId, envId, componentId);
    }

    /// <summary>An installed component by catalog key, on the tenant's (first) cluster unless one is given.</summary>
    private async Task<Guid> SeedComponentAsync(Guid tenantId, string name, Guid? clusterId = null)
    {
        Guid onCluster = clusterId
            ?? await db.KubernetesClusters.Where(c => c.TenantId == tenantId).Select(c => c.Id).FirstAsync();

        ClusterComponent component = new()
        {
            Id = Guid.NewGuid(), ClusterId = onCluster, Name = name, ComponentType = "helm",
            Status = ComponentStatus.Installed, Namespace = $"{name}-system",
        };
        db.ClusterComponents.Add(component);
        await db.SaveChangesAsync();
        return component.Id;
    }

    /// <summary>
    /// The service as production builds it, over this test's database. <paramref name="makeBucket"/>
    /// stands in for the one call that reaches the gateway; left null, the real one is used.
    /// </summary>
    private StorageService NewService(CubeFsBucketMaker? makeBucket = null)
    {
        Mock<IHttpClientFactory> http = new();
        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(http.Object, agents);
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, testDb.Factory);
        OpenStackS3Service s3 = new(vault, httpFactory, keystone);
        StorageLinkClientFactory clients = new(vault, testDb.Factory, httpFactory, keystone);

        return new StorageService(
            testDb.Factory, vault, s3, keystone, relay, tunnel, agents, k8s.Object,
            new ClusterClientFactory(testDb.Factory, k8s.Object),
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory), clients,
            makeCubeFsBucket: makeBucket);
    }
}
