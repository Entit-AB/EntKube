using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Connecting a Harbor to an image cache whose certificate comes from the site's own authority.
///
/// <para>Harbor checks the cache's certificate before it pulls anything, and an authority only
/// one site knows is one Harbor has never heard of. So before the usual two steps — an endpoint
/// and a project — Harbor has to be handed that authority's certificate. Harbor reads its
/// authorities when its pods start, which makes this a connection in two presses with an apply
/// between them, and the tests here walk that whole road against a stand-in Harbor that behaves
/// the way the real one was seen to: it refuses an endpoint it cannot reach.</para>
///
/// <para>What is pinned is what was only wired together, never decided: which secret the
/// certificate is filed under, which namespace it is written into, and what Harbor's chart is told.
/// Get any one of those wrong and Harbor starts fine and trusts nothing new.</para>
/// </summary>
public class HarborAuthorityHandoverTests : IDisposable
{
    private const string AuthorityPem = "-----BEGIN CERTIFICATE-----\nMIIBsite\n-----END CERTIFICATE-----\n";

    private static readonly ImageCacheSettings PublicCache =
        new("https://images.example.com", "entkube-pull", "pull-password");

    private static readonly ImageCacheSettings PrivateCache = PublicCache with { AuthorityPem = AuthorityPem };

    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly FakeHarbor harbor = new();
    private readonly HarborService sut;
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid componentId = Guid.NewGuid();
    private readonly HarborComponentConfig config;

    public HarborAuthorityHandoverTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        // One tenant with one cluster, and on it a Harbor that has been running for a while: it
        // has a public hostname in its chart values and an admin password in the vault.

