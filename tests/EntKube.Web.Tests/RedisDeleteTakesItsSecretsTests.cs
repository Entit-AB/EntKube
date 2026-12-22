using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Deleting a Redis cluster takes away what EntKube put beside it, not only the RedisCluster.
///
/// <para>Creating one writes three things into its namespace: the auth Secret holding the admin
/// password, the per-app users file (each app's password hash), and the RedisCluster itself. Delete
/// removed only the last, so the admin password stayed readable in the namespace for good after the
/// Redis and its record were gone — a credential nobody would ever think to look for.</para>
///
/// <para>And one press is one decision: the three removals are acknowledged once, not three times.</para>
/// </summary>
public class RedisDeleteTakesItsSecretsTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(
        "dGhpcyBpcyBhIDMyIGJ5dGUga2V5ISEhMTIzNDU2Nzg=");

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly RedisService sut;

    private readonly EntKube.Web.Services.ClusterChanges.ClusterChangeGate gate =
        (EntKube.Web.Services.ClusterChanges.ClusterChangeGate)TestServices.NewGate();

    /// <summary>Every (kind, name, namespace) deleted, in order.</summary>
    private readonly List<(string Kind, string Name, string Ns)> deleted = [];

    public RedisDeleteTakesItsSecretsTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        sut = new RedisService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            vault,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
            gate);

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);

        // Every delete goes through the gate, as the real factory's does, so the acknowledgments
        // can be counted. The real gate looks the object up first and asks nothing when it is
        // absent; there is no cluster here to look in, so each delete is put to the gate as the
        // change it would be for an object that exists — the same stand-in the one-ack tests use.
        k8s.Setup(x => x.DeleteManifestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (string kind, string name, string ns, string kubeconfig, CancellationToken ct) =>
            {
                deleted.Add((kind, name, ns));
                await gate.AcknowledgeAsync(new EntKube.Web.Services.ClusterChanges.PlannedClusterChange
                {
                    Verb = EntKube.Web.Services.ClusterChanges.ChangeVerb.Apply,
                    Manifest = $"# DELETE\nkind: {kind}\nmetadata:\n  name: {name}\n  namespace: {ns}\n",
                    Kubeconfig = kubeconfig,
                }, ct);
            });

        // Somebody is there to ask, as on the page.
        sinkRegistration = gate.RegisterSink(sink);
    }

    private readonly CountingSink sink = new();
    private readonly IDisposable sinkRegistration;

    public void Dispose()
    {
        sinkRegistration.Dispose();
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class CountingSink : EntKube.Web.Services.ClusterChanges.IClusterChangeAckSink
    {
        public int Calls { get; private set; }

        public Task<EntKube.Web.Services.ClusterChanges.ClusterChangeDecision> RequestAsync(
            EntKube.Web.Services.ClusterChanges.PlannedClusterChange change,
            EntKube.Web.Services.ClusterChanges.ClusterChangeDiff diff,
            CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(EntKube.Web.Services.ClusterChanges.ClusterChangeDecision.Acknowledged);
        }
    }

    private async Task<(Guid TenantId, Guid ClusterId)> SeedAsync(string label)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), clusterId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = label });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{label}-k8s", ApiServerUrl = $"https://{label}.example",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);

        return (tenantId, clusterId);
    }

    [Fact]
    public async Task Deleting_a_Redis_removes_its_admin_password_and_users_file_with_one_acknowledgment()
    {
        // A Redis made the real way: version 7, so it is born with per-app users and its users file.
        (Guid tenantId, Guid clusterId) = await SeedAsync("ours");
        RedisCluster made = await sut.CreateClusterAsync(
            tenantId, clusterId, "cache", "caching", 3, "v7.0.15", "1Gi", null, true);
        made.PerAppUsers.Should().BeTrue("the test needs a Redis that has a users file");

        int askedBefore = sink.Calls;

        await sut.DeleteClusterAsync(tenantId, made.Id);

        // The RedisCluster goes first, so a Redis still running never loses its password under it;
        // then the Secret with the admin password and the users file.
        deleted.Should().Equal(
            ("rediscluster", "cache", "caching"),
            ("secret", "cache-auth", "caching"),
            ("configmap", RedisAcl.UsersConfigMapName("cache"), "caching"));

        deleted.Count.Should().BeGreaterThan(1, "there must be several removals for one dialog to mean anything");
        (sink.Calls - askedBefore).Should().Be(1, "one press, one dialog");

        await using ApplicationDbContext read = testDb.CreateContext();
        (await read.RedisClusters.AnyAsync(c => c.Id == made.Id)).Should().BeFalse();
        (await read.VaultSecrets.AnyAsync(s => s.RedisClusterId == made.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task A_Redis_without_per_app_users_has_no_users_file_to_remove()
    {
        // Redis 6 cannot carry per-app users, so it never had the file: only the two are removed.
        (Guid tenantId, Guid clusterId) = await SeedAsync("ours");
        RedisCluster made = await sut.CreateClusterAsync(
            tenantId, clusterId, "old", "caching", 3, "v6.2.5", "1Gi", null, true);
        made.PerAppUsers.Should().BeFalse();

        await sut.DeleteClusterAsync(tenantId, made.Id);

        deleted.Should().Equal(
            ("rediscluster", "old", "caching"),
            ("secret", "old-auth", "caching"));
    }

    [Fact]
    public async Task When_the_RedisCluster_cannot_be_removed_its_password_stays_with_it()
    {
        // The cluster refuses the first removal: the Redis may still be running, so its password
        // must not be taken from under it, and the record stays to say what happened.
        (Guid tenantId, Guid clusterId) = await SeedAsync("ours");
        RedisCluster made = await sut.CreateClusterAsync(
            tenantId, clusterId, "cache", "caching", 3, "v7.0.15", "1Gi", null, true);

        k8s.Setup(x => x.DeleteManifestAsync(
                "rediscluster", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the server is unavailable"));

        Func<Task> delete = () => sut.DeleteClusterAsync(tenantId, made.Id);

        await delete.Should().ThrowAsync<InvalidOperationException>();

        deleted.Should().BeEmpty("nothing beside the Redis is removed while the Redis may still run");

        await using ApplicationDbContext read = testDb.CreateContext();
        RedisCluster kept = await read.RedisClusters.SingleAsync(c => c.Id == made.Id);
        kept.Status.Should().Be(RedisClusterStatus.Failed);
        kept.LastError.Should().Contain("the server is unavailable");
    }
}
