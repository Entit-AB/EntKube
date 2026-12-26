using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's storage through the API, so an agent can do what an operator does on the Storage tab
/// and on an app's page: see the tenant's storage links and what is bound to them, read and change a
/// bucket's CORS rules and policy, rotate a Cleura link's keys, register an AWS or Azure bucket, make
/// a Cleura or CubeFS bucket, delete links, and bind, unbind and sync an app — without ever being
/// handed a key.
///
/// <para>The story: one tenant has a production environment with a Kubernetes cluster that runs
/// CubeFS, and a lab environment. In production it keeps "media", a Cleura bucket made through its
/// OpenStack connection to Kna1, and "backups", a bucket on its CubeFS. In the lab it keeps
/// "archive", an AWS S3 bucket registered with its keys. The shop's web deployment is bound to media
/// through the Secret shop-storage; its worker is bound to nothing. A second tenant has an
/// environment, a cluster with a CubeFS of its own, an OpenStack connection, a Cleura link, a
/// deployment and a binding, which every route here must treat as though they do not exist.</para>
///
/// <para>Only the archive's keys are in the vault, and no cluster has a kubeconfig. So whatever
/// reaches the object store for media or backups ends with EntKube saying it has no keys for them,
/// and whatever reaches a Kubernetes cluster ends with it saying it has no way in. That is how the
/// tests know the request got all the way through the API's own checks and into the service, and
/// the archive's keys are what the answers are searched for.</para>
///
/// <para>The page's levels: reading is <c>storage:read</c> (Storage: View); CORS, policy, rotating
/// and an app's bindings are <c>storage:write</c> (Edit); creating and deleting links is
/// <c>storage:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class StorageApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid productionClusterId = Guid.NewGuid();
    private readonly Guid cubefsId = Guid.NewGuid();
    private readonly Guid minioComponentId = Guid.NewGuid();
    private readonly Guid kna1Id = Guid.NewGuid();
    private readonly Guid mediaId = Guid.NewGuid();
    private readonly Guid archiveId = Guid.NewGuid();
    private readonly Guid backupsId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid shopWebId = Guid.NewGuid();
    private readonly Guid shopWorkerId = Guid.NewGuid();
    private readonly Guid shopBindingId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerCubefsId = Guid.NewGuid();
    private readonly Guid strangerKna1Id = Guid.NewGuid();
    private readonly Guid strangerLinkId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerDeploymentId = Guid.NewGuid();
    private readonly Guid strangerBindingId = Guid.NewGuid();

    public StorageApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private string MediaBucket => $"media-{suffix}";

    /// <summary>The archive's keys, in the vault. No answer may ever carry either.</summary>
    private string ArchiveAccessKey => $"AKIAARCHIVE{suffix.ToUpperInvariant()}";

    private string ArchiveSecretKey => $"archive-secret-{suffix}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"ststranger-{suffix}", Slug = $"ststranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"stprod-{suffix}" },
            new Environment { Id = labId, TenantId = fixture.TokenTenantId, Name = $"stlab-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"sttheirs-{suffix}" });
        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"st-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"st-scust-{suffix}" });
        db.OpenStackConnections.AddRange(
            new OpenStackConnection
            {
                Id = kna1Id, TenantId = fixture.TokenTenantId, Name = $"kna1-{suffix}",
                AuthUrl = "https://identity.kna1.example.invalid:5000/v3", Region = "Kna1", Username = "shop",
            },
            new OpenStackConnection
            {
                Id = strangerKna1Id, TenantId = strangerTenantId, Name = $"theirs-kna1-{suffix}",
                AuthUrl = "https://identity.kna1.example.invalid:5000/v3", Region = "Kna1", Username = "theirs",
            });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Name = $"st-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"st-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.Apps.AddRange(
            new App { Id = shopId, CustomerId = customerId, Name = $"stshop-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"sttheirs-{suffix}" });
        db.SaveChanges();

        // Production runs CubeFS, and a MinIO that is not a CubeFS. The stranger's cluster runs a
        // CubeFS of its own.
        db.ClusterComponents.AddRange(
            new ClusterComponent
            {
                Id = cubefsId, ClusterId = productionClusterId, Name = "cubefs", ComponentType = "HelmChart",
                Status = ComponentStatus.Installed, Namespace = "cubefs-system",
            },
            new ClusterComponent
            {
                Id = minioComponentId, ClusterId = productionClusterId, Name = "minio", ComponentType = "HelmChart",
                Status = ComponentStatus.Installed, Namespace = "minio",
            },
            new ClusterComponent
            {
                Id = strangerCubefsId, ClusterId = strangerClusterId, Name = "cubefs", ComponentType = "HelmChart",
                Status = ComponentStatus.Installed, Namespace = "cubefs-system",
            });
        db.AppDeployments.AddRange(
            new AppDeployment
            {
                Id = shopWebId, AppId = shopId, Name = $"stshop-web-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shop-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = shopWorkerId, AppId = shopId, Name = $"stshop-worker-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shopw-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = strangerDeploymentId, AppId = strangerAppId, Name = $"sttheirs-web-{suffix}",
                EnvironmentId = strangerEnvironmentId, ClusterId = strangerClusterId,
                Namespace = $"theirs-{suffix}", Type = DeploymentType.Yaml,
            });
        db.SaveChanges();

        db.StorageLinks.AddRange(
            new StorageLink
            {
                Id = mediaId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId, Provider = StorageProvider.CleuraS3,
                Name = $"media-{suffix}", Endpoint = "https://s3-kna1.example.invalid:8080", BucketName = MediaBucket,
                Region = "Kna1", OpenStackConnectionId = kna1Id, Notes = "product images",
            },
            new StorageLink
            {
                Id = archiveId, TenantId = fixture.TokenTenantId, EnvironmentId = labId, Provider = StorageProvider.AwsS3,
                Name = $"archive-{suffix}", Endpoint = "https://s3.eu-north-1.amazonaws.com", BucketName = $"archive-{suffix}",
                Region = "eu-north-1",
            },
            new StorageLink
            {
                Id = backupsId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId, Provider = StorageProvider.CubeFS,
                Name = $"backups-{suffix}", Endpoint = "http://objectnode.cubefs-system.svc.cluster.local:17410",
                BucketName = $"backups-{suffix}", Region = "us-east-1", ComponentId = cubefsId,
            },
            new StorageLink
            {
                Id = strangerLinkId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Provider = StorageProvider.CleuraS3, Name = $"theirs-{suffix}", Endpoint = "https://s3-kna1.example.invalid:8080",
                BucketName = $"theirs-{suffix}", Region = "Kna1", OpenStackConnectionId = strangerKna1Id,
            });
        db.SaveChanges();

        db.StorageBindings.AddRange(
            new StorageBinding
            {
                Id = shopBindingId, StorageLinkId = mediaId, AppDeploymentId = shopWebId,
                KubernetesSecretName = "shop-storage", LastSyncedAt = DateTime.UtcNow.AddDays(-1),
            },
            new StorageBinding
            {
                Id = strangerBindingId, StorageLinkId = strangerLinkId, AppDeploymentId = strangerDeploymentId,
                KubernetesSecretName = "theirs-storage",
            });
        db.SaveChanges();

        // The archive's keys, as the Storage tab's form would have put them in the vault.
        using IServiceScope scope = fixture.Services.CreateScope();
        VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();
        vault.InitializeVaultAsync(fixture.TokenTenantId).GetAwaiter().GetResult();
        vault.SetStorageLinkSecretAsync(fixture.TokenTenantId, archiveId, "ACCESS_KEY", ArchiveAccessKey).GetAwaiter().GetResult();
        vault.SetStorageLinkSecretAsync(fixture.TokenTenantId, archiveId, "SECRET_KEY", ArchiveSecretKey).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Guid[] environments = [productionId, labId, strangerEnvironmentId];
        Guid[] deployments = [shopWebId, shopWorkerId, strangerDeploymentId];

        using ApplicationDbContext db = Db();
        List<Guid> links = [.. db.StorageLinks.Where(l => environments.Contains(l.EnvironmentId)).Select(l => l.Id)];

        db.VaultSecrets.RemoveRange(db.VaultSecrets.Where(s => s.StorageLinkId != null && links.Contains(s.StorageLinkId.Value)));
        db.StorageBindings.RemoveRange(db.StorageBindings.Where(
            b => links.Contains(b.StorageLinkId) || (b.AppDeploymentId != null && deployments.Contains(b.AppDeploymentId.Value))));
        db.CnpgClusters.RemoveRange(db.CnpgClusters.Where(c => c.KubernetesClusterId == productionClusterId));
        db.SaveChanges();
        db.StorageLinks.RemoveRange(db.StorageLinks.Where(l => links.Contains(l.Id)));
        db.SaveChanges();
        db.ClusterComponents.RemoveRange(db.ClusterComponents.Where(c => c.ClusterId == productionClusterId || c.ClusterId == strangerClusterId));
        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => deployments.Contains(d.Id)));
        db.SaveChanges();
        db.Apps.RemoveRange(db.Apps.Where(a => a.Id == shopId || a.Id == strangerAppId));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => c.Id == productionClusterId || c.Id == strangerClusterId));
        db.OpenStackConnections.RemoveRange(db.OpenStackConnections.Where(c => c.Id == kna1Id || c.Id == strangerKna1Id));
        db.SaveChanges();
        db.Customers.RemoveRange(db.Customers.Where(c => c.Id == customerId || c.Id == strangerCustomerId));
        db.Environments.RemoveRange(db.Environments.Where(e => environments.Contains(e.Id)));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 || body[0] is not ('{' or '[') ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    private static JsonElement Named(JsonElement array, string name) =>
        array.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);

    /// <summary>Every property name anywhere in an answer, so one called "secretKey" cannot hide in a nested object.</summary>
    private static IEnumerable<string> PropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                yield return property.Name;

                foreach (string inner in PropertyNames(property.Value))
                {
                    yield return inner;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                foreach (string inner in PropertyNames(item))
                {
                    yield return inner;
                }
            }
        }
    }

    /// <summary>A property whose name says it carries a credential: an access key, a secret key, a password.</summary>
    private static bool NamesACredential(string name) =>
        name.Contains("accesskey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secretkey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase);

    private StorageLink? Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.StorageLinks.AsNoTracking().SingleOrDefault(l => l.Id == id);
    }

    private StorageBinding? StoredBinding(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.StorageBindings.AsNoTracking().SingleOrDefault(b => b.Id == id);
    }

    private int LinksNamed(string name)
    {
        using ApplicationDbContext db = Db();
        return db.StorageLinks.Count(l => l.Name == name);
    }

    private int BindingsOf(Guid deploymentId)
    {
        using ApplicationDbContext db = Db();
        return db.StorageBindings.Count(b => b.AppDeploymentId == deploymentId);
    }

    private List<string> VaultKeysOf(Guid linkId)
    {
        using ApplicationDbContext db = Db();
        return [.. db.VaultSecrets.Where(s => s.StorageLinkId == linkId).Select(s => s.Name).OrderBy(n => n)];
    }

    /// <summary>A link seeded for one test: a Cleura link, with or without its OpenStack connection.</summary>
    private Guid SeedCleuraLink(string name, bool withConnection)
    {
        Guid id = Guid.NewGuid();

        using ApplicationDbContext db = Db();
        db.StorageLinks.Add(new StorageLink
        {
            Id = id, TenantId = fixture.TokenTenantId, EnvironmentId = productionId, Provider = StorageProvider.CleuraS3,
            Name = $"{name}-{suffix}", BucketName = $"{name}-{suffix}", Region = "Kna1",
            OpenStackConnectionId = withConnection ? kna1Id : null,
        });
        db.SaveChanges();

        return id;
    }

    /// <summary>
    /// An external link body; <paramref name="field"/> set to <paramref name="value"/> when given,
    /// the rest an AWS bucket in the lab with its keys.
    /// </summary>
    private string LinkBody(string? field = null, object? value = null, Guid? environmentId = null)
    {
        Dictionary<string, object?> body = new()
        {
            ["environmentId"] = environmentId ?? labId,
            ["provider"] = "AwsS3",
            ["name"] = $"fresh-{suffix}",
            ["endpoint"] = "https://s3.eu-north-1.amazonaws.com",
            ["bucketName"] = $"fresh-{suffix}",
            ["region"] = "eu-north-1",
            ["accessKey"] = $"AKIAFRESH{suffix.ToUpperInvariant()}",
            ["secretKey"] = $"fresh-secret-{suffix}",
            ["notes"] = "registered by an agent",
        };

        if (field is not null)
        {
            body[field] = value;
        }

        return JsonSerializer.Serialize(body);
    }

    private string CleuraBody(string? bucketName = null, Guid? environmentId = null, Guid? openStackConnectionId = null) =>
        JsonSerializer.Serialize(new
        {
            environmentId = environmentId ?? productionId,
            openStackConnectionId = openStackConnectionId ?? kna1Id,
            bucketName = bucketName ?? $"fresh-{suffix}",
            name = $"fresh-{suffix}",
        });

    private string CubeFsBody(string? field = null, object? value = null, Guid? componentId = null, Guid? environmentId = null)
    {
        Dictionary<string, object?> body = new()
        {
            ["environmentId"] = environmentId ?? productionId,
            ["componentId"] = componentId ?? cubefsId,
            ["bucketName"] = $"fresh-{suffix}",
            ["name"] = $"fresh-{suffix}",
            ["endpoint"] = "http://objectnode.cubefs-system.svc.cluster.local:17410",
            ["accessKey"] = "AKCUBEFSFRESH001",
            ["secretKey"] = "cubefs-fresh-secret-0123456789ab",
        };

        if (field is not null)
        {
            body[field] = value;
        }

        return JsonSerializer.Serialize(body);
    }

    private string BindingBody(Guid? storageLinkId = null, string? secretName = "worker-storage") =>
        JsonSerializer.Serialize(new { storageLinkId = storageLinkId ?? archiveId, secretName });

    private const string GoodCors =
        """{"rules":[{"allowedOrigins":["https://shop.example.com","https://*.example.com"],"allowedMethods":["GET","PUT"],"allowedHeaders":["*"],"maxAgeSeconds":3600}]}""";

    // ── Reading ──

    [Fact]
    public async Task ListStorageLinks_ShowsTheTenantsLinks_InOneEnvironmentWhenAsked_AndNoStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/storage-links", StorageScope.Read);
        (HttpStatusCode inProduction, JsonElement production, _) =
            await CallAsync("GET", $"/api/v1/storage-links?environmentId={productionId}", StorageScope.Read);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement links = body.GetProperty("links");
        links.EnumerateArray().Select(l => l.GetProperty("id").GetGuid()).Should().Contain([mediaId, archiveId, backupsId])
            .And.NotContain(strangerLinkId);

        JsonElement media = Named(links, $"media-{suffix}");
        media.GetProperty("provider").GetString().Should().Be("CleuraS3");
        media.GetProperty("bucketName").GetString().Should().Be(MediaBucket);
        media.GetProperty("region").GetString().Should().Be("Kna1");
        media.GetProperty("openStackConnectionId").GetGuid().Should().Be(kna1Id);
        media.GetProperty("environmentName").GetString().Should().Be($"stprod-{suffix}");
        media.GetProperty("notes").GetString().Should().Be("product images");
        media.GetProperty("bindingCount").GetInt32().Should().Be(1);
        Named(links, $"backups-{suffix}").GetProperty("componentId").GetGuid().Should().Be(cubefsId);

        inProduction.Should().Be(HttpStatusCode.OK);
        production.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("id").GetGuid())
            .Should().Contain([mediaId, backupsId]).And.NotContain(archiveId);
    }

    [Fact]
    public async Task GetStorageLink_ShowsTheAppsBoundToIt_AndNotAStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/storage-links/{mediaId}", StorageScope.Read);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/storage-links/{strangerLinkId}", StorageScope.Read);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("link").GetProperty("id").GetGuid().Should().Be(mediaId);

        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("deploymentId").GetGuid().Should().Be(shopWebId);
        binding.GetProperty("deploymentName").GetString().Should().Be($"stshop-web-{suffix}");
        binding.GetProperty("appName").GetString().Should().Be($"stshop-{suffix}");
        binding.GetProperty("namespace").GetString().Should().Be($"shop-{suffix}");
        binding.GetProperty("secretName").GetString().Should().Be("shop-storage");
        binding.GetProperty("lastSyncedAt").ValueKind.Should().Be(JsonValueKind.String);

        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListStorageBindings_ShowsWhatTheDeploymentIsBoundTo_AndNotAStrangersDeployment()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopWebId}/storage-bindings", StorageScope.Read);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/deployments/{strangerDeploymentId}/storage-bindings", StorageScope.Read);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("storageLinkId").GetGuid().Should().Be(mediaId);
        binding.GetProperty("storageLinkName").GetString().Should().Be($"media-{suffix}");
        binding.GetProperty("secretName").GetString().Should().Be("shop-storage");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// What the object store says of a link: its buckets, CORS rules and policy. Only where EntKube
    /// manages the bucket (Cleura, CubeFS, MinIO) — an AWS or Azure link is a clash, not a failure.
    /// Media's and backups' keys are not in the vault, so asking reaches the service and comes back
    /// with why it could not be answered.
    /// </summary>
    [Theory]
    [InlineData("buckets")]
    [InlineData("cors")]
    [InlineData("policy")]
    public async Task ReadingTheObjectStore_OnlyWhereEntKubeManagesTheBucket_AndSaysWhyItCouldNotBeRead(string what)
    {
        (HttpStatusCode aws, _, string awsRaw) = await CallAsync("GET", $"/api/v1/storage-links/{archiveId}/{what}", StorageScope.Read);
        (HttpStatusCode theirs, _, _) = await CallAsync("GET", $"/api/v1/storage-links/{strangerLinkId}/{what}", StorageScope.Read);
        (HttpStatusCode cleura, _, string cleuraRaw) = await CallAsync("GET", $"/api/v1/storage-links/{mediaId}/{what}", StorageScope.Read);
        (HttpStatusCode cubefs, _, string cubefsRaw) = await CallAsync("GET", $"/api/v1/storage-links/{backupsId}/{what}", StorageScope.Read);

        aws.Should().Be(HttpStatusCode.Conflict, awsRaw);
        awsRaw.Should().Contain("AwsS3");
        theirs.Should().Be(HttpStatusCode.NotFound);
        cleura.Should().Be(HttpStatusCode.UnprocessableEntity, cleuraRaw);
        cleuraRaw.Should().Contain("vault");
        cubefs.Should().Be(HttpStatusCode.UnprocessableEntity, cubefsRaw);
        cubefsRaw.Should().Contain("vault");
    }

    /// <summary>
    /// A row on one of the tenant's own deployments that names another tenant's link. The tenant has
    /// no claim to it, so the row is neither listed nor reached: syncing it would write a stranger's
    /// keys into the tenant's namespace.
    /// </summary>
    [Fact]
    public async Task ARowOnTheTenantsDeploymentThatNamesAStrangersLink_IsNeitherListedNorReached()
    {
        Guid strayId = Guid.NewGuid();

        using (ApplicationDbContext db = Db())
        {
            db.StorageBindings.Add(new StorageBinding
            {
                Id = strayId, StorageLinkId = strangerLinkId, AppDeploymentId = shopWorkerId, KubernetesSecretName = "stray-storage",
            });
            db.SaveChanges();
        }

        (HttpStatusCode listed, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopWorkerId}/storage-bindings", StorageScope.Read);
        (HttpStatusCode removed, _, string removedRaw) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWorkerId}/storage-bindings/{strayId}", StorageScope.Write);
        (HttpStatusCode synced, _, string syncedRaw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerId}/storage-bindings/{strayId}/sync", StorageScope.Write);

        listed.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("bindings").GetArrayLength().Should().Be(0);
        raw.Should().NotContain("stray-storage");
        removed.Should().Be(HttpStatusCode.NotFound, removedRaw);
        synced.Should().Be(HttpStatusCode.NotFound, syncedRaw);
        StoredBinding(strayId).Should().NotBeNull();
    }

    /// <summary>
    /// The other way round: a row binding one of the tenant's links to another tenant's deployment.
    /// The link is the tenant's, but the deployment, its namespace and its app are not theirs to see.
    /// </summary>
    [Fact]
    public async Task ARowBindingTheTenantsLinkToAStrangersDeployment_IsNotShownOnTheLink()
    {
        using (ApplicationDbContext db = Db())
        {
            db.StorageBindings.Add(new StorageBinding
            {
                Id = Guid.NewGuid(), StorageLinkId = mediaId, AppDeploymentId = strangerDeploymentId,
                KubernetesSecretName = "stray-theirs-storage",
            });
            db.SaveChanges();
        }

        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/storage-links/{mediaId}", StorageScope.Read);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("id").GetGuid()).Should().Equal([shopBindingId]);
        raw.Should().NotContain("stray-theirs-storage").And.NotContain($"sttheirs-web-{suffix}");
    }

    /// <summary>
    /// The rule above every other: no answer, anywhere, carries a key. Not the archive's, which are in
    /// the vault, nor the ones a caller just handed over, nor a property merely named for one.
    /// </summary>
    [Fact]
    public async Task NoAnswerEverCarriesAKey()
    {
        List<(HttpStatusCode Status, JsonElement Body, string Raw)> answers =
        [
            await CallAsync("GET", "/api/v1/storage-links", StorageScope.Read),
            await CallAsync("GET", $"/api/v1/storage-links/{archiveId}", StorageScope.Read),
            await CallAsync("GET", $"/api/v1/storage-links/{archiveId}/buckets", StorageScope.Read),
            await CallAsync("GET", $"/api/v1/deployments/{shopWebId}/storage-bindings", StorageScope.Read),
            await CallAsync("POST", $"/api/v1/deployments/{shopWorkerId}/storage-bindings", StorageScope.Write, BindingBody()),
            await CallAsync("POST", $"/api/v1/deployments/{shopWorkerId}/storage-bindings/{Guid.NewGuid()}/sync", StorageScope.Write),
            await CallAsync("POST", "/api/v1/storage-links", StorageScope.Manage, LinkBody()),
            await CallAsync("POST", "/api/v1/storage-links/cubefs-buckets", StorageScope.Manage, CubeFsBody()),
        ];

        answers[4].Status.Should().Be(HttpStatusCode.OK, answers[4].Raw);
        answers[6].Status.Should().Be(HttpStatusCode.OK, answers[6].Raw);

        foreach ((HttpStatusCode status, JsonElement body, string raw) in answers)
        {
            PropertyNames(body).Should().NotContain(n => NamesACredential(n), raw);
            raw.Should().NotContain(ArchiveAccessKey).And.NotContain(ArchiveSecretKey)
                .And.NotContain($"AKIAFRESH{suffix.ToUpperInvariant()}").And.NotContain($"fresh-secret-{suffix}")
                .And.NotContain("AKCUBEFSFRESH001").And.NotContain("cubefs-fresh-secret");
        }
    }

    // ── CORS and policy ──

    /// <summary>
    /// What the page's CORS form would not send, each named by the field to change: an origin that is
    /// not a web origin, a method S3 does not take for CORS, a header that is not one, an age browsers
    /// would ignore.
    /// </summary>
    [Theory]
    [InlineData("rules", """{}""")]
    [InlineData("allowedOrigins", """{"rules":[{"allowedOrigins":[]}]}""")]
    [InlineData("allowedOrigins", """{"rules":[{"allowedOrigins":["shop.example.com"]}]}""")]
    [InlineData("allowedOrigins", """{"rules":[{"allowedOrigins":["ftp://shop.example.com"]}]}""")]
    [InlineData("allowedOrigins", """{"rules":[{"allowedOrigins":["https://shop.example.com/app"]}]}""")]
    [InlineData("allowedOrigins", """{"rules":[{"allowedOrigins":["https://shop.example.com\nX-Injected: 1"]}]}""")]
    [InlineData("allowedMethods", """{"rules":[{"allowedOrigins":["*"],"allowedMethods":["PATCH"]}]}""")]
    [InlineData("allowedMethods", """{"rules":[{"allowedOrigins":["*"],"allowedMethods":["OPTIONS"]}]}""")]
    [InlineData("allowedMethods", """{"rules":[{"allowedOrigins":["*"],"allowedMethods":[]}]}""")]
    [InlineData("allowedHeaders", """{"rules":[{"allowedOrigins":["*"],"allowedHeaders":["X Bad"]}]}""")]
    [InlineData("maxAgeSeconds", """{"rules":[{"allowedOrigins":["*"],"maxAgeSeconds":-1}]}""")]
    [InlineData("maxAgeSeconds", """{"rules":[{"allowedOrigins":["*"],"maxAgeSeconds":86401}]}""")]
    public async Task SetStorageCors_RefusesWhatThePageWouldNotSend(string field, string body)
    {
        (HttpStatusCode status, _, string raw) =
            await CallAsync("PUT", $"/api/v1/storage-links/{mediaId}/cors", StorageScope.Write, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(field);
    }

    [Fact]
    public async Task SetStorageCors_OnABucketEntKubeManages_ReachesTheStore_AndNotAStrangersOrAnAwsOne()
    {
        (HttpStatusCode theirs, _, _) = await CallAsync("PUT", $"/api/v1/storage-links/{strangerLinkId}/cors", StorageScope.Write, GoodCors);
        (HttpStatusCode aws, _, string awsRaw) = await CallAsync("PUT", $"/api/v1/storage-links/{archiveId}/cors", StorageScope.Write, GoodCors);
        (HttpStatusCode reached, _, string raw) = await CallAsync("PUT", $"/api/v1/storage-links/{mediaId}/cors", StorageScope.Write, GoodCors);
        (HttpStatusCode removing, _, string removingRaw) =
            await CallAsync("PUT", $"/api/v1/storage-links/{mediaId}/cors", StorageScope.Write, """{"rules":[]}""");

        theirs.Should().Be(HttpStatusCode.NotFound);
        aws.Should().Be(HttpStatusCode.Conflict, awsRaw);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("vault");
        removing.Should().Be(HttpStatusCode.UnprocessableEntity, removingRaw);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("\"a string\"")]
    [InlineData("42")]
    [InlineData("{\"Version\": ")]
    public async Task SetStoragePolicy_RefusesAPolicyThatIsNotAJsonObject(string policy)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "PUT", $"/api/v1/storage-links/{mediaId}/policy", StorageScope.Write, JsonSerializer.Serialize(new { policy }));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain("policy");
    }

    [Fact]
    public async Task SetStoragePolicy_OnABucketEntKubeManages_ReachesTheStore_AndNotAStrangersOrAnAwsOne()
    {
        string policy = JsonSerializer.Serialize(new { policy = """{"Version":"2012-10-17","Statement":[]}""" });

        (HttpStatusCode theirs, _, _) = await CallAsync("PUT", $"/api/v1/storage-links/{strangerLinkId}/policy", StorageScope.Write, policy);
        (HttpStatusCode aws, _, string awsRaw) = await CallAsync("PUT", $"/api/v1/storage-links/{archiveId}/policy", StorageScope.Write, policy);
        (HttpStatusCode reached, _, string raw) = await CallAsync("PUT", $"/api/v1/storage-links/{mediaId}/policy", StorageScope.Write, policy);
        (HttpStatusCode removing, _, string removingRaw) =
            await CallAsync("PUT", $"/api/v1/storage-links/{mediaId}/policy", StorageScope.Write, """{"policy":null}""");

        theirs.Should().Be(HttpStatusCode.NotFound);
        aws.Should().Be(HttpStatusCode.Conflict, awsRaw);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("vault");
        removing.Should().Be(HttpStatusCode.UnprocessableEntity, removingRaw);
    }

    // ── Rotating ──

    [Fact]
    public async Task RotateStorageCredentials_OnlyForACleuraLinkWithItsConnection_ThenReachesOpenStack()
    {
        Guid loose = SeedCleuraLink("loose", withConnection: false);

        (HttpStatusCode aws, _, string awsRaw) =
            await CallAsync("POST", $"/api/v1/storage-links/{archiveId}/rotate-credentials", StorageScope.Write);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/storage-links/{strangerLinkId}/rotate-credentials", StorageScope.Write);
        (HttpStatusCode noConnection, _, string noConnectionRaw) =
            await CallAsync("POST", $"/api/v1/storage-links/{loose}/rotate-credentials", StorageScope.Write);
        (HttpStatusCode reached, _, string raw) =
            await CallAsync("POST", $"/api/v1/storage-links/{mediaId}/rotate-credentials", StorageScope.Write);

        // The AWS link has no OpenStack connection either, and that refusal names "Cleura" too, so
        // the provider's own refusal is told apart by its words: an AWS link's keys are not EntKube's.
        aws.Should().Be(HttpStatusCode.Conflict, awsRaw);
        awsRaw.Should().Contain("Only a Cleura S3 link's keys are rotated here");
        theirs.Should().Be(HttpStatusCode.NotFound);
        noConnection.Should().Be(HttpStatusCode.Conflict, noConnectionRaw);
        noConnectionRaw.Should().Contain("OpenStack connection");
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("OpenStack password");
    }

    // ── Bindings ──

    [Theory]
    [InlineData("Worker Storage")]
    [InlineData("worker_storage")]
    [InlineData("-worker")]
    [InlineData("worker.")]
    public async Task AddStorageBinding_RefusesASecretNameKubernetesWouldNotTake(string secretName)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerId}/storage-bindings", StorageScope.Write, BindingBody(secretName: secretName));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain("secretName");
        BindingsOf(shopWorkerId).Should().Be(0);
    }

    [Fact]
    public async Task AddStorageBinding_NeedsTheTenantsDeploymentAndLink()
    {
        (HttpStatusCode theirDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/storage-bindings", StorageScope.Write, BindingBody());
        (HttpStatusCode theirLink, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerId}/storage-bindings", StorageScope.Write, BindingBody(storageLinkId: strangerLinkId));

        theirDeployment.Should().Be(HttpStatusCode.NotFound);
        theirLink.Should().Be(HttpStatusCode.NotFound);
        BindingsOf(shopWorkerId).Should().Be(0);
        BindingsOf(strangerDeploymentId).Should().Be(1);
    }

    /// <summary>
    /// Two storage bindings of one deployment writing one Secret would overwrite each other's
    /// STORAGE_* keys, and the same link bound twice would write the same keys twice.
    /// </summary>
    [Fact]
    public async Task AddStorageBinding_RefusesTheSameLinkTwice_AndASecretAnotherStorageBindingWrites()
    {
        (HttpStatusCode twice, _, string twiceRaw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWebId}/storage-bindings", StorageScope.Write,
            BindingBody(storageLinkId: mediaId, secretName: "media-again"));
        (HttpStatusCode sameSecret, _, string sameSecretRaw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWebId}/storage-bindings", StorageScope.Write,
            BindingBody(storageLinkId: archiveId, secretName: "shop-storage"));

        twice.Should().Be(HttpStatusCode.Conflict, twiceRaw);
        sameSecret.Should().Be(HttpStatusCode.Conflict, sameSecretRaw);
        sameSecretRaw.Should().Contain("shop-storage");
        BindingsOf(shopWebId).Should().Be(1);
    }

    [Fact]
    public async Task AddStorageBinding_BindsALinkToADeployment_InTheStorageSecretWhenNoneIsNamed()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerId}/storage-bindings", StorageScope.Write, BindingBody(secretName: null));

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("storageLinkId").GetGuid().Should().Be(archiveId);
        body.GetProperty("deploymentId").GetGuid().Should().Be(shopWorkerId);
        body.GetProperty("namespace").GetString().Should().Be($"shopw-{suffix}");
        body.GetProperty("secretName").GetString().Should().Be("storage");
        body.GetProperty("lastSyncedAt").ValueKind.Should().Be(JsonValueKind.Null, "binding records it; syncing delivers it");
        StoredBinding(body.GetProperty("id").GetGuid())!.KubernetesSecretName.Should().Be("storage");
    }

    [Fact]
    public async Task RemoveStorageBinding_OnlyThroughItsDeployment_AndNotAStrangers_AndKeptWhileItsKeysCannotComeOut()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWorkerId}/storage-bindings/{shopBindingId}", StorageScope.Write);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{strangerDeploymentId}/storage-bindings/{strangerBindingId}", StorageScope.Write);
        (HttpStatusCode kept, _, string raw) = await CallAsync(
            "DELETE", $"/api/v1/deployments/{shopWebId}/storage-bindings/{shopBindingId}", StorageScope.Write);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        StoredBinding(strangerBindingId).Should().NotBeNull();

        // This host holds no kubeconfig for the deployment's cluster, so the keys cannot be taken
        // out of its Secret: the binding is kept, and the answer says why. The binding coming out
        // once they do is StorageThroughTheApiTests', where a cluster answers.
        kept.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("the binding is kept");
        StoredBinding(shopBindingId).Should().NotBeNull();
    }

    [Fact]
    public async Task SyncStorageBinding_OnlyThroughItsDeployment_ThenReachesTheService()
    {
        (HttpStatusCode wrongDeployment, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWorkerId}/storage-bindings/{shopBindingId}/sync", StorageScope.Write);
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "POST", $"/api/v1/deployments/{strangerDeploymentId}/storage-bindings/{strangerBindingId}/sync", StorageScope.Write);
        (HttpStatusCode reached, _, string raw) = await CallAsync(
            "POST", $"/api/v1/deployments/{shopWebId}/storage-bindings/{shopBindingId}/sync", StorageScope.Write);

        wrongDeployment.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("vault");
    }

    // ── Creating links ──

    /// <summary>What the Storage tab's form would not offer for an AWS or Azure link, each named by its field.</summary>
    [Theory]
    [InlineData("name", "")]
    [InlineData("name", "two\nlines")]
    [InlineData("endpoint", "s3.eu-north-1.amazonaws.com")]
    [InlineData("endpoint", "ftp://s3.eu-north-1.amazonaws.com")]
    [InlineData("bucketName", "Fresh_Bucket")]
    [InlineData("bucketName", "ab")]
    [InlineData("bucketName", "fresh..bucket")]
    [InlineData("region", "eu north 1")]
    [InlineData("secretKey", null)]
    [InlineData("provider", "S3")]
    [InlineData("provider", null)]
    public async Task CreateStorageLink_RefusesWhatThePageWouldNotOffer(string field, string? value)
    {
        (HttpStatusCode status, _, string raw) =
            await CallAsync("POST", "/api/v1/storage-links", StorageScope.Manage, LinkBody(field, value));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(field);
        LinksNamed($"fresh-{suffix}").Should().Be(0);
    }

    /// <summary>
    /// A Cleura or CubeFS bucket is made, not registered: each has a route of its own. MinIO is
    /// retired, and is not registered through the API at all.
    /// </summary>
    [Theory]
    [InlineData("CleuraS3", "cleura-buckets")]
    [InlineData("CubeFS", "cubefs-buckets")]
    [InlineData("MinIO", "retired")]
    public async Task CreateStorageLink_RefusesAProviderThatIsMadeElsewhere_OrRetired(string provider, string pointer)
    {
        (HttpStatusCode status, _, string raw) =
            await CallAsync("POST", "/api/v1/storage-links", StorageScope.Manage, LinkBody("provider", provider));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(pointer);
        LinksNamed($"fresh-{suffix}").Should().Be(0);
    }

    [Fact]
    public async Task CreateStorageLink_InTheTenantsEnvironment_KeepsTheKeysInTheVault()
    {
        (HttpStatusCode theirs, _, _) = await CallAsync(
            "POST", "/api/v1/storage-links", StorageScope.Manage, LinkBody(environmentId: strangerEnvironmentId));
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync(
            "POST", "/api/v1/storage-links", StorageScope.Manage, LinkBody("provider", "AzureStorage"));

        theirs.Should().Be(HttpStatusCode.NotFound);
        LinksNamed($"fresh-{suffix}").Should().Be(1, raw);

        status.Should().Be(HttpStatusCode.OK, raw);
        Guid id = body.GetProperty("id").GetGuid();
        body.GetProperty("provider").GetString().Should().Be("AzureStorage");
        body.GetProperty("environmentId").GetGuid().Should().Be(labId);
        body.GetProperty("bucketName").GetString().Should().Be($"fresh-{suffix}");
        VaultKeysOf(id).Should().Equal(["ACCESS_KEY", "SECRET_KEY"]);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("Fresh")]
    [InlineData("fresh_bucket")]
    [InlineData("-fresh")]
    [InlineData("fresh..bucket")]
    [InlineData("192.168.10.12")]
    [InlineData("a-bucket-name-that-is-far-too-long-for-s3-to-take-it-at-all-wxyz")]
    public async Task CreateCleuraBucket_RefusesABucketNameS3WouldNotTake(string bucketName)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", "/api/v1/storage-links/cleura-buckets", StorageScope.Manage, CleuraBody(bucketName: bucketName));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain("bucketName");
    }

    [Fact]
    public async Task CreateCleuraBucket_NeedsTheTenantsEnvironmentAndConnection_AndABucketNotLinkedYet_ThenReachesOpenStack()
    {
        string url = "/api/v1/storage-links/cleura-buckets";

        (HttpStatusCode theirEnvironment, _, _) = await CallAsync("POST", url, StorageScope.Manage, CleuraBody(environmentId: strangerEnvironmentId));
        (HttpStatusCode theirConnection, _, _) = await CallAsync("POST", url, StorageScope.Manage, CleuraBody(openStackConnectionId: strangerKna1Id));
        (HttpStatusCode linked, _, string linkedRaw) = await CallAsync("POST", url, StorageScope.Manage, CleuraBody(bucketName: MediaBucket));
        (HttpStatusCode reached, _, string raw) = await CallAsync("POST", url, StorageScope.Manage, CleuraBody());

        theirEnvironment.Should().Be(HttpStatusCode.NotFound);
        theirConnection.Should().Be(HttpStatusCode.NotFound);
        linked.Should().Be(HttpStatusCode.Conflict, linkedRaw);
        linkedRaw.Should().Contain(MediaBucket);
        reached.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("OpenStack password");
        LinksNamed($"fresh-{suffix}").Should().Be(0, "a bucket that could not be made leaves nothing");
    }

    /// <summary>
    /// The CubeFS form needs the bucket, the object gateway and a CubeFS user's keys. The gateway is
    /// a Service inside the cluster, in the CubeFS's own namespace: a URL anywhere else would have
    /// EntKube itself send the keys there.
    /// </summary>
    [Theory]
    [InlineData("accessKey", null)]
    [InlineData("secretKey", "")]
    [InlineData("endpoint", null)]
    [InlineData("endpoint", "https://s3.example.com")]
    [InlineData("endpoint", "http://objectnode.elsewhere.svc.cluster.local:17410")]
    [InlineData("bucketName", "Fresh_Bucket")]
    public async Task CreateCubeFsBucket_RefusesWhatThePageWouldNotSend(string field, string? value)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync(
            "POST", "/api/v1/storage-links/cubefs-buckets", StorageScope.Manage, CubeFsBody(field, value));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().Contain(field);
        LinksNamed($"fresh-{suffix}").Should().Be(0);
    }

    [Fact]
    public async Task CreateCubeFsBucket_NeedsTheTenantsCubeFs_ThenAWayIntoItsCluster()
    {
        string url = "/api/v1/storage-links/cubefs-buckets";

        (HttpStatusCode theirs, _, _) = await CallAsync("POST", url, StorageScope.Manage, CubeFsBody(componentId: strangerCubefsId));
        (HttpStatusCode notCubeFs, _, _) = await CallAsync("POST", url, StorageScope.Manage, CubeFsBody(componentId: minioComponentId));
        (HttpStatusCode theirEnvironment, _, _) =
            await CallAsync("POST", url, StorageScope.Manage, CubeFsBody(environmentId: strangerEnvironmentId));
        (HttpStatusCode noWayIn, _, string raw) = await CallAsync("POST", url, StorageScope.Manage, CubeFsBody());

        theirs.Should().Be(HttpStatusCode.NotFound);
        notCubeFs.Should().Be(HttpStatusCode.NotFound);
        theirEnvironment.Should().Be(HttpStatusCode.NotFound);
        noWayIn.Should().Be(HttpStatusCode.Conflict, raw);
        raw.Should().Contain("kubeconfig");
        LinksNamed($"fresh-{suffix}").Should().Be(0, "nothing is recorded before the bucket can be made");
    }

    // ── Deleting ──

    [Fact]
    public async Task DeleteStorageLink_RefusesALinkAppsAreBoundTo_AndNotAStrangers_ThenForgetsItAndItsKeys()
    {
        using (IServiceScope scope = fixture.Services.CreateScope())
        {
            VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();
            await vault.SetStorageLinkSecretAsync(fixture.TokenTenantId, backupsId, "ACCESS_KEY", "AKBACKUPS0000001");
        }

        (HttpStatusCode used, _, string usedRaw) = await CallAsync("DELETE", $"/api/v1/storage-links/{mediaId}", StorageScope.Manage);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE", $"/api/v1/storage-links/{strangerLinkId}", StorageScope.Manage);
        (HttpStatusCode deleted, _, string raw) = await CallAsync("DELETE", $"/api/v1/storage-links/{backupsId}", StorageScope.Manage);

        used.Should().Be(HttpStatusCode.Conflict, usedRaw);
        usedRaw.Should().Contain("Used by");
        Stored(mediaId).Should().NotBeNull();
        StoredBinding(shopBindingId).Should().NotBeNull();
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerLinkId).Should().NotBeNull();
        deleted.Should().Be(HttpStatusCode.NoContent, raw);
        Stored(backupsId).Should().BeNull();
        VaultKeysOf(backupsId).Should().BeEmpty();
    }

    /// <summary>
    /// A link nothing is bound to can still be in use: here a Postgres cluster writes its backups
    /// into it. The service refuses that delete and names the cluster; the API must answer it as the
    /// clash it is (409), not as a failure (422) a caller might simply try again.
    /// </summary>
    [Fact]
    public async Task DeleteStorageLink_RefusesALinkAPostgresClusterBacksUpTo_AndNamesIt()
    {
        using (ApplicationDbContext db = Db())
        {
            db.CnpgClusters.Add(new CnpgCluster
            {
                Id = Guid.NewGuid(), TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = $"orders-{suffix}", Namespace = "db", PostgresVersion = "16", StorageSize = "10Gi",
                StorageLinkId = backupsId,
            });
            db.SaveChanges();
        }

        (HttpStatusCode used, _, string raw) = await CallAsync("DELETE", $"/api/v1/storage-links/{backupsId}", StorageScope.Manage);

        used.Should().Be(HttpStatusCode.Conflict, raw);
        raw.Should().Contain($"the Postgres cluster 'orders-{suffix}' for backups");
        Stored(backupsId).Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteCleuraBucket_OnlyForACleuraLinkNoAppIsBoundTo()
    {
        Guid spare = SeedCleuraLink("spare", withConnection: true);

        (HttpStatusCode aws, _, string awsRaw) = await CallAsync("DELETE", $"/api/v1/storage-links/{archiveId}/bucket", StorageScope.Manage);
        (HttpStatusCode used, _, string usedRaw) = await CallAsync("DELETE", $"/api/v1/storage-links/{mediaId}/bucket", StorageScope.Manage);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE", $"/api/v1/storage-links/{strangerLinkId}/bucket", StorageScope.Manage);
        (HttpStatusCode deleted, _, string raw) = await CallAsync("DELETE", $"/api/v1/storage-links/{spare}/bucket", StorageScope.Manage);

        aws.Should().Be(HttpStatusCode.Conflict, awsRaw);
        awsRaw.Should().Contain("Cleura");
        Stored(archiveId).Should().NotBeNull();
        used.Should().Be(HttpStatusCode.Conflict, usedRaw);
        usedRaw.Should().Contain("Used by");
        Stored(mediaId).Should().NotBeNull();
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(strangerLinkId).Should().NotBeNull();
        deleted.Should().Be(HttpStatusCode.NoContent, raw);
        Stored(spare).Should().BeNull();
    }

    /// <summary>The three scopes, by the Storage tab's levels.</summary>
    private static class StorageScope
    {
        public const string Read = ApiScopes.StorageRead;

        public const string Write = ApiScopes.StorageWrite;

        public const string Manage = ApiScopes.StorageManage;
    }
}
