using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's MongoDB clusters (the MongoDB Community Operator) through the API, so an agent can do
/// what an operator does on the Databases tab: create, adopt and retire clusters, restart and resize
/// them, add and register databases, and bind them to an app's deployment, without ever being handed
/// a password or a connection string.
///
/// <para>The story: one tenant runs production on a cluster with the MongoDB Community Operator, and
/// a lab cluster without it. Production holds a managed replica set, "orders", with two databases,
/// and an external one EntKube only adopted, "legacy", whose external URI carries a password. The app
/// "shop" is deployed to production with orders' database bound to it. A second tenant has a cluster,
/// a MongoDB cluster with a database, a storage link and a deployment of its own, which every route
/// here must treat as though they do not exist.</para>
///
/// <para>None of the Kubernetes clusters has a kubeconfig. So whatever reaches a live cluster ends with
/// EntKube saying it has no way in. That is how the tests know the request got all the way through
/// the API's own checks and into the service.</para>
///
/// <para>The page's levels: reading is <c>databases:read</c> (Databases: View); the everyday work on
/// a cluster (restarts, sizes, databases, credentials, bindings) is <c>databases:write</c> (Edit);
/// creating, adopting, deleting and unregistering clusters, and deleting or unregistering a database,
/// is <c>databases:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class MongoApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid productionClusterId = Guid.NewGuid();
    private readonly Guid labClusterId = Guid.NewGuid();
    private readonly Guid storageLinkId = Guid.NewGuid();
    private readonly Guid ordersId = Guid.NewGuid();
    private readonly Guid legacyId = Guid.NewGuid();
    private readonly Guid ordersDbId = Guid.NewGuid();
    private readonly Guid billingDbId = Guid.NewGuid();
    private readonly Guid legacyDbId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid shopDeploymentId = Guid.NewGuid();
    private readonly Guid shopWorkerDeploymentId = Guid.NewGuid();
    private readonly Guid shopBindingId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerStorageLinkId = Guid.NewGuid();
    private readonly Guid strangerMongoId = Guid.NewGuid();
    private readonly Guid strangerDbId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerDeploymentId = Guid.NewGuid();

    private const string LegacyPassword = "legacy-password-never-shown";
    private const string UriPassword = "uri-password-never-shown";

    public MongoApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private SecretsDbContext SecretsDb() =>
        fixture.Services.GetRequiredService<IDbContextFactory<SecretsDbContext>>().CreateDbContext();

    private string Orders => $"orders-{suffix}";

    private string Legacy => $"legacy-{suffix}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"mgstranger-{suffix}", Slug = $"mgstranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"mgprod-{suffix}" },
            new Environment { Id = labId, TenantId = fixture.TokenTenantId, Name = $"mglab-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"mgtheirs-{suffix}" });
        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"mg-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"mg-scust-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Name = $"mg-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = labClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = labId,
                Name = $"mg-lab-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"mg-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.StorageLinks.AddRange(
            new StorageLink
            {
                Id = storageLinkId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Provider = StorageProvider.CleuraS3, Name = $"mg-backups-{suffix}",
                Endpoint = "https://s3.example.test", BucketName = "mg-backups", Region = "Kna1",
            },
            new StorageLink
            {
                Id = strangerStorageLinkId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Provider = StorageProvider.CleuraS3, Name = $"mg-theirs-{suffix}",
                Endpoint = "https://s3.example.test", BucketName = "theirs", Region = "Kna1",
            });
        db.Apps.AddRange(
            new App { Id = shopId, CustomerId = customerId, Name = $"mgshop-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"mgtheirs-{suffix}" });
        db.SaveChanges();

        // Production has the operator; the lab does not.
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = Guid.NewGuid(), ClusterId = productionClusterId, Name = "mongodb-community-operator",
            HelmChartName = "community-operator", ComponentType = "HelmChart",
            Status = ComponentStatus.Installed, Namespace = "mongodb-system",
        });
        db.MongoClusters.AddRange(
            new MongoCluster
            {
                Id = ordersId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Orders, Namespace = "databases", MongoVersion = "8.0.12", Members = 3, StorageSize = "10Gi",
                CpuRequest = "500m", MemoryLimit = "2Gi",
                StorageLinkId = storageLinkId, BackupSchedule = "0 2 * * *", Status = MongoClusterStatus.Running,
            },
            new MongoCluster
            {
                Id = legacyId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Legacy, Namespace = "legacy", MongoVersion = "unknown", Members = 1, StorageSize = "unknown",
                IsExternal = true, ExternalUri = $"mongodb://admin:{UriPassword}@legacy.example.test:27017",
                Status = MongoClusterStatus.Running,
            },
            new MongoCluster
            {
                Id = strangerMongoId, TenantId = strangerTenantId, KubernetesClusterId = strangerClusterId,
                Name = $"theirs-{suffix}", Namespace = "databases", MongoVersion = "8.0.12", StorageSize = "10Gi",
                Status = MongoClusterStatus.Running,
            });
        db.AppDeployments.AddRange(
            new AppDeployment
            {
                Id = shopDeploymentId, AppId = shopId, Name = $"mgshop-web-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shop-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = shopWorkerDeploymentId, AppId = shopId, Name = $"mgshop-worker-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shop-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = strangerDeploymentId, AppId = strangerAppId, Name = $"mgtheirs-web-{suffix}",
                EnvironmentId = strangerEnvironmentId, ClusterId = strangerClusterId,
                Namespace = $"theirs-{suffix}", Type = DeploymentType.Yaml,
            });
        db.SaveChanges();

        db.MongoDatabases.AddRange(
            new MongoDatabase { Id = ordersDbId, MongoClusterId = ordersId, Name = "orders", Owner = "orders_owner", Status = MongoDatabaseStatus.Ready },
            new MongoDatabase { Id = billingDbId, MongoClusterId = ordersId, Name = "billing", Owner = "billing_owner", Status = MongoDatabaseStatus.Ready },
            new MongoDatabase { Id = legacyDbId, MongoClusterId = legacyId, Name = "legacy", Owner = "legacy_app", Status = MongoDatabaseStatus.Ready },
            new MongoDatabase { Id = strangerDbId, MongoClusterId = strangerMongoId, Name = "theirs", Owner = "theirs_owner", Status = MongoDatabaseStatus.Ready });
        db.SaveChanges();

        db.Set<DatabaseBinding>().Add(new DatabaseBinding
        {
            Id = shopBindingId, MongoDatabaseId = ordersDbId, AppDeploymentId = shopDeploymentId,
            KubernetesSecretName = "shop-mongo",
        });
        db.SaveChanges();

        using IServiceScope scope = fixture.Services.CreateScope();
        VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();
        vault.InitializeVaultAsync(fixture.TokenTenantId).GetAwaiter().GetResult();
        vault.SetMongoDatabaseSecretAsync(fixture.TokenTenantId, legacyDbId, "PASSWORD", LegacyPassword,
            $"{Legacy}-legacy-credentials", "legacy").GetAwaiter().GetResult();
        vault.SetMongoDatabaseSecretAsync(fixture.TokenTenantId, billingDbId, "PASSWORD", LegacyPassword,
            $"{Orders}-billing-credentials", "databases").GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Guid[] kubernetes = [productionClusterId, labClusterId, strangerClusterId];

        using (SecretsDbContext secrets = SecretsDb())
        {
            using ApplicationDbContext read = Db();
            List<Guid> mongoClusters = [.. read.MongoClusters.Where(c => kubernetes.Contains(c.KubernetesClusterId)).Select(c => c.Id)];
            List<Guid> databases = [.. read.MongoDatabases.Where(d => mongoClusters.Contains(d.MongoClusterId)).Select(d => d.Id),
                ordersDbId, billingDbId, legacyDbId, strangerDbId];
            List<Guid> ids = [.. secrets.VaultSecrets
                .Where(s => (s.MongoDatabaseId != null && databases.Contains(s.MongoDatabaseId.Value))
                    || (s.MongoClusterId != null && mongoClusters.Contains(s.MongoClusterId.Value)))
                .Select(s => s.Id)];
            secrets.VaultSecretVersions.RemoveRange(secrets.VaultSecretVersions.Where(v => ids.Contains(v.SecretId)));
            secrets.SaveChanges();
            secrets.VaultSecrets.RemoveRange(secrets.VaultSecrets.Where(s => ids.Contains(s.Id)));
            secrets.SaveChanges();
        }

        using ApplicationDbContext db = Db();
        Guid[] deployments = [shopDeploymentId, shopWorkerDeploymentId, strangerDeploymentId];

        db.Set<DatabaseBinding>().RemoveRange(db.Set<DatabaseBinding>().Where(b => deployments.Contains(b.AppDeploymentId)));
        db.SaveChanges();
        db.MongoDatabases.RemoveRange(db.MongoDatabases.Where(d =>
            db.MongoClusters.Any(c => c.Id == d.MongoClusterId && kubernetes.Contains(c.KubernetesClusterId))));
        db.SaveChanges();
        db.MongoClusters.RemoveRange(db.MongoClusters.Where(c => kubernetes.Contains(c.KubernetesClusterId)));
        db.ClusterComponents.RemoveRange(db.ClusterComponents.Where(c => kubernetes.Contains(c.ClusterId)));
        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => deployments.Contains(d.Id)));
        db.SaveChanges();
        db.StorageLinks.RemoveRange(db.StorageLinks.Where(l => l.Id == storageLinkId || l.Id == strangerStorageLinkId));
        db.Apps.RemoveRange(db.Apps.Where(a => a.Id == shopId || a.Id == strangerAppId));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => kubernetes.Contains(c.Id)));
        db.SaveChanges();
        db.Customers.RemoveRange(db.Customers.Where(c => c.Id == customerId || c.Id == strangerCustomerId));
        db.Environments.RemoveRange(db.Environments.Where(e => e.Id == productionId || e.Id == labId || e.Id == strangerEnvironmentId));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    /// <summary>The password the vault holds for a database, as EntKube would deliver it.</summary>
    private async Task<string?> StoredPasswordAsync(Guid databaseId)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();
        VaultSecret secret = (await vault.GetMongoDatabaseSecretsAsync(fixture.TokenTenantId, databaseId))
            .Single(s => s.Name == "PASSWORD");

        return await vault.GetSecretValueByIdAsync(fixture.TokenTenantId, secret.Id);
    }

    private static JsonElement Named(JsonElement array, string name) =>
        array.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);

    private bool ClusterStored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.MongoClusters.Any(c => c.Id == id);
    }

    private bool DatabaseStored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.MongoDatabases.Any(d => d.Id == id);
    }

    private MongoCluster Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.MongoClusters.AsNoTracking().Single(c => c.Id == id);
    }

    private string CreateBody(
        string? name = null, Guid? kubernetesClusterId = null, string ns = "databases", int? members = null,
        string? mongoVersion = null, string? storageSize = null, Guid? storageLink = null, int? retentionDays = null,
        string? backupSchedule = null) =>
        JsonSerializer.Serialize(new
        {
            kubernetesClusterId = kubernetesClusterId ?? productionClusterId,
            name = name ?? $"fresh-{suffix}",
            @namespace = ns,
            members,
            mongoVersion,
            storageSize,
            storageLinkId = storageLink,
            retentionDays,
            backupSchedule,
        });

    // ── Reading ──

    /// <summary>
    /// The clusters as EntKube records them. An adopted cluster's external URI can carry a password,
    /// so it never appears in any answer.
    /// </summary>
    [Fact]
    public async Task ListMongoClusters_ShowsTheTenantsClusters_AndNoStrangers_AndNeverAnExternalUri()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/mongo-clusters", ApiScopes.DatabasesRead);
        (HttpStatusCode inLab, JsonElement lab, _) =
            await CallAsync("GET", $"/api/v1/mongo-clusters?environmentId={labId}", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement clusters = body.GetProperty("clusters");
        clusters.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain([ordersId, legacyId])
            .And.NotContain(strangerMongoId);

        JsonElement orders = Named(clusters, Orders);
        orders.GetProperty("kubernetesClusterId").GetGuid().Should().Be(productionClusterId);
        orders.GetProperty("environmentId").GetGuid().Should().Be(productionId);
        orders.GetProperty("members").GetInt32().Should().Be(3);
        orders.GetProperty("databaseCount").GetInt32().Should().Be(2);
        orders.GetProperty("cpuRequest").GetString().Should().Be("500m");
        orders.GetProperty("backupConfigured").GetBoolean().Should().BeTrue();
        orders.GetProperty("isExternal").GetBoolean().Should().BeFalse();
        Named(clusters, Legacy).GetProperty("isExternal").GetBoolean().Should().BeTrue();
        raw.Should().NotContain(UriPassword).And.NotContain("legacy.example.test");

        inLab.Should().Be(HttpStatusCode.OK);
        lab.GetProperty("clusters").EnumerateArray().Should().BeEmpty("neither cluster runs in the lab");
    }

    /// <summary>
    /// The databases are listed as the page lists them (name, owner, status) with the name of the
    /// Secret their credentials are delivered in, and never the credentials. When the cluster cannot
    /// be read the stored half still answers, and says why the live half is missing.
    /// </summary>
    [Fact]
    public async Task GetMongoCluster_ListsItsDatabases_AndSaysWhyTheLiveStateIsMissing()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/mongo-clusters/{legacyId}", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/mongo-clusters/{strangerMongoId}", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("cluster").GetProperty("name").GetString().Should().Be(Legacy);
        body.GetProperty("host").GetString().Should().Be($"{Legacy}-svc.legacy.svc.cluster.local");

        JsonElement legacy = Named(body.GetProperty("databases"), "legacy");
        legacy.GetProperty("owner").GetString().Should().Be("legacy_app");
        legacy.GetProperty("credentialsSecretName").GetString().Should().Be($"{Legacy}-legacy-credentials");

        body.GetProperty("live").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("liveError").GetString().Should().Contain("kubeconfig");
        raw.Should().NotContain(LegacyPassword).And.NotContain(UriPassword);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListMongoBindings_ShowsWhatTheDeploymentIsBoundTo_AndNotAStrangersDeployment()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopDeploymentId}/mongo-bindings", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/deployments/{strangerDeploymentId}/mongo-bindings", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("databaseId").GetGuid().Should().Be(ordersDbId);
        binding.GetProperty("mongoClusterId").GetGuid().Should().Be(ordersId);
        binding.GetProperty("secretName").GetString().Should().Be("shop-mongo");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Creating and retiring clusters ──

    /// <summary>
    /// The page offers one, three or five members and MongoDB 6 to 8, and a storage link from the
    /// tenant's own. The name becomes the replica set's Service and the start of the Jobs EntKube
    /// names after it. The namespace has to be one Kubernetes accepts, a size one it can read, and a
    /// schedule a cron that cannot leave the quotes it is written between.
    /// </summary>
    [Theory]
    [InlineData("name", "Orders_DB")]
    [InlineData("name", "a-name-far-too-long-for-its-jobs-to-fit")]
    [InlineData("namespace", "Data Bases")]
    [InlineData("members", "2")]
    [InlineData("mongoVersion", "5.0.9")]
    [InlineData("mongoVersion", "8.0.12-ubi8\"")]
    [InlineData("storageSize", "ten gigabytes")]
    [InlineData("retentionDays", "0")]
    [InlineData("backupSchedule", "0 2 * *")]
    [InlineData("backupSchedule", "0 2 * * *\"\n  suspend: true")]
    public async Task CreateMongoCluster_RefusesWhatThePageWouldNotOffer(string field, string value)
    {
        string body = field switch
        {
            "name" => CreateBody(name: value),
            "namespace" => CreateBody(ns: value),
            "members" => CreateBody(members: int.Parse(value)),
            "mongoVersion" => CreateBody(mongoVersion: value),
            "storageSize" => CreateBody(storageSize: value),
            "retentionDays" => CreateBody(retentionDays: int.Parse(value)),
            _ => CreateBody(backupSchedule: value, storageLink: storageLinkId),
        };

        (HttpStatusCode status, _, string raw) = await CallAsync("POST", "/api/v1/mongo-clusters", ApiScopes.DatabasesManage, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
    }

    /// <summary>A scheduled backup with nowhere to go is refused, as the service would.</summary>
    [Fact]
    public async Task CreateMongoCluster_WithAScheduleButNoStorage_IsRefused()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST", "/api/v1/mongo-clusters",
            ApiScopes.DatabasesManage, CreateBody(backupSchedule: "0 2 * * *"));

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        body.GetProperty("detail").GetString().Should().Contain("storageLinkId");
    }

    [Fact]
    public async Task CreateMongoCluster_OnAStrangersClusterOrWithTheirStorage_IsNotFound()
    {
        (HttpStatusCode cluster, _, _) = await CallAsync("POST", "/api/v1/mongo-clusters",
            ApiScopes.DatabasesManage, CreateBody(kubernetesClusterId: strangerClusterId));
        (HttpStatusCode storage, _, _) = await CallAsync("POST", "/api/v1/mongo-clusters",
            ApiScopes.DatabasesManage, CreateBody(storageLink: strangerStorageLinkId));

        cluster.Should().Be(HttpStatusCode.NotFound);
        storage.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreateMongoCluster_WithoutTheOperatorOrUnderATakenName_IsAConflict()
    {
        (HttpStatusCode noOperator, JsonElement why, string raw) = await CallAsync("POST", "/api/v1/mongo-clusters",
            ApiScopes.DatabasesManage, CreateBody(kubernetesClusterId: labClusterId));
        (HttpStatusCode taken, _, _) = await CallAsync("POST", "/api/v1/mongo-clusters",
            ApiScopes.DatabasesManage, CreateBody(name: Orders));

        noOperator.Should().Be(HttpStatusCode.Conflict, raw);
        why.GetProperty("detail").GetString().Should().Contain("Community Operator");
        taken.Should().Be(HttpStatusCode.Conflict);
    }

    /// <summary>
    /// A request the page would send gets past every check and into the service, which cannot reach
    /// the cluster, and leaves no record and no admin password behind, because it asks first.
    /// </summary>
    [Fact]
    public async Task CreateMongoCluster_ReachesTheService_AndLeavesNothingWhenTheClusterCannotBeReached()
    {
        string name = $"fresh-{suffix}";

        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST", "/api/v1/mongo-clusters",
            ApiScopes.DatabasesManage, CreateBody(name: name, storageLink: storageLinkId, backupSchedule: "0 0 2 * * *"));

        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        using ApplicationDbContext db = Db();
        db.MongoClusters.Any(c => c.Name == name).Should().BeFalse();
    }

    /// <summary>
    /// Adopting records a replica set already running, and changes nothing on the cluster, so with
    /// no way in it is still recorded, as external. A stranger's Kubernetes cluster is not found.
    /// </summary>
    [Fact]
    public async Task ImportMongoCluster_RecordsItAsAdopted_AndNotOnAStrangersCluster()
    {
        string body(Guid cluster, string name) => JsonSerializer.Serialize(new { kubernetesClusterId = cluster, name, @namespace = "found" });

        (HttpStatusCode theirs, _, _) = await CallAsync("POST", "/api/v1/mongo-clusters/import", ApiScopes.DatabasesManage,
            body(strangerClusterId, $"found-{suffix}"));
        (HttpStatusCode badName, _, _) = await CallAsync("POST", "/api/v1/mongo-clusters/import", ApiScopes.DatabasesManage,
            body(productionClusterId, "Found_It"));
        (HttpStatusCode ours, JsonElement adopted, string raw) = await CallAsync("POST", "/api/v1/mongo-clusters/import",
            ApiScopes.DatabasesManage, body(productionClusterId, $"found-{suffix}"));
        (HttpStatusCode again, _, _) = await CallAsync("POST", "/api/v1/mongo-clusters/import", ApiScopes.DatabasesManage,
            body(productionClusterId, $"found-{suffix}"));

        theirs.Should().Be(HttpStatusCode.NotFound);
        badName.Should().Be(HttpStatusCode.BadRequest);
        ours.Should().Be(HttpStatusCode.OK, raw);
        adopted.GetProperty("isExternal").GetBoolean().Should().BeTrue();
        ClusterStored(adopted.GetProperty("id").GetGuid()).Should().BeTrue();
        again.Should().Be(HttpStatusCode.Conflict, "the name is taken now");
    }

    /// <summary>
    /// The service deletes a cluster's resources and swallows every failure, then forgets it.
    /// Through the API, with nobody watching, a cluster EntKube has no way into would be forgotten
    /// while it went on running with its data, so that is refused and nothing changes. An adopted
    /// cluster is not EntKube's to delete at all.
    /// </summary>
    [Fact]
    public async Task DeleteMongoCluster_ThatCannotBeReachedOrWasAdopted_IsRefused_AndKept()
    {
        (HttpStatusCode unreachable, JsonElement body, string raw) =
            await CallAsync("DELETE", $"/api/v1/mongo-clusters/{ordersId}", ApiScopes.DatabasesManage);
        (HttpStatusCode adopted, JsonElement why, _) =
            await CallAsync("DELETE", $"/api/v1/mongo-clusters/{legacyId}", ApiScopes.DatabasesManage);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("DELETE", $"/api/v1/mongo-clusters/{strangerMongoId}", ApiScopes.DatabasesManage);

        unreachable.Should().Be(HttpStatusCode.Conflict, raw);
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        ClusterStored(ordersId).Should().BeTrue();
        adopted.Should().Be(HttpStatusCode.Conflict);
        why.GetProperty("detail").GetString().Should().Contain("UnregisterMongoCluster");
        ClusterStored(legacyId).Should().BeTrue();
        theirs.Should().Be(HttpStatusCode.NotFound);
        ClusterStored(strangerMongoId).Should().BeTrue();
    }

    [Fact]
    public async Task UnregisterMongoCluster_ForgetsAnAdoptedCluster_AndRefusesAManagedOne()
    {
        (HttpStatusCode managed, _, string raw) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{ordersId}/unregister", ApiScopes.DatabasesManage);
        (HttpStatusCode adopted, _, string raw2) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{legacyId}/unregister", ApiScopes.DatabasesManage);

        managed.Should().Be(HttpStatusCode.Conflict, raw);
        ClusterStored(ordersId).Should().BeTrue();
        adopted.Should().Be(HttpStatusCode.NoContent, raw2);
        ClusterStored(legacyId).Should().BeFalse();
        DatabaseStored(legacyDbId).Should().BeFalse();
        using SecretsDbContext secrets = SecretsDb();
        secrets.VaultSecrets.Any(s => s.MongoDatabaseId == legacyDbId).Should().BeFalse("its credentials go with it");
    }

    // ── Everyday work on a cluster ──

    [Fact]
    public async Task RestartMongoCluster_ReachesTheService_AndNotAStrangersCluster()
    {
        (HttpStatusCode ours, _, string raw) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{ordersId}/restart", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{strangerMongoId}/restart", ApiScopes.DatabasesWrite);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Sizes Kubernetes cannot read are refused before anything is written. A good one reaches the
    /// service, which cannot reach the cluster. What was not sent stays as it was: the CPU request is
    /// untouched by a resize that only names memory.
    /// </summary>
    [Theory]
    [InlineData("""{"storageSize":"lots"}""")]
    [InlineData("""{"cpuRequest":"half a core"}""")]
    [InlineData("""{"memoryLimit":"2Gi\"\n  x: y"}""")]
    public async Task ResizeMongoCluster_RefusesASizeKubernetesCannotRead(string json)
    {
        (HttpStatusCode status, _, string raw) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{ordersId}/resize", ApiScopes.DatabasesWrite, json);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        Stored(ordersId).MemoryLimit.Should().Be("2Gi");
    }

    [Fact]
    public async Task ResizeMongoCluster_ReachesTheService_LeavesAnAdoptedClusterAlone_AndNotAStrangers()
    {
        (HttpStatusCode ours, _, string raw) = await CallAsync("POST", $"/api/v1/mongo-clusters/{ordersId}/resize",
            ApiScopes.DatabasesWrite, """{"memoryLimit":"4Gi"}""");
        (HttpStatusCode adopted, _, _) = await CallAsync("POST", $"/api/v1/mongo-clusters/{legacyId}/resize",
            ApiScopes.DatabasesWrite, """{"memoryLimit":"4Gi"}""");
        (HttpStatusCode theirs, _, _) = await CallAsync("POST", $"/api/v1/mongo-clusters/{strangerMongoId}/resize",
            ApiScopes.DatabasesWrite, """{"memoryLimit":"4Gi"}""");

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        MongoCluster orders = Stored(ordersId);
        orders.CpuRequest.Should().Be("500m", "a resize that does not name the CPU request leaves it");
        orders.MemoryLimit.Should().Be("2Gi", "nothing is written when the cluster cannot be reached");
        adopted.Should().Be(HttpStatusCode.Conflict);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Backups ──

    /// <summary>
    /// Only the cluster knows which backup Jobs ran and how they ended, so the list is read from it.
    /// When it cannot be read the answer says why, and is never an empty list that would read as
    /// "there are no backups".
    /// </summary>
    [Fact]
    public async Task ListMongoBackups_ReadsTheCluster_SaysWhyWhenItCannot_AndNotAStrangers()
    {
        (HttpStatusCode ours, JsonElement why, string raw) =
            await CallAsync("GET", $"/api/v1/mongo-clusters/{ordersId}/backups", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/mongo-clusters/{strangerMongoId}/backups", ApiScopes.DatabasesRead);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        why.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A stored schedule only means EntKube intends one; the CronJob is what fires. The answer says
    /// what was found, or in plain words what is wrong.
    /// </summary>
    [Fact]
    public async Task GetMongoBackupSchedule_SaysWhatIsWrong_AndNotAStrangers()
    {
        (HttpStatusCode orders, JsonElement scheduled, string raw) =
            await CallAsync("GET", $"/api/v1/mongo-clusters/{ordersId}/backup-schedule", ApiScopes.DatabasesRead);
        (HttpStatusCode legacy, JsonElement unscheduled, _) =
            await CallAsync("GET", $"/api/v1/mongo-clusters/{legacyId}/backup-schedule", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/mongo-clusters/{strangerMongoId}/backup-schedule", ApiScopes.DatabasesRead);

        orders.Should().Be(HttpStatusCode.OK, raw);
        scheduled.GetProperty("exists").GetBoolean().Should().BeFalse();
        scheduled.GetProperty("problem").GetString().Should().Contain("kubeconfig");
        legacy.Should().Be(HttpStatusCode.OK);
        unscheduled.GetProperty("problem").GetString().Should().Contain("No backup schedule");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A backup goes to the cluster's bucket, so a cluster without one is refused. Otherwise the
    /// request reaches the service, which cannot reach the cluster, and no backup is recorded.
    /// </summary>
    [Fact]
    public async Task BackUpMongoCluster_ReachesTheService_RefusesWithoutStorage_AndNotAStrangers()
    {
        (HttpStatusCode ours, JsonElement why, string raw) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{ordersId}/backups", ApiScopes.DatabasesWrite);
        (HttpStatusCode noBucket, JsonElement nowhere, _) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{legacyId}/backups", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/mongo-clusters/{strangerMongoId}/backups", ApiScopes.DatabasesWrite);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        why.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        noBucket.Should().Be(HttpStatusCode.Conflict);
        nowhere.GetProperty("detail").GetString().Should().Contain("backup storage");
        theirs.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.MongoBackups.Any(b => b.MongoClusterId == ordersId).Should().BeFalse("no Job ran, so there is no backup");
    }

    [Theory]
    [InlineData("""{"schedule":"every night"}""")]
    [InlineData("""{"schedule":"0 2 * *"}""")]
    [InlineData("""{"retentionDays":0}""")]
    [InlineData("""{"maxBackups":500}""")]
    public async Task SetMongoBackupSettings_RefusesAScheduleOrLimitItCannotUse(string json)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("PUT",
            $"/api/v1/mongo-clusters/{ordersId}/backup-settings", ApiScopes.DatabasesWrite, json);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        Stored(ordersId).BackupSchedule.Should().Be("0 2 * * *");
    }

    /// <summary>
    /// Settings on a cluster with a bucket are applied to it at once, so a cluster EntKube cannot
    /// reach is refused before anything is saved. A cluster without a bucket has nothing to apply:
    /// its limits are saved, and what was not sent stays. A schedule for it has nowhere to upload.
    /// </summary>
    [Fact]
    public async Task SetMongoBackupSettings_SavesNothingItCannotApply_AndKeepsWhatWasNotSent()
    {
        (HttpStatusCode unreachable, JsonElement why, string raw) = await CallAsync("PUT",
            $"/api/v1/mongo-clusters/{ordersId}/backup-settings", ApiScopes.DatabasesWrite, """{"maxBackups":5}""");
        (HttpStatusCode noBucket, JsonElement saved, _) = await CallAsync("PUT",
            $"/api/v1/mongo-clusters/{legacyId}/backup-settings", ApiScopes.DatabasesWrite, """{"maxBackups":5}""");
        (HttpStatusCode scheduleWithoutBucket, _, _) = await CallAsync("PUT",
            $"/api/v1/mongo-clusters/{legacyId}/backup-settings", ApiScopes.DatabasesWrite, """{"schedule":"0 3 * * *"}""");
        (HttpStatusCode theirs, _, _) = await CallAsync("PUT",
            $"/api/v1/mongo-clusters/{strangerMongoId}/backup-settings", ApiScopes.DatabasesWrite, """{"maxBackups":5}""");

        unreachable.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        why.GetProperty("detail").GetString().Should().Contain("kubeconfig").And.Contain("Nothing was saved");
        MongoCluster orders = Stored(ordersId);
        orders.MaxBackups.Should().NotBe(5, "nothing is saved when it cannot be applied");
        orders.BackupSchedule.Should().Be("0 2 * * *");

        noBucket.Should().Be(HttpStatusCode.OK);
        saved.GetProperty("maxBackups").GetInt32().Should().Be(5);
        MongoCluster legacy = Stored(legacyId);
        legacy.MaxBackups.Should().Be(5);
        legacy.BackupSchedule.Should().BeNull("a schedule that was not sent stays as it was");

        scheduleWithoutBucket.Should().Be(HttpStatusCode.Conflict);
        Stored(legacyId).BackupSchedule.Should().BeNull();
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The cleanup reads every backup Job of the cluster before it deletes any, and says so when it
    /// cannot read them. It deletes backups, so it is the manage scope's, as on the page.
    /// </summary>
    [Fact]
    public async Task CleanUpMongoBackups_ReachesTheService_AndNotAStrangers()
    {
        (HttpStatusCode ours, JsonElement why, string raw) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/backups/cleanup", ApiScopes.DatabasesManage);
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{strangerMongoId}/backups/cleanup", ApiScopes.DatabasesManage);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        why.GetProperty("detail").GetString().Should().Contain("could not be listed").And.Contain("kubeconfig");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Databases ──

    [Fact]
    public async Task CreateMongoDatabase_RefusesAnUnusableOrTakenName_AndReachesTheServiceWithAGoodOne()
    {
        (HttpStatusCode underscore, JsonElement why, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/databases", ApiScopes.DatabasesWrite, """{"name":"my_db"}""");
        (HttpStatusCode taken, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/databases", ApiScopes.DatabasesWrite, """{"name":"billing"}""");
        (HttpStatusCode adopted, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases", ApiScopes.DatabasesWrite, """{"name":"reports"}""");
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{strangerMongoId}/databases", ApiScopes.DatabasesWrite, """{"name":"reports"}""");
        (HttpStatusCode good, _, string raw) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/databases", ApiScopes.DatabasesWrite, """{"name":"reports"}""");

        underscore.Should().Be(HttpStatusCode.BadRequest);
        why.GetProperty("detail").GetString().Should().Contain("Kubernetes Secret");
        taken.Should().Be(HttpStatusCode.Conflict);
        adopted.Should().Be(HttpStatusCode.Conflict);
        theirs.Should().Be(HttpStatusCode.NotFound);
        good.Should().Be(HttpStatusCode.UnprocessableEntity, raw);

        // A database the cluster never made is not left behind as one "Creating" forever, which
        // would also take its name from the next attempt.
        using ApplicationDbContext db = Db();
        db.MongoDatabases.Any(d => d.MongoClusterId == ordersId && d.Name == "reports").Should().BeFalse();
    }

    /// <summary>
    /// Registering records a database that already exists on an adopted cluster, under its own
    /// names, and runs nothing. Names that could leave the quotes EntKube's scripts put them in are
    /// refused. On a cluster EntKube made, a database is created instead.
    /// </summary>
    [Fact]
    public async Task RegisterMongoDatabase_RecordsItOnAnAdoptedCluster_AndRefusesUnsafeNames()
    {
        (HttpStatusCode unsafeOwner, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/register", ApiScopes.DatabasesWrite,
            """{"name":"reports","owner":"x\"); db.getSiblingDB(\"admin\").dropUser(\"admin\"); //"}""");
        (HttpStatusCode managed, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/databases/register", ApiScopes.DatabasesWrite, """{"name":"reports"}""");
        (HttpStatusCode taken, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/register", ApiScopes.DatabasesWrite, """{"name":"legacy"}""");
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/register", ApiScopes.DatabasesWrite,
            """{"name":"Reports_2019","owner":"reports_app"}""");

        unsafeOwner.Should().Be(HttpStatusCode.BadRequest);
        managed.Should().Be(HttpStatusCode.Conflict);
        taken.Should().Be(HttpStatusCode.Conflict);
        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("name").GetString().Should().Be("Reports_2019");
        body.GetProperty("owner").GetString().Should().Be("reports_app");
        DatabaseStored(body.GetProperty("id").GetGuid()).Should().BeTrue();
    }

    /// <summary>
    /// Deleting a database drops its owner on the server, so it reaches the cluster. Here, where
    /// there is no way in, it is refused and the record stays. On an adopted cluster EntKube has no
    /// admin password to drop with, so it is refused there too. Named through another cluster, or
    /// another tenant's, it is not found.
    /// </summary>
    [Fact]
    public async Task DeleteMongoDatabase_ReachesTheService_ForThatClustersDatabaseOnly()
    {
        (HttpStatusCode throughAnother, _, _) = await CallAsync("DELETE",
            $"/api/v1/mongo-clusters/{legacyId}/databases/{billingDbId}", ApiScopes.DatabasesManage);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE",
            $"/api/v1/mongo-clusters/{strangerMongoId}/databases/{strangerDbId}", ApiScopes.DatabasesManage);
        (HttpStatusCode adopted, _, _) = await CallAsync("DELETE",
            $"/api/v1/mongo-clusters/{legacyId}/databases/{legacyDbId}", ApiScopes.DatabasesManage);
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("DELETE",
            $"/api/v1/mongo-clusters/{ordersId}/databases/{billingDbId}", ApiScopes.DatabasesManage);

        throughAnother.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        DatabaseStored(strangerDbId).Should().BeTrue();
        adopted.Should().Be(HttpStatusCode.Conflict);
        DatabaseStored(legacyDbId).Should().BeTrue();
        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        DatabaseStored(billingDbId).Should().BeTrue();
    }

    [Fact]
    public async Task UnregisterMongoDatabase_ForgetsAnAdoptedClustersDatabase_AndRefusesAManagedOne()
    {
        (HttpStatusCode managed, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/databases/{billingDbId}/unregister", ApiScopes.DatabasesManage);
        (HttpStatusCode throughAnother, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/{billingDbId}/unregister", ApiScopes.DatabasesManage);
        (HttpStatusCode status, _, string raw) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/{legacyDbId}/unregister", ApiScopes.DatabasesManage);

        managed.Should().Be(HttpStatusCode.Conflict);
        DatabaseStored(billingDbId).Should().BeTrue();
        throughAnother.Should().Be(HttpStatusCode.NotFound);
        status.Should().Be(HttpStatusCode.NoContent, raw);
        DatabaseStored(legacyDbId).Should().BeFalse();
        using SecretsDbContext secrets = SecretsDb();
        secrets.VaultSecrets.Any(s => s.MongoDatabaseId == legacyDbId).Should().BeFalse("its credentials go with it");
    }

    [Fact]
    public async Task SyncMongoCredentials_ReachTheService_ForThatClustersDatabaseOnly()
    {
        (HttpStatusCode ours, _, string raw) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/databases/{billingDbId}/sync-credentials", ApiScopes.DatabasesWrite);
        (HttpStatusCode throughAnother, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/{billingDbId}/sync-credentials", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{strangerMongoId}/databases/{strangerDbId}/sync-credentials", ApiScopes.DatabasesWrite);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig").And.NotContain(LegacyPassword);
        throughAnother.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Rotating a password reaches the service for that cluster's own database only. Here the
    /// service cannot log in as the cluster's admin (this host's vault has no admin password for
    /// it), so it refuses before anything changes, and the stored password stays as it was.
    /// </summary>
    [Fact]
    public async Task RotateMongoPassword_ReachesTheService_ForThatClustersDatabaseOnly()
    {
        (HttpStatusCode ours, _, string raw) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{ordersId}/databases/{billingDbId}/rotate-password", ApiScopes.DatabasesWrite);
        (HttpStatusCode throughAnother, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/{billingDbId}/rotate-password", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{strangerMongoId}/databases/{strangerDbId}/rotate-password", ApiScopes.DatabasesWrite);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("Admin password", "the rotation logs in as the cluster's admin, and was reached")
            .And.NotContain(LegacyPassword);
        throughAnother.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        (await StoredPasswordAsync(billingDbId)).Should().Be(LegacyPassword, "nothing was changed");
    }

    /// <summary>
    /// An adopted cluster's users were made elsewhere, and EntKube has no admin login for it. The
    /// page offers no rotation there, and neither does the API.
    /// </summary>
    [Fact]
    public async Task RotateMongoPassword_OnAnAdoptedCluster_IsRefused_AndChangesNothing()
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("POST",
            $"/api/v1/mongo-clusters/{legacyId}/databases/{legacyDbId}/rotate-password", ApiScopes.DatabasesWrite);

        status.Should().Be(HttpStatusCode.Conflict, raw);
        raw.Should().Contain("adopted").And.NotContain(LegacyPassword).And.NotContain(UriPassword);
        (await StoredPasswordAsync(legacyDbId)).Should().Be(LegacyPassword);
    }

    // ── Bindings ──

    /// <summary>
    /// Binding writes the database's credentials into a Secret in the deployment's namespace. The
    /// binding is stored even when that first write cannot reach the cluster, as on the page, which
    /// warns, and the answer says the delivery is still to come.
    /// </summary>
    [Fact]
    public async Task AddMongoBinding_StoresIt_AndSaysWhenTheCredentialsCouldNotYetBeDelivered()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/mongo-bindings", ApiScopes.DatabasesWrite,
            $$"""{"databaseId":"{{billingDbId}}","secretName":"shop-billing"}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("binding").GetProperty("secretName").GetString().Should().Be("shop-billing");
        body.GetProperty("binding").GetProperty("mongoClusterId").GetGuid().Should().Be(ordersId);
        body.GetProperty("delivered").GetBoolean().Should().BeFalse();
        body.GetProperty("deliveryError").GetString().Should().NotBeNullOrEmpty();
        raw.Should().NotContain(LegacyPassword);
    }

    [Fact]
    public async Task AddMongoBinding_RefusesStrangersABadSecretNameAndASecondBindingOfTheSameDatabase()
    {
        string body(Guid database, string secret) => $$"""{"databaseId":"{{database}}","secretName":"{{secret}}"}""";

        (HttpStatusCode theirDatabase, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/mongo-bindings", ApiScopes.DatabasesWrite, body(strangerDbId, "x-db"));
        (HttpStatusCode theirDeployment, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{strangerDeploymentId}/mongo-bindings", ApiScopes.DatabasesWrite, body(billingDbId, "x-db"));
        (HttpStatusCode badName, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/mongo-bindings", ApiScopes.DatabasesWrite, body(billingDbId, "Shop_DB"));
        (HttpStatusCode again, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/mongo-bindings", ApiScopes.DatabasesWrite, body(ordersDbId, "shop-mongo-2"));
        (HttpStatusCode sameSecret, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/mongo-bindings", ApiScopes.DatabasesWrite, body(billingDbId, "shop-mongo"));

        theirDatabase.Should().Be(HttpStatusCode.NotFound);
        theirDeployment.Should().Be(HttpStatusCode.NotFound);
        badName.Should().Be(HttpStatusCode.BadRequest);
        again.Should().Be(HttpStatusCode.Conflict);
        sameSecret.Should().Be(HttpStatusCode.Conflict, "two databases in one Secret would overwrite each other");
    }

    [Fact]
    public async Task RemoveMongoBinding_RemovesThatDeploymentsBindingOnly()
    {
        // A stranger's deployment is refused at the tenant; the shop's own worker deployment
        // passes that check, so only the binding's own deployment can refuse it.
        (HttpStatusCode throughAnother, _, _) = await CallAsync("DELETE",
            $"/api/v1/deployments/{strangerDeploymentId}/mongo-bindings/{shopBindingId}", ApiScopes.DatabasesWrite);
        (HttpStatusCode throughOurOther, _, _) = await CallAsync("DELETE",
            $"/api/v1/deployments/{shopWorkerDeploymentId}/mongo-bindings/{shopBindingId}", ApiScopes.DatabasesWrite);
        bool keptAfterOurOther;

        using (ApplicationDbContext before = Db())
        {
            keptAfterOurOther = before.Set<DatabaseBinding>().Any(b => b.Id == shopBindingId);
        }

        (HttpStatusCode status, _, string raw) = await CallAsync("DELETE",
            $"/api/v1/deployments/{shopDeploymentId}/mongo-bindings/{shopBindingId}", ApiScopes.DatabasesWrite);

        throughAnother.Should().Be(HttpStatusCode.NotFound);
        throughOurOther.Should().Be(HttpStatusCode.NotFound);
        keptAfterOurOther.Should().BeTrue();
        status.Should().Be(HttpStatusCode.NoContent, raw);
        using ApplicationDbContext db = Db();
        db.Set<DatabaseBinding>().Any(b => b.Id == shopBindingId).Should().BeFalse();
    }
}
