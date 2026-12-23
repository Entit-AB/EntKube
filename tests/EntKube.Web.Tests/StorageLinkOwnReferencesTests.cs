using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A storage link is a bucket connection, and three of the ids it carries decide how that bucket
/// is reached: its <b>environment</b>, its <b>OpenStack connection</b> (for Cleura S3: which
/// project, whose vaulted password, and which egress route — a SOCKS proxy, a relay or an egress
/// agent — the traffic leaves through), and its <b>component</b> (for MinIO and CubeFS: whose
/// cluster's kubeconfig the S3 calls are proxied through).
///
/// <para>Every one of those must be the link's own tenant's. These tests seed two tenants, give
/// "theirs" a connection and a cluster that are reachable, and then check that nothing "ours"
/// does ever reaches them — observed on the wire, with a listener standing in for each place the
/// traffic could go, rather than on a message alone. A refusal that is reported after the bucket
/// was created, or after a call went out through someone else's proxy, is not a refusal.</para>
/// </summary>
public class StorageLinkOwnReferencesTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vaultService;
    private readonly StorageService sut;
    private readonly List<KnockCounter> listeners = [];

    private Guid ours, theirs, ourEnv, theirEnv;

    public StorageLinkOwnReferencesTests()
    {
        // The intercepting database, because the kubeconfig case needs a cluster row whose
        // kubeconfig is materialised from the vault exactly as production does it — that is the
        // very thing that hands a foreign cluster's credential to whoever loaded the row.
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vaultService = testDb.CreateVaultService();

        // A real HttpClient behind the "direct" route, so a Keystone call that is not proxied
        // actually goes somewhere a listener can see it.
        Mock<IHttpClientFactory> innerHttp = new();
        innerHttp.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());

        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(innerHttp.Object, agents);
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vaultService, tunnel, testDb.Factory);
        Mock<IKubernetesClientFactory> k8s = new();

        sut = new StorageService(
            testDb.Factory, vaultService, new OpenStackS3Service(vaultService, httpFactory, keystone),
            keystone, relay, tunnel, agents, k8s.Object,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new StorageLinkClientFactory(vaultService, testDb.Factory, httpFactory, keystone));
    }

    public void Dispose()
    {
        foreach (KnockCounter listener in listeners)
        {
            listener.Dispose();
        }

        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    // ──────── Creating a link ────────

    /// <summary>
    /// The positive control for the refusals below: with our own environment and our own
    /// connection, the link is stored. Without this, a create that refused everything would make
    /// every "nothing was stored" assertion pass while proving nothing.
    /// </summary>
    [Fact]
    public async Task CreateStorageLinkAsync_WithOurOwnEnvironmentAndConnection_StoresTheLink()
    {
        await SeedTenantsAsync();
        Guid ourConnection = await SeedConnectionAsync(ours, authUrl: "https://identity.example.com:5000/v3");

        StorageLink link = await sut.CreateStorageLinkAsync(
            ours, ourEnv, StorageProvider.CleuraS3, "bucket", "https://s3.example.com", "bucket", "Kna1",
            "AK", "SK", notes: null, openStackConnectionId: ourConnection);

        (await CountLinksAsync()).Should().Be(1);
        link.OpenStackConnectionId.Should().Be(ourConnection);
    }

    /// <summary>
    /// Another tenant's environment id is refused before anything is written — no link row, and
    /// no credentials in our vault for a link that does not exist.
    /// </summary>
    [Fact]
    public async Task CreateStorageLinkAsync_WithAnotherTenantsEnvironment_IsRefusedAndStoresNothing()
    {
        await SeedTenantsAsync();

        Func<Task> act = () => sut.CreateStorageLinkAsync(
            ours, theirEnv, StorageProvider.AwsS3, "bucket", "https://s3.example.com", "bucket", "eu-north-1",
            "AK", "SK", notes: null);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Environment not found.");

        (await CountLinksAsync()).Should().Be(0, "a refused link must not be half-written");
        (await CountStorageLinkSecretsAsync()).Should().Be(0, "credentials must not be vaulted for a refused link");
    }

    /// <summary>
    /// Another tenant's OpenStack connection is refused the same way. A link carrying it would
    /// later route our bucket calls through their egress and authenticate as their project.
    /// </summary>
    [Fact]
    public async Task CreateStorageLinkAsync_WithAnotherTenantsOpenStackConnection_IsRefusedAndStoresNothing()
    {
        await SeedTenantsAsync();
        Guid theirConnection = await SeedConnectionAsync(theirs, authUrl: "https://identity.example.com:5000/v3");

        Func<Task> act = () => sut.CreateStorageLinkAsync(
            ours, ourEnv, StorageProvider.CleuraS3, "bucket", "https://s3.example.com", "bucket", "Kna1",
            "AK", "SK", notes: null, openStackConnectionId: theirConnection);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("OpenStack connection not found.");

        (await CountLinksAsync()).Should().Be(0);
        (await CountStorageLinkSecretsAsync()).Should().Be(0);
    }

    // ──────── Provisioning a Cleura bucket ────────

    /// <summary>
    /// Provisioning creates a real bucket in a real project before it writes the link, so the
    /// environment has to be checked before Keystone is ever called — otherwise the refusal
    /// arrives after a bucket nobody can see has been made. Our own connection's identity
    /// endpoint is a listener here, and it must not be knocked on.
    /// </summary>
    [Fact]
    public async Task ProvisionCleuraS3BucketAsync_WithAnotherTenantsEnvironment_IsRefusedBeforeTheBucketIsCreated()
    {
        await SeedTenantsAsync();
        KnockCounter identity = Listen();
        Guid ourConnection = await SeedConnectionAsync(ours, authUrl: $"{identity.Url}/v3");
        await vaultService.SetOpenStackSecretAsync(ours, ourConnection, "OS_PASSWORD", "pw");

        Func<Task> act = () => sut.ProvisionCleuraS3BucketAsync(
            ours, theirEnv, ourConnection, "new-bucket", displayName: null, notes: null);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Environment not found.");

        identity.Count.Should().Be(0, "Keystone must not be asked to make a bucket for a link that will be refused");
        (await CountLinksAsync()).Should().Be(0);
    }

    // ──────── Using a link that carries a foreign connection ────────

    /// <summary>
    /// A link whose stored connection id is another tenant's — however it came to carry it — must
    /// not list through that connection. Our vault holds a password under that id here, which is
    /// the worst case: the Swift path would then authenticate against their identity endpoint
    /// through their proxy. Neither may be touched; the listing falls back to the link's own
    /// endpoint with its own stored keys, reached directly.
    /// </summary>
    [Fact]
    public async Task ListCleuraS3BucketsAsync_WhenTheLinksConnectionIsAnotherTenants_DoesNotUseItsEgressOrIdentity()
    {
        await SeedTenantsAsync();
        KnockCounter theirProxy = Listen();
        KnockCounter theirIdentity = Listen();
        KnockCounter ourEndpoint = Listen();

        Guid theirConnection = await SeedConnectionAsync(
            theirs, authUrl: $"{theirIdentity.Url}/v3", proxyUrl: $"socks5://127.0.0.1:{theirProxy.Port}");
        Guid linkId = await SeedCleuraLinkAsync(ourEndpoint.Url, theirConnection);
        await vaultService.SetOpenStackSecretAsync(ours, theirConnection, "OS_PASSWORD", "pw");

        await SwallowAsync(() => sut.ListCleuraS3BucketsAsync(ours, linkId));

        theirProxy.Count.Should().Be(0, "our bucket calls must never leave through another tenant's proxy");
        theirIdentity.Count.Should().Be(0, "and never authenticate against another tenant's project");
        (await ourEndpoint.WaitForKnockAsync()).Should().BeTrue(
            "the positive control: the listing did go out, directly, to the link's own endpoint");
    }

    /// <summary>
    /// The same for the S3 calls that build their transport from the link's connection — delete
    /// is one of six. With no password involved, only the egress lookup decides the route.
    /// </summary>
    [Fact]
    public async Task DeleteCleuraS3BucketAsync_WhenTheLinksConnectionIsAnotherTenants_DoesNotUseItsEgress()
    {
        await SeedTenantsAsync();
        KnockCounter theirProxy = Listen();
        KnockCounter ourEndpoint = Listen();

        Guid theirConnection = await SeedConnectionAsync(
            theirs, authUrl: "https://identity.example.com:5000/v3", proxyUrl: $"socks5://127.0.0.1:{theirProxy.Port}");
        Guid linkId = await SeedCleuraLinkAsync(ourEndpoint.Url, theirConnection);

        await SwallowAsync(() => sut.DeleteCleuraS3BucketAsync(ours, linkId));

        theirProxy.Count.Should().Be(0, "our bucket calls must never leave through another tenant's proxy");
        (await ourEndpoint.WaitForKnockAsync()).Should().BeTrue("the delete did go out, directly");
    }

    // ──────── Using a link that carries a foreign component ────────

    /// <summary>
    /// A MinIO link whose component id names another tenant's component must not be proxied
    /// through that tenant's cluster. Their kubeconfig points at one listener and ours at another;
    /// the call has to reach ours — found by the same tenant-scoped lookup older links without a
    /// component id already use — and never theirs.
    /// </summary>
    [Fact]
    public async Task ListS3BucketsAsync_WhenTheLinksComponentIsOnAnotherTenantsCluster_DoesNotUseThatClustersKubeconfig()
    {
        await SeedTenantsAsync();
        KnockCounter theirApiServer = Listen();
        KnockCounter ourApiServer = Listen();

        Guid theirComponent = await SeedMinioClusterAsync(theirs, theirEnv, theirApiServer.Url);
        await SeedMinioClusterAsync(ours, ourEnv, ourApiServer.Url);

        StorageLink link = new()
        {
            Id = Guid.NewGuid(),
            TenantId = ours,
            EnvironmentId = ourEnv,
            Provider = StorageProvider.MinIO,
            Name = "minio",
            Endpoint = "http://minio.minio-tenant.svc.cluster.local:80",
            Region = "us-east-1",
            ComponentId = theirComponent,
        };

        db.StorageLinks.Add(link);
        await db.SaveChangesAsync();
        await vaultService.SetStorageLinkSecretAsync(ours, link.Id, "ACCESS_KEY", "AK", default);
        await vaultService.SetStorageLinkSecretAsync(ours, link.Id, "SECRET_KEY", "SK", default);

        await SwallowAsync(() => sut.ListS3BucketsAsync(ours, link.Id));

        theirApiServer.Count.Should().Be(0, "another tenant's cluster credential must not carry our S3 calls");
        (await ourApiServer.WaitForKnockAsync()).Should().BeTrue(
            "the positive control: the call was proxied through our own cluster instead");
    }

    // ──────── Helpers ────────

    private async Task SeedTenantsAsync()
    {
        ours = Guid.NewGuid();
        theirs = Guid.NewGuid();
        ourEnv = await SeedTenantAsync(ours, "ours");
        theirEnv = await SeedTenantAsync(theirs, "theirs");
    }

    private async Task<Guid> SeedTenantAsync(Guid tenantId, string label)
    {
        Guid envId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        await db.SaveChangesAsync();
        await vaultService.InitializeVaultAsync(tenantId);

        return envId;
    }

    private async Task<Guid> SeedConnectionAsync(Guid tenantId, string authUrl, string? proxyUrl = null)
    {
        Guid id = Guid.NewGuid();

        db.OpenStackConnections.Add(new OpenStackConnection
        {
            Id = id,
            TenantId = tenantId,
            Name = "cleura",
            AuthUrl = authUrl,
            Region = "Kna1",
            Username = "user",
            ProjectId = "project",
            ProxyUrl = proxyUrl,
        });
        await db.SaveChangesAsync();

        return id;
    }

    private async Task<Guid> SeedCleuraLinkAsync(string endpoint, Guid openStackConnectionId)
    {
        StorageLink link = new()
        {
            Id = Guid.NewGuid(),
            TenantId = ours,
            EnvironmentId = ourEnv,
            Provider = StorageProvider.CleuraS3,
            Name = "bucket",
            Endpoint = endpoint,
            BucketName = "bucket",
            Region = "Kna1",
            OpenStackConnectionId = openStackConnectionId,
        };

        db.StorageLinks.Add(link);
        await db.SaveChangesAsync();
        await vaultService.SetStorageLinkSecretAsync(ours, link.Id, "ACCESS_KEY", "AK", default);
        await vaultService.SetStorageLinkSecretAsync(ours, link.Id, "SECRET_KEY", "SK", default);

        return link.Id;
    }

    /// <summary>
    /// A cluster with an installed MinIO in the namespace the link's endpoint names, whose
    /// kubeconfig points its API server at <paramref name="apiServerUrl"/>.
    /// </summary>
    private async Task<Guid> SeedMinioClusterAsync(Guid tenantId, Guid envId, string apiServerUrl)
    {
        Guid clusterId = Guid.NewGuid();
        Guid componentId = Guid.NewGuid();

        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"cluster-{clusterId:N}", ApiServerUrl = apiServerUrl,
        });
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = componentId, ClusterId = clusterId, Name = "minio", ComponentType = "Helm",
            Namespace = "minio-tenant", Status = ComponentStatus.Installed,
        });
        await db.SaveChangesAsync();

        string kubeconfig = TestKubeconfig.Valid.Replace("https://k8s.example.com", apiServerUrl);
        await testDb.SeedKubeconfigAsync(vaultService, tenantId, clusterId, kubeconfig);

        return componentId;
    }

    private async Task<int> CountLinksAsync()
    {
        using ApplicationDbContext read = testDb.CreateContext();

        return await read.StorageLinks.CountAsync();
    }

    private async Task<int> CountStorageLinkSecretsAsync()
    {
        using ApplicationDbContext read = testDb.CreateContext();

        return await read.Set<VaultSecret>().CountAsync(s => s.StorageLinkId != null);
    }

    private KnockCounter Listen()
    {
        KnockCounter listener = new();
        listeners.Add(listener);

        return listener;
    }

    /// <summary>
    /// The calls under test fail — every listener hangs up on whoever knocks — and what they
    /// throw is not the question; where they knocked is.
    /// </summary>
    private static async Task SwallowAsync(Func<Task> act)
    {
        try
        {
            await act();
        }
        catch (Exception)
        {
            // Expected: nothing on the other end speaks S3, SOCKS, Keystone or Kubernetes.
        }
    }

    /// <summary>
    /// A loopback port that counts every connection made to it and hangs up straight away. It
    /// stands in for a proxy, an identity endpoint, an S3 endpoint or an API server: the question
    /// each test asks is only whether traffic went there at all.
    ///
    /// <para>The count is taken before the hang-up, and the caller cannot finish its call until
    /// the hang-up arrives, so by the time a call under test returns every knock it made has been
    /// counted.</para>
    /// </summary>
    private sealed class KnockCounter : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private int count;

        public KnockCounter()
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        public int Port { get; }

        public string Url => $"http://127.0.0.1:{Port}";

        public int Count => Volatile.Read(ref count);

        /// <summary>
        /// Waits a bounded while for the first knock. Measured with a Stopwatch rather than the
        /// wall clock, because a laptop that sleeps mid-run moves the wall clock and not this.
        /// </summary>
        public async Task<bool> WaitForKnockAsync()
        {
            Stopwatch elapsed = Stopwatch.StartNew();

            while (Count == 0 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
            }

            return Count > 0;
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref count);
                    client.Client.LingerState = new LingerOption(true, 0);
                }
            }
            catch (Exception)
            {
                // Stopped, or the listener was disposed under us — either way the test is over.
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            stop.Dispose();
        }
    }
}