        Data.Environment environment = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "prod" };
        Guid clusterId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ours", Slug = "ours" });
        db.Environments.Add(environment);
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environment.Id,
            Name = "cluster", ApiServerUrl = "https://k8s.example",
        });
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = componentId, ClusterId = clusterId, Name = "harbor", ComponentType = "HelmChart",
            HelmChartName = "harbor", ReleaseName = "harbor", Namespace = "registry",
            HelmValues = "externalURL: https://harbor.example.com\n",
        });

        config = new HarborComponentConfig
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ClusterComponentId = componentId,
            RegistryUrl = "https://harbor.example.com",
        };
        db.HarborComponentConfigs.Add(config);
        db.SaveChanges();

        TestDbContextFactory factory = new(connection);
        vault = new VaultService(
            factory,
            new VaultEncryptionService(Convert.FromBase64String(TestServices.TestRootKeyBase64)),
            TestServices.NoClusterAccess);

        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
        vault.SetComponentSecretAsync(tenantId, componentId, "HARBOR_ADMIN_PASSWORD", "admin-password")
            .GetAwaiter().GetResult();

        Mock<IHttpClientFactory> http = new();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(harbor, disposeHandler: false));

        sut = new HarborService(
            factory, vault, null!, null!, null!, new EntKube.Web.Modules.Api.CatalogApi(factory), http.Object);
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private string HelmValues() =>
        db.ClusterComponents.AsNoTracking().Single(c => c.Id == componentId).HelmValues ?? "";

    private VaultSecret? StoredAuthority() =>
        db.Set<VaultSecret>().AsNoTracking()
            .SingleOrDefault(s => s.ComponentId == componentId && s.Name == HarborImageCache.AuthorityKey);

    [Fact]
    public async Task The_first_press_hands_Harbor_the_authority_and_asks_nothing_of_Harbor_yet()
    {
        HarborImageCachePlan after = await sut.ConnectImageCacheAsync(tenantId, config, PrivateCache, isPublic: true);

        // The certificate is in the vault as one of Harbor's own secrets, set to be written into
        // Harbor's namespace under the one key Harbor's chart reads.

        VaultSecret? stored = StoredAuthority();
        stored.Should().NotBeNull();
        stored!.SyncToKubernetes.Should().BeTrue();
        stored.KubernetesSecretName.Should().Be("harbor-image-cache-ca");
        stored.KubernetesNamespace.Should().Be("registry", "that is where this Harbor runs, whatever the default is");
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "ca.crt")).Should().Be(AuthorityPem);

        // Harbor's chart is told where to read it — and keeps everything it was told before.

        YamlFormMerger.ExtractValue(HelmValues(), "caBundleSecretName").Should().Be("harbor-image-cache-ca");
        YamlFormMerger.ExtractValue(HelmValues(), "externalURL").Should().Be("https://harbor.example.com");

        // Nothing was created in Harbor: it could not have reached the cache yet.

        harbor.Requests.Should().NotContain(request => request.StartsWith("POST", StringComparison.Ordinal));

        after.GiveAuthority.Should().BeFalse();
        after.AuthorityAwaitsApply.Should().BeTrue();
        after.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task Pressing_again_before_Harbor_was_applied_says_that_it_has_to_be()
    {
        await sut.ConnectImageCacheAsync(tenantId, config, PrivateCache, isPublic: true);

        // Harbor has not restarted, so it still cannot check the cache's certificate, and answers
        // a new endpoint the way it does for any registry it cannot reach.
        harbor.TrustsTheCache = false;

        Func<Task> again = () => sut.ConnectImageCacheAsync(tenantId, config, PrivateCache, isPublic: true);

        (await again.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("applied").And.Contain("the registry is unhealthy");
    }

    [Fact]
    public async Task Once_Harbor_has_been_applied_the_second_press_finishes_the_connection()
    {
        await sut.ConnectImageCacheAsync(tenantId, config, PrivateCache, isPublic: true);
        harbor.TrustsTheCache = true;

        HarborImageCachePlan after = await sut.ConnectImageCacheAsync(tenantId, config, PrivateCache, isPublic: true);

        after.IsConnected.Should().BeTrue();
        after.AuthorityAwaitsApply.Should().BeFalse();
        harbor.Requests.Should().Contain("POST /api/v2.0/registries").And.Contain("POST /api/v2.0/projects");

        // The endpoint is created with certificate checking on. Trust was arranged; it was not waived.
        harbor.CreatedRegistry!["insecure"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_cache_with_a_certificate_everyone_trusts_is_connected_in_one_press_as_before()
    {
        harbor.TrustsTheCache = true;

        HarborImageCachePlan after = await sut.ConnectImageCacheAsync(tenantId, config, PublicCache, isPublic: true);

        after.IsConnected.Should().BeTrue();
        StoredAuthority().Should().BeNull();
        YamlFormMerger.ExtractValue(HelmValues(), "caBundleSecretName").Should().BeNull();
    }

    /// <summary>
    /// A Harbor that keeps a list of endpoints and projects, and — like the real one — will not
    /// take an endpoint it cannot reach.
    /// </summary>
    private sealed class FakeHarbor : HttpMessageHandler
    {
        private readonly JsonArray registries = [];
        private readonly JsonArray projects = [];

        public List<string> Requests { get; } = [];

        public bool TrustsTheCache { get; set; }

        public JsonNode? CreatedRegistry { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method} {path}");

            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);

            if (request.Method == HttpMethod.Get && path == "/api/v2.0/registries")
            {
                return Json(HttpStatusCode.OK, registries.ToJsonString());
            }

            if (request.Method == HttpMethod.Get && path == "/api/v2.0/projects")
            {
                return Json(HttpStatusCode.OK, projects.ToJsonString());
            }

            if (request.Method == HttpMethod.Post && path == "/api/v2.0/registries")
            {
                if (!TrustsTheCache)
                {
                    return Json(HttpStatusCode.BadRequest,
                        """{"errors":[{"code":"BAD_REQUEST","message":"the registry is unhealthy"}]}""");
                }

                CreatedRegistry = JsonNode.Parse(body)!;
                JsonNode listed = CreatedRegistry.DeepClone();
                listed["id"] = 7;
                listed["status"] = "healthy";
                registries.Add(listed);

                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("") };
            }

            if (request.Method == HttpMethod.Post && path == "/api/v2.0/projects")
            {
                JsonNode asked = JsonNode.Parse(body)!;
                projects.Add(new JsonObject
                {
                    ["name"] = asked["project_name"]!.GetValue<string>(),
                    ["registry_id"] = asked["registry_id"]?.GetValue<long>(),
                });

                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
