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
/// Pushing a storage binding's credentials into a deployment's namespace.
///
/// <para><b>Why this one.</b> It is the only one of <c>StorageService</c>'s three conversions whose
/// behaviour a test can see — the other two reach the cluster through the Kubernetes SDK, which
/// means a real connection or nothing. It is also the one that turned out to have a tenant hole:
/// the binding was fetched by id alone, and the <c>tenantId</c> argument was used only for the
/// vault reads, so a binding id from another tenant resolved and had a Secret written into its
/// deployment's namespace.</para>
///
/// <para>Asking the seam for the credential closes that on its own — <c>ForAsync</c> returns null
/// for "not this tenant's" — but the message would then be about a missing kubeconfig rather than
/// about whose binding it is, so the query is scoped as well and this pins both.</para>
/// </summary>
public class StorageBindingSyncTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly StorageService sut;

    private readonly List<string> applied = [];

    /// <summary>
    /// Key-scoped writes. The binding's Secret may be the app's own — an app wants one
    /// <c>envFrom</c>, not one per service — so credentials go in key by key now rather than as
    /// a whole manifest. See <see cref="SharedSecretKeysTests"/>.
    /// </summary>
    private readonly List<(string Name, string Namespace,
        IReadOnlyDictionary<string, string?> Keys)> merged = [];

    private readonly List<string> namespaces = [];

    private Guid ours, theirs, ourBindingId, theirBindingId;

    /// <summary>Each seeded binding's app, for the portal's "what does my app receive" view.</summary>
    private readonly Dictionary<Guid, Guid> appOf = [];

    public StorageBindingSyncTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string m, string _, CancellationToken _) => applied.Add(m))
            .ReturnsAsync("applied");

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

        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string ns, string _, CancellationToken _) => namespaces.Add(ns))
            .Returns(Task.CompletedTask);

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

    /// <summary>Two tenants, each with a cluster, a deployment and a storage binding on it.</summary>
    private async Task SeedAsync()
    {
        ours = Guid.NewGuid();
        theirs = Guid.NewGuid();

        ourBindingId = await SeedTenantAsync(ours, "ours");
        theirBindingId = await SeedTenantAsync(theirs, "theirs");
    }

    private async Task<Guid> SeedTenantAsync(Guid tenantId, string label, bool withKubeconfig = true)
    {
        Guid clusterId = Guid.NewGuid();
        Guid envId = Guid.NewGuid();
        Guid customerId = Guid.NewGuid();
        Guid appId = Guid.NewGuid();
        Guid deploymentId = Guid.NewGuid();
        Guid linkId = Guid.NewGuid();
        Guid bindingId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment
        {
            Id = envId, TenantId = tenantId, Name = "production",
        });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{label}-cluster", ApiServerUrl = "https://k8s.example.com",
        });
        await db.SaveChangesAsync();

        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = $"{label} customer" });
        await db.SaveChangesAsync();
        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = $"{label}-app" });
        await db.SaveChangesAsync();
        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = $"{label}-deploy",
            Type = DeploymentType.Manual, ClusterId = clusterId, EnvironmentId = envId,
            Namespace = $"{label}-ns",
        });
        await db.SaveChangesAsync();

        db.Set<StorageLink>().Add(new StorageLink
        {
            Id = linkId, TenantId = tenantId, EnvironmentId = envId, Name = $"{label}-bucket",
            Provider = StorageProvider.MinIO,
            Endpoint = "http://minio.minio.svc.cluster.local:9000",
            BucketName = $"{label}-bucket",
        });
        await db.SaveChangesAsync();

        db.Set<StorageBinding>().Add(new StorageBinding
        {
            Id = bindingId, StorageLinkId = linkId, AppDeploymentId = deploymentId,
            KubernetesSecretName = $"{label}-storage",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        if (withKubeconfig)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        }
        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "ACCESS_KEY", $"AK-{label}", default);
        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "SECRET_KEY", $"SK-{label}", default);

        appOf[bindingId] = appId;
        return bindingId;
    }

    [Fact]
    public async Task A_binding_syncs_its_credentials_into_its_own_namespace()
    {
        await SeedAsync();

        await sut.SyncStorageBindingAsync(ours, ourBindingId);

        namespaces.Should().ContainSingle().Which.Should().Be("ours-ns");

        (string name, string ns, IReadOnlyDictionary<string, string?> keys) =
            merged.Should().ContainSingle().Subject;

        name.Should().Be("ours-storage");
        ns.Should().Be("ours-ns");

        // Asserted on the values, not on an eyeballed manifest: the wrong tenant's keys would
        // look identical in either form.
        keys["STORAGE_ACCESS_KEY"].Should().Be("AK-ours");
        keys["STORAGE_SECRET_KEY"].Should().Be("SK-ours");

        // And only this writer's keys are named, so the app's own secrets in the same Secret
        // are untouched.
        keys.Keys.Should().AllSatisfy(k => k.Should().StartWith("STORAGE_"));
    }

    /// <summary>
    /// The hole this conversion closed. A Secret written into another tenant's namespace is not
    /// only a disclosure of our credentials to them — it is a write into a cluster we were never
    /// entitled to touch.
    /// </summary>
    [Fact]
    public async Task Another_tenants_binding_is_refused_and_nothing_reaches_a_cluster()
    {
        await SeedAsync();

        Func<Task> act = () => sut.SyncStorageBindingAsync(ours, theirBindingId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*binding not found*");

        // Both write paths: `applied` alone would pass whatever this method did, now that the
        // credentials go through the key-scoped one.
        applied.Should().BeEmpty();
        merged.Should().BeEmpty("nor through the key-scoped path");
        namespaces.Should().BeEmpty("not even the namespace may be created");
    }

    [Fact]
    public async Task The_owning_tenant_can_still_sync_the_same_binding()
    {
        await SeedAsync();

        await sut.SyncStorageBindingAsync(theirs, theirBindingId);

        merged.Should().ContainSingle().Which.Namespace.Should().Be("theirs-ns");
    }

    /// <summary>
    /// A cluster whose kubeconfig has not been stored. The seam returns null for this and for
    /// "not this tenant's" alike, so the refusal has to name the one the operator can act on.
    /// </summary>
    [Fact]
    public async Task A_cluster_with_no_stored_kubeconfig_is_refused_before_the_namespace()
    {
        await SeedAsync();

        Guid bare = Guid.NewGuid();
        Guid bareBindingId = await SeedTenantAsync(bare, "bare", withKubeconfig: false);

        Func<Task> act = () => sut.SyncStorageBindingAsync(bare, bareBindingId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no kubeconfig*");

        namespaces.Should().BeEmpty();
        applied.Should().BeEmpty();
        merged.Should().BeEmpty();
    }

    // ════════════════════════════════════════════════════════════════
    //  What the customer portal shows
    // ════════════════════════════════════════════════════════════════

    /// <summary>
    /// The portal shows a customer the keys their app's Secret receives, so they can check them.
    /// It reads them the way the sync does, so the two cannot drift apart.
    ///
    /// <para>All but the secret key. The keys belong to the storage link, not to the app: a link
    /// can carry a whole MinIO tenant's keys or an OpenStack project's, which open other customers'
    /// buckets as well. The access key says which credential the app has; the secret stays back.</para>
    /// </summary>
    [Fact]
    public async Task The_portal_shows_the_keys_the_sync_writes_but_the_secret_key()
    {
        await SeedAsync();
        await sut.SyncStorageBindingAsync(ours, ourBindingId);

        AppConnection? shown = await sut.ConnectionForAppAsync(ours, appOf[ourBindingId], ourBindingId);

        shown.Should().NotBeNull();
        shown!.Keys.Where(k => k.Key != "STORAGE_SECRET_KEY")
            .Should().BeEquivalentTo(merged.Single().Keys.Where(k => k.Key != "STORAGE_SECRET_KEY"));
        shown.Keys.Should().ContainKey("STORAGE_SECRET_KEY").WhoseValue.Should().BeNull();
        shown.Keys.Values.Should().NotContain("SK-ours");
        shown.Keys["STORAGE_ACCESS_KEY"].Should().Be("AK-ours");
        shown.SecretName.Should().Be("ours-storage");
        shown.Namespace.Should().Be("ours-ns");
        shown.Notice.Should().Contain("secret key");
    }

    [Fact]
    public async Task Another_tenants_or_another_apps_binding_shows_nothing()
    {
        await SeedAsync();

        (await sut.ConnectionForAppAsync(ours, appOf[theirBindingId], theirBindingId)).Should().BeNull();
        (await sut.ConnectionForAppAsync(theirs, appOf[ourBindingId], ourBindingId)).Should().BeNull();
        (await sut.ConnectionForAppAsync(ours, appOf[theirBindingId], ourBindingId)).Should().BeNull(
            "the binding is this tenant's, but not this app's");
    }

    [Fact]
    public async Task Credentials_missing_from_the_vault_are_said_to_be_missing()
    {
        await SeedAsync();
        Guid linkId = db.Set<StorageBinding>().Single(b => b.Id == ourBindingId).StorageLinkId;
        await db.Set<VaultSecret>()
            .Where(s => s.StorageLinkId == linkId && s.Name == "ACCESS_KEY")
            .ExecuteDeleteAsync();

        AppConnection shown = (await sut.ConnectionForAppAsync(ours, appOf[ourBindingId], ourBindingId))!;

        shown.Keys["STORAGE_ACCESS_KEY"].Should().BeNull();
        shown.Notice.Should().Contain("not in the vault");
    }

    // ════════════════════════════════════════════════════════════════
    //  One action, one acknowledgment
    // ════════════════════════════════════════════════════════════════

    private sealed class CountingSink : EntKube.Web.Services.ClusterChanges.IClusterChangeAckSink
    {
        public int Calls { get; private set; }

        public Task<EntKube.Web.Services.ClusterChanges.ClusterChangeDecision> RequestAsync(
            EntKube.Web.Services.ClusterChanges.PlannedClusterChange change,
            EntKube.Web.Services.ClusterChanges.ClusterChangeDiff diff,
            CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(
                EntKube.Web.Services.ClusterChanges.ClusterChangeDecision.Acknowledged);
        }
    }

    /// <summary>
    /// Syncing a binding ensures the namespace and then writes the credentials into it: two gated
    /// changes, one press.
    ///
    /// <para>The mock has to acknowledge, because the gate lives inside the real
    /// <see cref="KubernetesClientFactory"/> and this one is mocked — without that the action
    /// reaches the gate zero times and "one dialog" is satisfied by an action that asked
    /// nobody.</para>
    /// </summary>
    [Fact]
    public async Task Syncing_a_binding_asks_the_operator_exactly_once()
    {
        await SeedAsync();

        EntKube.Web.Services.ClusterChanges.ClusterChangeGate gate =
            (EntKube.Web.Services.ClusterChanges.ClusterChangeGate)TestServices.NewGate();
        CountingSink sink = new();
        using IDisposable registration = gate.RegisterSink(sink);

        int gatedChanges = 0;

        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string ns, string kubeconfig, CancellationToken ct) =>
            {
                gatedChanges++;
                await gate.AcknowledgeAsync(new EntKube.Web.Services.ClusterChanges.PlannedClusterChange
                {
                    Verb = EntKube.Web.Services.ClusterChanges.ChangeVerb.Apply,
                    Manifest = $"apiVersion: v1\nkind: Namespace\nmetadata:\n  name: {ns}\n",
                    Kubeconfig = kubeconfig,
                }, ct);
            });

        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, string ns, IReadOnlyDictionary<string, string?> keys,
                            IReadOnlyDictionary<string, string>? annotations, string kubeconfig,
                            string? summary, CancellationToken ct) =>
            {
                gatedChanges++;
                await gate.AcknowledgeAsync(new EntKube.Web.Services.ClusterChanges.PlannedClusterChange
                {
                    Verb = EntKube.Web.Services.ClusterChanges.ChangeVerb.Apply,
                    Manifest = $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {name}\n",
                    Kubeconfig = kubeconfig,
                    Summary = summary,
                }, ct);
                return "patched";
            });

        StorageService gated = NewGatedService(gate);

        await gated.SyncStorageBindingAsync(ours, ourBindingId);

        gatedChanges.Should().BeGreaterThan(1, "the namespace and the credential write are both gated");
        sink.Calls.Should().Be(1, "one action, one dialog");

        // And the window closes with the action: the next press is a new decision.
        await gated.SyncStorageBindingAsync(ours, ourBindingId);
        sink.Calls.Should().Be(2, "a second press asks again");
    }

    /// <summary>The same service the constructor builds, with a gate supplied.</summary>
    private StorageService NewGatedService(EntKube.Web.Services.ClusterChanges.IClusterChangeGate gate)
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
            configuration: null, gate: gate);
    }
}
