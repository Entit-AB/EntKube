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
/// Rotating the EC2 keys of a Cleura S3 storage link, and what the apps bound to it get.
///
/// <para>The rotation made new keys through Keystone, wrote them into the vault, and stopped. Every
/// app bound to the link kept the keys it had been given in its own Secret, so the operator who
/// rotated believed the old keys were retired while every app went on using them — and would be
/// cut off the moment the old credential was revoked. Only a later sync, by hand, delivered.</para>
///
/// <para>Now the new keys are delivered to every deployment bound to the link, as the MongoDB
/// rotation delivers its new password. One unreachable cluster does not stop the others, and the
/// error names the apps that did not get the keys and says the keys did change, so the operator
/// syncs those apps rather than rotating again.</para>
///
/// <para>The keys go into the vault as a pair. Writing them one at a time could leave the new
/// access key beside the old secret key, a pair that matches no credential at all.</para>
/// </summary>
public class CleuraRotateDeliversTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly StorageService sut;

    /// <summary>Every key-scoped Secret write that reached a cluster.</summary>
    private readonly List<(string Name, string Namespace, IReadOnlyDictionary<string, string?> Keys)> merged = [];

    /// <summary>Namespaces whose cluster cannot be reached: anything sent there fails.</summary>
    private readonly HashSet<string> unreachable = [];

    private Guid ours, linkId;

    public CleuraRotateDeliversTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        // A cluster that cannot be reached fails the first thing sent to it, the namespace check,
        // the way a dropped connection to an API server does.
        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string ns, string _, CancellationToken _) => unreachable.Contains(ns)
                ? Task.FromException(new HttpRequestException("No route to host"))
                : Task.CompletedTask);

        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string name, string ns, IReadOnlyDictionary<string, string?> keys,
                       IReadOnlyDictionary<string, string>? _, string _, string? _,
                       CancellationToken _) => merged.Add((name, ns, keys)))
            .ReturnsAsync("patched");

        k8s.Setup(x => x.GetResourceJsonAsync("secret", It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HelmExecutionResult { Success = true, Output = "{\"metadata\":{}}" });

        sut = NewService(gate: null);
    }

    /// <summary>
    /// The service under test, with or without a gate. Keystone and the object store are not
    /// here, so the one call that talks to them, making the new keys and checking they open the
    /// bucket, answers with a known pair.
    /// </summary>
    private StorageService NewService(EntKube.Web.Services.ClusterChanges.IClusterChangeGate? gate)
    {
        Mock<IHttpClientFactory> http = new();
        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(http.Object, agents);
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, testDb.Factory);
        StorageLinkClientFactory clients = new(vault, testDb.Factory, httpFactory, keystone);

        Mock<OpenStackS3Service> openStackS3 = new(vault, httpFactory, keystone);
        openStackS3.Setup(x => x.RotateCredentialsAsync(
                It.IsAny<Guid>(), It.IsAny<OpenStackConnection>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("AK-new", "SK-new"));

        return new StorageService(
            testDb.Factory, vault, openStackS3.Object, keystone, relay, tunnel, agents, k8s.Object,
            new ClusterClientFactory(testDb.Factory, k8s.Object), new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory), clients,
            configuration: null, gate: gate);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    // ════════════════════════════════════════════════════════════════
    //  Delivery
    // ════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Every_bound_deployment_gets_the_new_keys()
    {
        await SeedOurLinkAsync();
        await BindDeploymentAsync(ours, linkId, "shop");
        await BindDeploymentAsync(ours, linkId, "billing");

        await sut.RotateCleuraS3CredentialsAsync(ours, linkId);

        merged.Select(m => m.Namespace).Should().BeEquivalentTo(["shop-ns", "billing-ns"]);
        merged.Should().AllSatisfy(m =>
        {
            m.Keys["STORAGE_ACCESS_KEY"].Should().Be("AK-new", "the app gets the keys the rotation made");
            m.Keys["STORAGE_SECRET_KEY"].Should().Be("SK-new");
        });

        (await vault.GetStorageLinkSecretValueAsync(ours, linkId, "ACCESS_KEY")).Should().Be("AK-new");
        (await vault.GetStorageLinkSecretValueAsync(ours, linkId, "SECRET_KEY")).Should().Be("SK-new");
    }

    /// <summary>
    /// One cluster down must not hold back the others, and must not be mistaken for a failed
    /// rotation: the keys did change, the vault has them, and rotating again would only make yet
    /// another pair. What is left to do is to sync the one app that missed them.
    /// </summary>
    [Fact]
    public async Task An_unreachable_cluster_is_named_and_the_others_still_get_the_keys()
    {
        await SeedOurLinkAsync();
        await BindDeploymentAsync(ours, linkId, "shop");
        await BindDeploymentAsync(ours, linkId, "billing");
        unreachable.Add("billing-ns");

        Func<Task> act = () => sut.RotateCleuraS3CredentialsAsync(ours, linkId);

        InvalidOperationException thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;

        thrown.Message.Should().Contain("billing", "the operator needs to know which app missed the keys");
        thrown.Message.Should().Contain("No route to host", "and why");
        thrown.Message.Should().NotContain("shop", "an app that got the keys is not a problem to report");
        thrown.Message.Should().Contain("changed", "the keys did change; this is not a failed rotation");
        thrown.Message.Should().Contain("sync", "syncing the app finishes the job, not rotating again");

        // Its own kind, so the page can say "rotated, but not delivered everywhere" rather than
        // "rotation failed", which would send the operator to rotate again.
        thrown.Should().BeOfType<StorageKeysNotDeliveredException>();

        merged.Should().ContainSingle().Which.Namespace.Should().Be("shop-ns");
        merged.Single().Keys["STORAGE_ACCESS_KEY"].Should().Be("AK-new");

        (await vault.GetStorageLinkSecretValueAsync(ours, linkId, "ACCESS_KEY")).Should().Be("AK-new");
        (await vault.GetStorageLinkSecretValueAsync(ours, linkId, "SECRET_KEY")).Should().Be("SK-new");
    }

    /// <summary>
    /// A binding has no tenant of its own, so a row in another tenant that points at our link's id
    /// is not ours to deliver to. Our keys must not be written into their namespace, and their
    /// row must not turn our rotation into an error either.
    /// </summary>
    [Fact]
    public async Task Another_tenants_binding_to_the_same_link_is_not_touched()
    {
        await SeedOurLinkAsync();
        await BindDeploymentAsync(ours, linkId, "shop");

        Guid theirs = Guid.NewGuid();
        await SeedTenantAsync(theirs, "theirs");
        await BindDeploymentAsync(theirs, linkId, "intruder");

        await sut.RotateCleuraS3CredentialsAsync(ours, linkId);

        merged.Should().ContainSingle().Which.Namespace.Should().Be("shop-ns");
        merged.Select(m => m.Namespace).Should().NotContain("intruder-ns", "another tenant never receives our keys");
    }

    /// <summary>
    /// A binding with sync turned off is kept as a record only; its app is given keys by hand.
    /// The rotation leaves it as it is, as the MongoDB rotation does.
    /// </summary>
    [Fact]
    public async Task A_binding_with_sync_turned_off_is_left_alone()
    {
        await SeedOurLinkAsync();
        await BindDeploymentAsync(ours, linkId, "shop");
        await BindDeploymentAsync(ours, linkId, "manual", syncEnabled: false);

        await sut.RotateCleuraS3CredentialsAsync(ours, linkId);

        merged.Should().ContainSingle().Which.Namespace.Should().Be("shop-ns");
    }

    /// <summary>
    /// One press of "Rotate", one question, however many apps the keys go to. Each app's sync
    /// opens an operation of its own, so without one around the delivery the operator was asked
    /// once per bound app.
    ///
    /// <para>The mock acknowledges each write, as the real factory would: without that the gate
    /// is reached zero times and "one question" is met by an action that asked nobody.</para>
    /// </summary>
    [Fact]
    public async Task Delivering_to_several_apps_asks_the_operator_once()
    {
        await SeedOurLinkAsync();
        await BindDeploymentAsync(ours, linkId, "shop");
        await BindDeploymentAsync(ours, linkId, "billing");

        EntKube.Web.Services.ClusterChanges.ClusterChangeGate gate =
            (EntKube.Web.Services.ClusterChanges.ClusterChangeGate)TestServices.NewGate();
        CountingSink sink = new();
        using IDisposable registration = gate.RegisterSink(sink);

        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, string ns, IReadOnlyDictionary<string, string?> keys,
                            IReadOnlyDictionary<string, string>? _, string kubeconfig,
                            string? summary, CancellationToken ct) =>
            {
                merged.Add((name, ns, keys));
                await gate.AcknowledgeAsync(new EntKube.Web.Services.ClusterChanges.PlannedClusterChange
                {
                    Verb = EntKube.Web.Services.ClusterChanges.ChangeVerb.Apply,
                    Manifest = $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {name}\n",
                    Kubeconfig = kubeconfig,
                    Summary = summary,
                }, ct);
                return "patched";
            });

        await NewService(gate).RotateCleuraS3CredentialsAsync(ours, linkId);

        merged.Should().HaveCount(2, "both apps were written to, through the gate");
        sink.Calls.Should().Be(1, "one action, one dialog");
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

    // ════════════════════════════════════════════════════════════════
    //  The vault holds a pair
    // ════════════════════════════════════════════════════════════════

    /// <summary>
    /// The vault refuses the secret key after it took the access key. Written one at a time, the
    /// vault now held the new access key beside the old secret key: a pair no credential has, so
    /// every later sync handed apps keys that open nothing. The pair goes in together or not at
    /// all, and since nothing deletes the old credential, the old pair still works.
    /// </summary>
    [Fact]
    public async Task A_vault_that_refuses_half_the_pair_keeps_the_old_pair_and_delivers_nothing()
    {
        await SeedOurLinkAsync();
        await BindDeploymentAsync(ours, linkId, "shop");

        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER refuse_secret_key BEFORE UPDATE ON VaultSecrets
            WHEN NEW.Name = 'SECRET_KEY'
            BEGIN SELECT RAISE(ABORT, 'database is locked'); END;
            """);

        Func<Task> act = () => sut.RotateCleuraS3CredentialsAsync(ours, linkId);

        InvalidOperationException thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain("not", "the operator must hear that the keys did not change")
            .And.Contain("old keys", "and that what the apps hold still works");
        thrown.Should().NotBeOfType<StorageKeysNotDeliveredException>("nothing was rotated, so the page says it failed");

        (await vault.GetStorageLinkSecretValueAsync(ours, linkId, "ACCESS_KEY")).Should().Be("AK-old",
            "the access key must not change without its secret key");
        (await vault.GetStorageLinkSecretValueAsync(ours, linkId, "SECRET_KEY")).Should().Be("SK-old");
        merged.Should().BeEmpty("keys the vault does not hold are not delivered");
    }

    // ════════════════════════════════════════════════════════════════
    //  Seeding
    // ════════════════════════════════════════════════════════════════

    /// <summary>Our tenant, its OpenStack connection, and a Cleura S3 link holding the old keys.</summary>
    private async Task SeedOurLinkAsync()
    {
        ours = Guid.NewGuid();
        linkId = Guid.NewGuid();
        Guid envId = await SeedTenantAsync(ours, "ours");

        OpenStackConnection connection = new()
        {
            Id = Guid.NewGuid(), TenantId = ours, Name = "Cleura Kna1",
            AuthUrl = "https://identity.example.com:5000/v3", Region = "Kna1", Username = "user",
        };

        db.OpenStackConnections.Add(connection);
        db.StorageLinks.Add(new StorageLink
        {
            Id = linkId, TenantId = ours, EnvironmentId = envId, Name = "media",
            Provider = StorageProvider.CleuraS3, Endpoint = "https://s3-kna1.example.com:8080",
            BucketName = "media", Region = "Kna1", OpenStackConnectionId = connection.Id,
        });
        await db.SaveChangesAsync();

        await vault.SetStorageLinkSecretAsync(ours, linkId, "ACCESS_KEY", "AK-old");
        await vault.SetStorageLinkSecretAsync(ours, linkId, "SECRET_KEY", "SK-old");
    }

    private readonly Dictionary<Guid, Guid> environmentOf = [];

    private async Task<Guid> SeedTenantAsync(Guid tenantId, string label)
    {
        Guid envId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.Customers.Add(new Customer { Id = tenantId, TenantId = tenantId, Name = $"{label} customer" });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        environmentOf[tenantId] = envId;
        return envId;
    }

    /// <summary>
    /// An app on its own cluster, with one deployment in a namespace named after it, bound to the
    /// link. Each on its own cluster, so one being unreachable says nothing about the others.
    /// </summary>
    private async Task BindDeploymentAsync(Guid tenantId, Guid storageLinkId, string app, bool syncEnabled = true)
    {
        Guid envId = environmentOf[tenantId];
        Guid clusterId = Guid.NewGuid();
        Guid appId = Guid.NewGuid();
        Guid deploymentId = Guid.NewGuid();

        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{app}-cluster", ApiServerUrl = "https://k8s.example.com",
        });
        db.Apps.Add(new App { Id = appId, CustomerId = tenantId, Name = app });
        await db.SaveChangesAsync();

        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = $"{app}-deploy", Type = DeploymentType.Manual,
            ClusterId = clusterId, EnvironmentId = envId, Namespace = $"{app}-ns",
        });
        await db.SaveChangesAsync();

        db.Set<StorageBinding>().Add(new StorageBinding
        {
            Id = Guid.NewGuid(), StorageLinkId = storageLinkId, AppDeploymentId = deploymentId,
            KubernetesSecretName = $"{app}-storage", SyncEnabled = syncEnabled,
        });
        await db.SaveChangesAsync();

        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }
}
