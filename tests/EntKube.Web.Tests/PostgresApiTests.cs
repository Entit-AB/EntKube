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
/// A tenant's Postgres clusters (CloudNativePG) through the API, so an agent can do what an
/// operator does on the Databases tab: create and retire clusters, add and import databases, rotate
/// their passwords, and bind them to an app's deployment — without ever being handed a password.
///
/// <para>The story: one tenant runs production on a cluster with the CloudNativePG operator, and a
/// lab cluster without it. Production holds a managed Postgres cluster, "orders", with two
/// databases, and an external one EntKube only adopted, "legacy". The app "shop" is deployed to
/// production with orders' database bound to it. A second tenant has a cluster, a Postgres cluster
/// with a database, a storage link and a deployment of its own, which every route here must treat
/// as though they do not exist.</para>
///
/// <para>None of the clusters has a kubeconfig. So whatever reaches a live cluster ends with
/// EntKube saying it has no way in — which is exactly how the tests know the request got all the
/// way through the API's own checks and into the service.</para>
///
/// <para>The page's levels: reading is <c>databases:read</c> (Databases: View); the everyday work
/// on a cluster — storage, restarts, databases, passwords, bindings — is <c>databases:write</c>
/// (Edit); creating, importing, deleting and unregistering clusters and deleting a database is
/// <c>databases:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class PostgresApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid productionClusterId = Guid.NewGuid();
    private readonly Guid labClusterId = Guid.NewGuid();
    private readonly Guid operatorId = Guid.NewGuid();
    private readonly Guid storageLinkId = Guid.NewGuid();
    private readonly Guid ordersId = Guid.NewGuid();
    private readonly Guid legacyId = Guid.NewGuid();
    private readonly Guid ordersDbId = Guid.NewGuid();
    private readonly Guid billingDbId = Guid.NewGuid();
    private readonly Guid legacyDbId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid shopDeploymentId = Guid.NewGuid();
    private readonly Guid shopBindingId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();
    private readonly Guid strangerStorageLinkId = Guid.NewGuid();
    private readonly Guid strangerPgId = Guid.NewGuid();
    private readonly Guid strangerDbId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerDeploymentId = Guid.NewGuid();

    private const string LegacyPassword = "legacy-password-never-shown";

    public PostgresApiTests(GeneratedOpenApiDocumentFixture fixture)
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

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"pgstranger-{suffix}", Slug = $"pgstranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"pgprod-{suffix}" },
            new Environment { Id = labId, TenantId = fixture.TokenTenantId, Name = $"pglab-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"pgtheirs-{suffix}" });
        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"pg-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"pg-scust-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = productionClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Name = $"pg-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = labClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = labId,
                Name = $"pg-lab-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = $"pg-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
            });
        db.StorageLinks.AddRange(
            new StorageLink
            {
                Id = storageLinkId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                Provider = StorageProvider.CleuraS3, Name = $"pg-backups-{suffix}",
                Endpoint = "https://s3.example.test", BucketName = "pg-backups", Region = "Kna1",
            },
            new StorageLink
            {
                Id = strangerStorageLinkId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Provider = StorageProvider.CleuraS3, Name = $"pg-theirs-{suffix}",
                Endpoint = "https://s3.example.test", BucketName = "theirs", Region = "Kna1",
            });
        db.Apps.AddRange(
            new App { Id = shopId, CustomerId = customerId, Name = $"pgshop-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"pgtheirs-{suffix}" });
        db.SaveChanges();

        // Production has the operator; the lab does not.
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = operatorId, ClusterId = productionClusterId, Name = "cloudnative-pg", ComponentType = "helm",
            Status = ComponentStatus.Installed, Namespace = "cnpg-system",
        });
        db.CnpgClusters.AddRange(
            new CnpgCluster
            {
                Id = ordersId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Orders, Namespace = "databases", PostgresVersion = "18", Instances = 3, StorageSize = "10Gi",
                StorageLinkId = storageLinkId, BackupSchedule = "0 0 2 * * *", Status = CnpgClusterStatus.Running,
            },
            new CnpgCluster
            {
                Id = legacyId, TenantId = fixture.TokenTenantId, KubernetesClusterId = productionClusterId,
                Name = Legacy, Namespace = "legacy", PostgresVersion = "16", Instances = 1, StorageSize = "20Gi",
                IsExternal = true, Status = CnpgClusterStatus.Running,
            },
            new CnpgCluster
            {
                Id = strangerPgId, TenantId = strangerTenantId, KubernetesClusterId = strangerClusterId,
                Name = $"theirs-{suffix}", Namespace = "databases", PostgresVersion = "18", StorageSize = "10Gi",
                Status = CnpgClusterStatus.Running,
            });
        db.AppDeployments.AddRange(
            new AppDeployment
            {
                Id = shopDeploymentId, AppId = shopId, Name = $"pgshop-web-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = $"shop-{suffix}", Type = DeploymentType.Yaml,
            },
            new AppDeployment
            {
                Id = strangerDeploymentId, AppId = strangerAppId, Name = $"pgtheirs-web-{suffix}",
                EnvironmentId = strangerEnvironmentId, ClusterId = strangerClusterId,
                Namespace = $"theirs-{suffix}", Type = DeploymentType.Yaml,
            });
        db.SaveChanges();

        db.CnpgDatabases.AddRange(
            new CnpgDatabase { Id = ordersDbId, CnpgClusterId = ordersId, Name = "orders", Owner = "orders_owner", Status = CnpgDatabaseStatus.Ready },
            new CnpgDatabase { Id = billingDbId, CnpgClusterId = ordersId, Name = "billing", Owner = "billing_owner", Status = CnpgDatabaseStatus.Ready },
            new CnpgDatabase { Id = legacyDbId, CnpgClusterId = legacyId, Name = "legacy", Owner = "legacy_app", Status = CnpgDatabaseStatus.Ready },
            new CnpgDatabase { Id = strangerDbId, CnpgClusterId = strangerPgId, Name = "theirs", Owner = "theirs_owner", Status = CnpgDatabaseStatus.Ready });
        db.SaveChanges();

        db.Set<DatabaseBinding>().Add(new DatabaseBinding
        {
            Id = shopBindingId, CnpgDatabaseId = ordersDbId, AppDeploymentId = shopDeploymentId,
            KubernetesSecretName = "shop-db",
        });
        db.SaveChanges();

        using IServiceScope scope = fixture.Services.CreateScope();
        VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();
        vault.InitializeVaultAsync(fixture.TokenTenantId).GetAwaiter().GetResult();
        vault.SetCnpgDatabaseSecretAsync(fixture.TokenTenantId, legacyDbId, "PASSWORD", LegacyPassword,
            $"{Legacy}-legacy-credentials", "legacy").GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Guid[] pgClusters = [ordersId, legacyId, strangerPgId];

        using (SecretsDbContext secrets = SecretsDb())
        {
            using ApplicationDbContext read = Db();
            List<Guid> databases = [.. read.CnpgDatabases.Where(d => pgClusters.Contains(d.CnpgClusterId)).Select(d => d.Id)];
            List<Guid> ids = [.. secrets.VaultSecrets
                .Where(s => s.CnpgDatabaseId != null && databases.Contains(s.CnpgDatabaseId.Value)).Select(s => s.Id)];
            secrets.VaultSecretVersions.RemoveRange(secrets.VaultSecretVersions.Where(v => ids.Contains(v.SecretId)));
            secrets.SaveChanges();
            secrets.VaultSecrets.RemoveRange(secrets.VaultSecrets.Where(s => ids.Contains(s.Id)));
            secrets.SaveChanges();
        }

        using ApplicationDbContext db = Db();
        Guid[] deployments = [shopDeploymentId, strangerDeploymentId];
        Guid[] clusters = [productionClusterId, labClusterId, strangerClusterId];

        db.Set<DatabaseBinding>().RemoveRange(db.Set<DatabaseBinding>().Where(b => deployments.Contains(b.AppDeploymentId)));
        db.SaveChanges();
        db.CnpgDatabases.RemoveRange(db.CnpgDatabases.Where(d => pgClusters.Contains(d.CnpgClusterId)
            || db.CnpgClusters.Any(c => c.Id == d.CnpgClusterId && clusters.Contains(c.KubernetesClusterId))));
        db.SaveChanges();
        db.CnpgClusters.RemoveRange(db.CnpgClusters.Where(c => clusters.Contains(c.KubernetesClusterId)));
        db.ClusterComponents.RemoveRange(db.ClusterComponents.Where(c => clusters.Contains(c.ClusterId)));
        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => deployments.Contains(d.Id)));
        db.SaveChanges();
        db.StorageLinks.RemoveRange(db.StorageLinks.Where(l => l.Id == storageLinkId || l.Id == strangerStorageLinkId));
        db.Apps.RemoveRange(db.Apps.Where(a => a.Id == shopId || a.Id == strangerAppId));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => clusters.Contains(c.Id)));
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

    private static JsonElement Named(JsonElement array, string name) =>
        array.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);

    private bool ClusterStored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.CnpgClusters.Any(c => c.Id == id);
    }

    private bool DatabaseStored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.CnpgDatabases.Any(d => d.Id == id);
    }

    private string CreateBody(
        string? name = null, Guid? kubernetesClusterId = null, string ns = "databases", int? instances = null,
        string? postgresVersion = null, string? storageSize = null, Guid? storageLink = null, int? retentionDays = null) =>
        JsonSerializer.Serialize(new
        {
            kubernetesClusterId = kubernetesClusterId ?? productionClusterId,
            name = name ?? $"fresh-{suffix}",
            @namespace = ns,
            instances,
            postgresVersion,
            storageSize,
            storageLinkId = storageLink,
            retentionDays,
        });

    // ── Reading ──

    [Fact]
    public async Task ListPostgresClusters_ShowsTheTenantsClusters_AndNoStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/postgres-clusters", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement clusters = body.GetProperty("clusters");
        clusters.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain([ordersId, legacyId])
            .And.NotContain(strangerPgId);

        JsonElement orders = Named(clusters, Orders);
        orders.GetProperty("kubernetesClusterId").GetGuid().Should().Be(productionClusterId);
        orders.GetProperty("environmentId").GetGuid().Should().Be(productionId);
        orders.GetProperty("databaseCount").GetInt32().Should().Be(2);
        orders.GetProperty("backupConfigured").GetBoolean().Should().BeTrue();
        orders.GetProperty("isExternal").GetBoolean().Should().BeFalse();
        Named(clusters, Legacy).GetProperty("isExternal").GetBoolean().Should().BeTrue();
    }

    /// <summary>
    /// The databases are listed as the page lists them — name, owner, status — with the name of
    /// the Secret their credentials are delivered in, and never the credentials. When the cluster
    /// cannot be read the stored half still answers, and says why the live half is missing.
    /// </summary>
    [Fact]
    public async Task GetPostgresCluster_ListsItsDatabases_AndSaysWhyTheLiveStateIsMissing()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/postgres-clusters/{legacyId}", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("cluster").GetProperty("name").GetString().Should().Be(Legacy);
        body.GetProperty("host").GetString().Should().Be($"{Legacy}-rw.legacy.svc.cluster.local");

        JsonElement legacy = Named(body.GetProperty("databases"), "legacy");
        legacy.GetProperty("owner").GetString().Should().Be("legacy_app");
        legacy.GetProperty("credentialsSecretName").GetString().Should().Be($"{Legacy}-legacy-credentials");

        body.GetProperty("live").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("liveError").GetString().Should().Contain("kubeconfig");
        raw.Should().NotContain(LegacyPassword);
    }

    [Fact]
    public async Task GetPostgresCluster_OfAStranger_IsNotFound()
    {
        (HttpStatusCode status, _, _) =
            await CallAsync("GET", $"/api/v1/postgres-clusters/{strangerPgId}", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListPostgresBindings_ShowsWhatTheDeploymentIsBoundTo_AndNotAStrangersDeployment()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/deployments/{shopDeploymentId}/postgres-bindings", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/deployments/{strangerDeploymentId}/postgres-bindings", ApiScopes.DatabasesRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        JsonElement binding = body.GetProperty("bindings").EnumerateArray().Single();
        binding.GetProperty("id").GetGuid().Should().Be(shopBindingId);
        binding.GetProperty("databaseId").GetGuid().Should().Be(ordersDbId);
        binding.GetProperty("postgresClusterId").GetGuid().Should().Be(ordersId);
        binding.GetProperty("secretName").GetString().Should().Be("shop-db");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Creating and retiring clusters ──

    /// <summary>
    /// The page offers versions 18 to 14 and one to three instances, and a storage link from the
    /// tenant's own. The name becomes the Cluster resource and the start of its Service names, the
    /// namespace has to be one Kubernetes accepts, and a size has to be one Kubernetes can read.
    /// </summary>
    [Theory]
    [InlineData("name", "Orders_DB")]
    [InlineData("namespace", "Data Bases")]
    [InlineData("instances", "5")]
    [InlineData("postgresVersion", "13")]
    [InlineData("storageSize", "ten gigabytes")]
    [InlineData("retentionDays", "0")]
    public async Task CreatePostgresCluster_RefusesWhatThePageWouldNotOffer(string field, string value)
    {
        string body = field switch
        {
            "name" => CreateBody(name: value),
            "namespace" => CreateBody(ns: value),
            "instances" => CreateBody(instances: int.Parse(value)),
            "postgresVersion" => CreateBody(postgresVersion: value),
            "storageSize" => CreateBody(storageSize: value),
            _ => CreateBody(retentionDays: int.Parse(value)),
        };

        (HttpStatusCode status, _, string raw) = await CallAsync("POST", "/api/v1/postgres-clusters", ApiScopes.DatabasesManage, body);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
    }

    [Fact]
    public async Task CreatePostgresCluster_OnAStrangersClusterOrWithTheirStorage_IsNotFound()
    {
        (HttpStatusCode cluster, _, _) = await CallAsync("POST", "/api/v1/postgres-clusters",
            ApiScopes.DatabasesManage, CreateBody(kubernetesClusterId: strangerClusterId));
        (HttpStatusCode storage, _, _) = await CallAsync("POST", "/api/v1/postgres-clusters",
            ApiScopes.DatabasesManage, CreateBody(storageLink: strangerStorageLinkId));

        cluster.Should().Be(HttpStatusCode.NotFound);
        storage.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreatePostgresCluster_WithoutTheOperatorOrUnderATakenName_IsAConflict()
    {
        (HttpStatusCode noOperator, JsonElement why, string raw) = await CallAsync("POST", "/api/v1/postgres-clusters",
            ApiScopes.DatabasesManage, CreateBody(kubernetesClusterId: labClusterId));
        (HttpStatusCode taken, _, _) = await CallAsync("POST", "/api/v1/postgres-clusters",
            ApiScopes.DatabasesManage, CreateBody(name: Orders));

        noOperator.Should().Be(HttpStatusCode.Conflict, raw);
        why.GetProperty("detail").GetString().Should().Contain("CloudNativePG");
        taken.Should().Be(HttpStatusCode.Conflict);
    }

    /// <summary>
    /// A request the page would send gets past every check and into the service, which cannot
    /// reach the cluster — and leaves no record behind, because it asks the cluster first.
    /// </summary>
    [Fact]
    public async Task CreatePostgresCluster_ReachesTheService_AndLeavesNothingWhenTheClusterCannotBeReached()
    {
        string name = $"fresh-{suffix}";

        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST", "/api/v1/postgres-clusters",
            ApiScopes.DatabasesManage, CreateBody(name: name, storageLink: storageLinkId));

        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        using ApplicationDbContext db = Db();
        db.CnpgClusters.Any(c => c.Name == name).Should().BeFalse();
    }

    [Fact]
    public async Task ImportPostgresCluster_FromAStrangersCluster_IsNotFound_AndFromOursReachesTheService()
    {
        string body(Guid cluster) => JsonSerializer.Serialize(new { kubernetesClusterId = cluster, name = $"found-{suffix}", @namespace = "found" });

        (HttpStatusCode theirs, _, _) = await CallAsync("POST", "/api/v1/postgres-clusters/import", ApiScopes.DatabasesManage, body(strangerClusterId));
        (HttpStatusCode ours, _, string raw) = await CallAsync("POST", "/api/v1/postgres-clusters/import", ApiScopes.DatabasesManage, body(productionClusterId));

        theirs.Should().Be(HttpStatusCode.NotFound);
        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
    }

    /// <summary>
    /// The service deletes a cluster's resources and swallows every failure, then forgets it. Through
    /// the API, with nobody watching, a cluster EntKube has no way into would be forgotten while it
    /// went on running and kept its data — so that is refused, and nothing changes.
    /// </summary>
    [Fact]
    public async Task DeletePostgresCluster_ThatCannotBeReached_IsRefused_AndKept()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("DELETE", $"/api/v1/postgres-clusters/{ordersId}", ApiScopes.DatabasesManage);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("DELETE", $"/api/v1/postgres-clusters/{strangerPgId}", ApiScopes.DatabasesManage);

        status.Should().Be(HttpStatusCode.Conflict, raw);
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        ClusterStored(ordersId).Should().BeTrue();
        theirs.Should().Be(HttpStatusCode.NotFound);
        ClusterStored(strangerPgId).Should().BeTrue();
    }

    [Fact]
    public async Task UnregisterPostgresCluster_ForgetsAnAdoptedCluster_AndRefusesAManagedOne()
    {
        (HttpStatusCode managed, _, string raw) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{ordersId}/unregister", ApiScopes.DatabasesManage);
        (HttpStatusCode adopted, _, string raw2) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{legacyId}/unregister", ApiScopes.DatabasesManage);

        managed.Should().Be(HttpStatusCode.Conflict, raw);
        ClusterStored(ordersId).Should().BeTrue();
        adopted.Should().Be(HttpStatusCode.NoContent, raw2);
        ClusterStored(legacyId).Should().BeFalse();
        DatabaseStored(legacyDbId).Should().BeFalse();
        using SecretsDbContext secrets = SecretsDb();
        secrets.VaultSecrets.Any(s => s.CnpgDatabaseId == legacyDbId).Should().BeFalse("its credentials go with it");
    }

    // ── Everyday work on a cluster ──

    [Fact]
    public async Task ExpandPostgresStorage_RefusesASizeKubernetesCannotRead_AndReachesTheServiceWithOne()
    {
        (HttpStatusCode bad, _, _) = await CallAsync("POST", $"/api/v1/postgres-clusters/{ordersId}/storage",
            ApiScopes.DatabasesWrite, """{"size":"lots"}""");
        (HttpStatusCode theirs, _, _) = await CallAsync("POST", $"/api/v1/postgres-clusters/{strangerPgId}/storage",
            ApiScopes.DatabasesWrite, """{"size":"20Gi"}""");
        (HttpStatusCode good, _, string raw) = await CallAsync("POST", $"/api/v1/postgres-clusters/{ordersId}/storage",
            ApiScopes.DatabasesWrite, """{"size":"20Gi"}""");

        bad.Should().Be(HttpStatusCode.BadRequest);
        theirs.Should().Be(HttpStatusCode.NotFound);
        good.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("reapply")]
    public async Task RestartAndReapply_ReachTheService_AndNotAStrangersCluster(string action)
    {
        (HttpStatusCode ours, _, string raw) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{ordersId}/{action}", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{strangerPgId}/{action}", ApiScopes.DatabasesWrite);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Databases ──

    [Fact]
    public async Task CreatePostgresDatabase_RefusesAnUnusableOrTakenName_AndReachesTheServiceWithAGoodOne()
    {
        (HttpStatusCode underscore, JsonElement why, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/databases", ApiScopes.DatabasesWrite, """{"name":"my_db"}""");
        (HttpStatusCode taken, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/databases", ApiScopes.DatabasesWrite, """{"name":"billing"}""");
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{strangerPgId}/databases", ApiScopes.DatabasesWrite, """{"name":"reports"}""");
        (HttpStatusCode good, _, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/databases", ApiScopes.DatabasesWrite, """{"name":"reports"}""");

        underscore.Should().Be(HttpStatusCode.BadRequest);
        why.GetProperty("detail").GetString().Should().Contain("Kubernetes Secret");
        taken.Should().Be(HttpStatusCode.Conflict);
        theirs.Should().Be(HttpStatusCode.NotFound);
        good.Should().Be(HttpStatusCode.UnprocessableEntity, raw);

        // A database the cluster never made is not left behind as one "Creating" forever, which
        // would also take its name from the next attempt.
        using ApplicationDbContext db = Db();
        db.CnpgDatabases.Any(d => d.CnpgClusterId == ordersId && d.Name == "reports").Should().BeFalse();
    }

    /// <summary>
    /// Importing records a database that already exists on the server, under its own names, and
    /// keeps the owner's password in the vault. The answer names the database and never the password.
    /// </summary>
    [Fact]
    public async Task ImportPostgresDatabase_RecordsIt_WithoutShowingThePassword_AndRefusesUnsafeNames()
    {
        const string password = "imported-password-never-shown";

        (HttpStatusCode unsafeOwner, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/databases/import", ApiScopes.DatabasesWrite,
            """{"name":"reports","owner":"x\"; DROP ROLE postgres; --","password":"p"}""");
        (HttpStatusCode noPassword, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/databases/import", ApiScopes.DatabasesWrite,
            """{"name":"reports","owner":"reports_app"}""");
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/databases/import", ApiScopes.DatabasesWrite,
            $$"""{"name":"Reports_2019","owner":"reports_app","password":"{{password}}"}""");

        unsafeOwner.Should().Be(HttpStatusCode.BadRequest);
        noPassword.Should().Be(HttpStatusCode.BadRequest);
        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("name").GetString().Should().Be("Reports_2019");
        body.GetProperty("owner").GetString().Should().Be("reports_app");
        raw.Should().NotContain(password);
        DatabaseStored(body.GetProperty("id").GetGuid()).Should().BeTrue();
    }

    /// <summary>
    /// Deleting a database drops it on the server, so it reaches the cluster — and here, where there
    /// is no way in, it is refused and the record stays. Named through another cluster, or another
    /// tenant's, it is not found.
    /// </summary>
    [Fact]
    public async Task DeletePostgresDatabase_ReachesTheService_ForThatClustersDatabaseOnly()
    {
        (HttpStatusCode throughAnother, _, _) = await CallAsync("DELETE",
            $"/api/v1/postgres-clusters/{legacyId}/databases/{billingDbId}", ApiScopes.DatabasesManage);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE",
            $"/api/v1/postgres-clusters/{strangerPgId}/databases/{strangerDbId}", ApiScopes.DatabasesManage);
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("DELETE",
            $"/api/v1/postgres-clusters/{ordersId}/databases/{billingDbId}", ApiScopes.DatabasesManage);

        throughAnother.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        DatabaseStored(strangerDbId).Should().BeTrue();
        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        body.GetProperty("detail").GetString().Should().Contain("kubeconfig");
        DatabaseStored(billingDbId).Should().BeTrue();
    }

    [Theory]
    [InlineData("rotate-password")]
    [InlineData("sync-credentials")]
    public async Task RotateAndSync_ReachTheService_ForThatClustersDatabaseOnly(string action)
    {
        (HttpStatusCode ours, _, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{legacyId}/databases/{legacyDbId}/{action}", ApiScopes.DatabasesWrite);
        (HttpStatusCode throughAnother, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/databases/{legacyDbId}/{action}", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{strangerPgId}/databases/{strangerDbId}/{action}", ApiScopes.DatabasesWrite);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().NotContain(LegacyPassword);
        throughAnother.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Bindings ──

    /// <summary>
    /// Binding writes the database's credentials into a Secret in the deployment's namespace. The
    /// binding is stored even when that first write cannot reach the cluster — as on the page, which
    /// warns — and the answer says the delivery is still to come.
    /// </summary>
    [Fact]
    public async Task AddPostgresBinding_StoresIt_AndSaysWhenTheCredentialsCouldNotYetBeDelivered()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/postgres-bindings", ApiScopes.DatabasesWrite,
            $$"""{"databaseId":"{{legacyDbId}}","secretName":"shop-legacy-db"}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("binding").GetProperty("secretName").GetString().Should().Be("shop-legacy-db");
        body.GetProperty("delivered").GetBoolean().Should().BeFalse();
        body.GetProperty("deliveryError").GetString().Should().NotBeNullOrEmpty();
        raw.Should().NotContain(LegacyPassword);
    }

    [Fact]
    public async Task AddPostgresBinding_RefusesStrangersABadSecretNameAndASecondBindingOfTheSameDatabase()
    {
        string body(Guid database, string secret) => $$"""{"databaseId":"{{database}}","secretName":"{{secret}}"}""";

        (HttpStatusCode theirDatabase, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/postgres-bindings", ApiScopes.DatabasesWrite, body(strangerDbId, "x-db"));
        (HttpStatusCode theirDeployment, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{strangerDeploymentId}/postgres-bindings", ApiScopes.DatabasesWrite, body(legacyDbId, "x-db"));
        (HttpStatusCode badName, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/postgres-bindings", ApiScopes.DatabasesWrite, body(legacyDbId, "Shop_DB"));
        (HttpStatusCode again, _, _) = await CallAsync("POST",
            $"/api/v1/deployments/{shopDeploymentId}/postgres-bindings", ApiScopes.DatabasesWrite, body(ordersDbId, "shop-db-2"));

        theirDatabase.Should().Be(HttpStatusCode.NotFound);
        theirDeployment.Should().Be(HttpStatusCode.NotFound);
        badName.Should().Be(HttpStatusCode.BadRequest);
        again.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task RemovePostgresBinding_RemovesThatDeploymentsBindingOnly()
    {
        (HttpStatusCode throughAnother, _, _) = await CallAsync("DELETE",
            $"/api/v1/deployments/{strangerDeploymentId}/postgres-bindings/{shopBindingId}", ApiScopes.DatabasesWrite);
        (HttpStatusCode status, _, string raw) = await CallAsync("DELETE",
            $"/api/v1/deployments/{shopDeploymentId}/postgres-bindings/{shopBindingId}", ApiScopes.DatabasesWrite);

        throughAnother.Should().Be(HttpStatusCode.NotFound);
        status.Should().Be(HttpStatusCode.NoContent, raw);
        using ApplicationDbContext db = Db();
        db.Set<DatabaseBinding>().Any(b => b.Id == shopBindingId).Should().BeFalse();
    }

    // ── Backups, restore and upgrades ──

    private (string? Schedule, int RetentionDays, int MaxBackups, string Version) StoredSettings(Guid id)
    {
        using ApplicationDbContext db = Db();
        CnpgCluster c = db.CnpgClusters.AsNoTracking().Single(c => c.Id == id);
        return (c.BackupSchedule, c.RetentionDays, c.MaxBackups, c.PostgresVersion);
    }

    /// <summary>
    /// The backups are only known to the cluster itself. When it cannot be asked, the answer is
    /// that it cannot, never an empty list that reads as "no backups".
    /// </summary>
    [Fact]
    public async Task ListPostgresBackups_SaysWhyItCannotList_RatherThanAnsweringNone()
    {
        (HttpStatusCode ours, _, string raw) =
            await CallAsync("GET", $"/api/v1/postgres-clusters/{ordersId}/backups", ApiScopes.DatabasesRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/postgres-clusters/{strangerPgId}/backups", ApiScopes.DatabasesRead);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A backup goes to the cluster's backup storage. One without storage is refused as the page
    /// refuses it (it offers no button); one with storage reaches the service, which cannot get in
    /// and so records no backup that never started.
    /// </summary>
    [Fact]
    public async Task BackUpPostgresCluster_ReachesTheService_AndRefusesAClusterWithNowhereToPutIt()
    {
        (HttpStatusCode ours, _, string raw) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{ordersId}/backups", ApiScopes.DatabasesWrite);
        (HttpStatusCode noStorage, _, string refusal) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{legacyId}/backups", ApiScopes.DatabasesWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{strangerPgId}/backups", ApiScopes.DatabasesWrite);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        noStorage.Should().Be(HttpStatusCode.Conflict, refusal);
        refusal.Should().Contain("storage");
        theirs.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.CnpgBackups.Any(b => b.CnpgClusterId == ordersId).Should().BeFalse("a backup that never started is not a backup");
    }

    /// <summary>
    /// The service saves new settings and then applies them to the cluster; on the page a failure
    /// in between shows, and the next save tries again. Through the API that would leave settings
    /// stored that the cluster never got, so a cluster EntKube cannot reach is refused first.
    /// </summary>
    [Fact]
    public async Task SetPostgresBackupSettings_RefusesBeforeSavingWhatItCannotApply()
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("PUT",
            $"/api/v1/postgres-clusters/{ordersId}/backup-settings", ApiScopes.DatabasesWrite,
            """{"schedule":"0 0 3 * * *","retentionDays":14,"maxBackups":5}""");

        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        StoredSettings(ordersId).Should().Be(("0 0 2 * * *", 30, 20, "18"), "nothing is saved that could not be applied");
    }

    /// <summary>
    /// Without backup storage there is nothing on the cluster to apply, so the settings are simply
    /// kept. What is not sent stays as it was.
    /// </summary>
    [Fact]
    public async Task SetPostgresBackupSettings_OnAClusterWithoutBackupStorage_KeepsWhatWasSent()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT",
            $"/api/v1/postgres-clusters/{legacyId}/backup-settings", ApiScopes.DatabasesWrite,
            """{"maxBackups":5}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("maxBackups").GetInt32().Should().Be(5);
        body.GetProperty("retentionDays").GetInt32().Should().Be(30);
        StoredSettings(legacyId).Should().Be((null, 30, 5, "16"));
    }

    [Theory]
    [InlineData("""{"schedule":"0 2 * * *"}""")]
    [InlineData("""{"retentionDays":0}""")]
    [InlineData("""{"maxBackups":201}""")]
    public async Task SetPostgresBackupSettings_RefusesWhatTheFormWouldRefuse(string json)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("PUT",
            $"/api/v1/postgres-clusters/{ordersId}/backup-settings", ApiScopes.DatabasesWrite, json);
        (HttpStatusCode theirs, _, _) = await CallAsync("PUT",
            $"/api/v1/postgres-clusters/{strangerPgId}/backup-settings", ApiScopes.DatabasesWrite, """{"maxBackups":5}""");

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Cleaning up deletes the oldest backups beyond the cluster's limit. On a cluster EntKube only
    /// adopted, those backups were made by whoever runs it, so they are not EntKube's to delete.
    /// </summary>
    [Fact]
    public async Task CleanUpPostgresBackups_LeavesAnAdoptedClusterAlone_AndSaysWhyItCannotList()
    {
        (HttpStatusCode ours, _, string raw) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{ordersId}/backups/cleanup", ApiScopes.DatabasesManage);
        (HttpStatusCode adopted, _, string refusal) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{legacyId}/backups/cleanup", ApiScopes.DatabasesManage);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/postgres-clusters/{strangerPgId}/backups/cleanup", ApiScopes.DatabasesManage);

        ours.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("could not be listed");
        adopted.Should().Be(HttpStatusCode.Conflict, refusal);
        refusal.Should().Contain("adopted");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A restore brings a new cluster up from the source's backups, beside it, under a new name:
    /// to the latest point, to a moment in the past, or from one named backup.
    /// </summary>
    [Theory]
    [InlineData("""{"name":"Orders_Copy"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"name":"orders-copy","targetTime":"2999-01-01T00:00:00Z"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"name":"orders-copy","targetTime":"2026-12-01T00:00:00Z","backupId":"20261201T020000"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"name":"orders-copy","backupId":"20261201T020000\"\n  x: y"}""", HttpStatusCode.BadRequest)]
    public async Task RestorePostgresCluster_RefusesWhatCannotBeRestored(string json, HttpStatusCode expected)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/restore", ApiScopes.DatabasesManage, json);

        status.Should().Be(expected, raw);
    }

    [Fact]
    public async Task RestorePostgresCluster_RefusesATakenNameNoStorageAndStrangers()
    {
        string body(string name) => $$"""{"name":"{{name}}"}""";

        (HttpStatusCode taken, _, string takenRaw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/restore", ApiScopes.DatabasesManage, body(Orders));
        (HttpStatusCode noStorage, _, string refusal) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{legacyId}/restore", ApiScopes.DatabasesManage, body($"legacy-copy-{suffix}"));
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{strangerPgId}/restore", ApiScopes.DatabasesManage, body($"theirs-copy-{suffix}"));

        taken.Should().Be(HttpStatusCode.Conflict, takenRaw);
        noStorage.Should().Be(HttpStatusCode.Conflict, refusal);
        refusal.Should().Contain("storage");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("20261201T020000")]
    public async Task RestorePostgresCluster_ReachesTheService_AndLeavesNoClusterBehindWhenItCannot(string? backupId)
    {
        string name = $"orders-copy-{suffix}";
        string json = JsonSerializer.Serialize(new { name, backupId });

        (HttpStatusCode status, _, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/restore", ApiScopes.DatabasesManage, json);

        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        using ApplicationDbContext db = Db();
        db.CnpgClusters.Any(c => c.Name == name).Should().BeFalse("a restore that never started leaves no cluster to explain");
    }

    /// <summary>
    /// A rolling upgrade within the cluster's major version: CloudNativePG replaces the replicas,
    /// switches over, and replaces the old primary. Crossing a major version is the major upgrade's
    /// work, and an adopted cluster's spec is not EntKube's to rewrite.
    /// </summary>
    [Fact]
    public async Task UpgradePostgresCluster_RollsWithinItsMajorVersionOnly()
    {
        string body(string version) => $$"""{"version":"{{version}}"}""";
        string url = $"/api/v1/postgres-clusters/{ordersId}/upgrade";

        (HttpStatusCode minor, _, string minorRaw) = await CallAsync("POST", url, ApiScopes.DatabasesWrite, body("18.1"));
        (HttpStatusCode major, _, string majorRaw) = await CallAsync("POST", url, ApiScopes.DatabasesWrite, body("17"));
        (HttpStatusCode unknown, _, _) = await CallAsync("POST", url, ApiScopes.DatabasesWrite, body("19"));
        (HttpStatusCode malformed, _, _) = await CallAsync("POST", url, ApiScopes.DatabasesWrite, body("18.1\\n  x: y"));
        (HttpStatusCode adopted, _, string adoptedRaw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{legacyId}/upgrade", ApiScopes.DatabasesWrite, body("16.4"));
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{strangerPgId}/upgrade", ApiScopes.DatabasesWrite, body("18.1"));

        minor.Should().Be(HttpStatusCode.UnprocessableEntity, minorRaw);
        minorRaw.Should().Contain("kubeconfig");
        StoredSettings(ordersId).Version.Should().Be("18", "an upgrade that could not be applied is not recorded as done");
        major.Should().Be(HttpStatusCode.Conflict, majorRaw);
        majorRaw.Should().Contain("MajorUpgradePostgresCluster");
        unknown.Should().Be(HttpStatusCode.BadRequest);
        malformed.Should().Be(HttpStatusCode.BadRequest);
        adopted.Should().Be(HttpStatusCode.Conflict, adoptedRaw);
        adoptedRaw.Should().Contain("adopted");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Major upgrades and restoring in place ──
    //
    // Both take the running cluster offline, and both are databases:manage, as on the page. A major
    // upgrade runs pg_upgrade on the cluster's own volumes; a restore in place deletes the cluster
    // and recovers it, under its own name, to an earlier moment.

    /// <summary>The cluster as the test needs it: on <paramref name="version"/>, with or without its bucket.</summary>
    private void Make(Guid id, string version, bool withBackupStorage = true)
    {
        using ApplicationDbContext db = Db();
        CnpgCluster c = db.CnpgClusters.Single(c => c.Id == id);
        c.PostgresVersion = version;
        c.StorageLinkId = withBackupStorage ? c.StorageLinkId : null;
        db.SaveChanges();
    }

    private (string Version, CnpgClusterStatus Status, string? Archive) Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        CnpgCluster c = db.CnpgClusters.AsNoTracking().Single(c => c.Id == id);
        return (c.PostgresVersion, c.Status, c.ArchiveServerName);
    }

    /// <summary>
    /// A major upgrade goes forward, to a major EntKube runs. Within the same major it is the rolling
    /// upgrade's work, and an adopted cluster's spec is not EntKube's to rewrite.
    /// </summary>
    [Fact]
    public async Task MajorUpgradePostgresCluster_GoesForwardOnly_AndNotOnAnAdoptedCluster()
    {
        Make(ordersId, "17");
        string body(string version) => $$"""{"version":"{{version}}"}""";
        string url = $"/api/v1/postgres-clusters/{ordersId}/major-upgrade";

        (HttpStatusCode same, _, string sameRaw) = await CallAsync("POST", url, ApiScopes.DatabasesManage, body("17.4"));
        (HttpStatusCode backwards, _, string backwardsRaw) = await CallAsync("POST", url, ApiScopes.DatabasesManage, body("16"));
        (HttpStatusCode unknown, _, _) = await CallAsync("POST", url, ApiScopes.DatabasesManage, body("19"));
        (HttpStatusCode malformed, _, _) = await CallAsync("POST", url, ApiScopes.DatabasesManage, body("18\\n  x: y"));
        (HttpStatusCode adopted, _, string adoptedRaw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{legacyId}/major-upgrade", ApiScopes.DatabasesManage, body("17"));
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{strangerPgId}/major-upgrade", ApiScopes.DatabasesManage, body("18"));

        same.Should().Be(HttpStatusCode.Conflict, sameRaw);
        sameRaw.Should().Contain("UpgradePostgresCluster");
        backwards.Should().Be(HttpStatusCode.Conflict, backwardsRaw);
        unknown.Should().Be(HttpStatusCode.BadRequest);
        malformed.Should().Be(HttpStatusCode.BadRequest);
        adopted.Should().Be(HttpStatusCode.Conflict, adoptedRaw);
        adoptedRaw.Should().Contain("adopted");
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(ordersId).Should().Be(("17", CnpgClusterStatus.Running, (string?)null));
    }

    /// <summary>
    /// The way back from a major upgrade is a completed backup from the last 24 hours. A cluster
    /// without backup storage has none, so the upgrade is refused before anything is written, unless
    /// the caller says outright that it may go ahead without one, and then it reaches the service.
    /// </summary>
    [Fact]
    public async Task MajorUpgradePostgresCluster_WithoutBackupStorage_IsRefusedUnlessToldToGoAhead()
    {
        Make(ordersId, "17", withBackupStorage: false);
        string url = $"/api/v1/postgres-clusters/{ordersId}/major-upgrade";

        (HttpStatusCode refused, _, string refusal) =
            await CallAsync("POST", url, ApiScopes.DatabasesManage, """{"version":"18"}""");
        (HttpStatusCode toldTo, _, string raw) =
            await CallAsync("POST", url, ApiScopes.DatabasesManage, """{"version":"18","withoutRecentBackup":true}""");

        refused.Should().Be(HttpStatusCode.Conflict, refusal);
        refusal.Should().Contain("no backup storage").And.Contain("withoutRecentBackup");
        toldTo.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        Stored(ordersId).Should().Be(("17", CnpgClusterStatus.Running, (string?)null),
            "an upgrade that never reached the cluster is not recorded");
    }

    /// <summary>
    /// With backup storage, whether there is a recent backup is the cluster's to say. When it cannot
    /// be asked, that is the answer, and nothing changes.
    /// </summary>
    [Fact]
    public async Task MajorUpgradePostgresCluster_WhenTheBackupsCannotBeRead_SaysSoAndChangesNothing()
    {
        Make(ordersId, "17");

        (HttpStatusCode status, _, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/major-upgrade", ApiScopes.DatabasesManage, """{"version":"18"}""");

        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        Stored(ordersId).Should().Be(("17", CnpgClusterStatus.Running, (string?)null));
    }

    /// <summary>
    /// A restore in place returns the cluster to one moment: a time that has passed, or the moment a
    /// named backup finished. Never both, never neither, and a backup named the way Barman names them.
    /// </summary>
    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"targetTime":"2999-01-01T00:00:00Z"}""")]
    [InlineData("""{"targetTime":"2026-12-01T00:00:00Z","backupId":"20261201T020000"}""")]
    [InlineData("""{"backupId":"20261201T020000\"\n  x: y"}""")]
    public async Task RestorePostgresClusterInPlace_RefusesAMomentItCannotReturnTo(string json)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/restore-in-place", ApiScopes.DatabasesManage, json);

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        Stored(ordersId).Status.Should().Be(CnpgClusterStatus.Running);
    }

    /// <summary>
    /// A restore in place deletes the cluster first. An adopted cluster is not EntKube's to delete,
    /// and one without backup storage has nothing to recover from.
    /// </summary>
    [Fact]
    public async Task RestorePostgresClusterInPlace_LeavesAnAdoptedClusterAlone_AndNeedsBackups()
    {
        string json = """{"targetTime":"2026-12-01T00:00:00Z"}""";

        (HttpStatusCode adopted, _, string adoptedRaw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{legacyId}/restore-in-place", ApiScopes.DatabasesManage, json);
        Make(ordersId, "18", withBackupStorage: false);
        (HttpStatusCode noStorage, _, string refusal) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/restore-in-place", ApiScopes.DatabasesManage, json);
        (HttpStatusCode theirs, _, _) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{strangerPgId}/restore-in-place", ApiScopes.DatabasesManage, json);

        adopted.Should().Be(HttpStatusCode.Conflict, adoptedRaw);
        adoptedRaw.Should().Contain("adopted");
        noStorage.Should().Be(HttpStatusCode.Conflict, refusal);
        refusal.Should().Contain("storage");
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Whether there is a backup to recover from is the cluster's to say, and it is asked before
    /// anything is deleted. When it cannot be asked, that is the answer, and the cluster is as it was.
    /// </summary>
    [Theory]
    [InlineData("""{"targetTime":"2026-12-01T00:00:00Z"}""")]
    [InlineData("""{"backupId":"20261201T020000"}""")]
    public async Task RestorePostgresClusterInPlace_ReachesTheService_AndChangesNothingWhenItCannot(string json)
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("POST",
            $"/api/v1/postgres-clusters/{ordersId}/restore-in-place", ApiScopes.DatabasesManage, json);

        status.Should().Be(HttpStatusCode.UnprocessableEntity, raw);
        raw.Should().Contain("kubeconfig");
        Stored(ordersId).Should().Be(("18", CnpgClusterStatus.Running, (string?)null));
    }

    // ── Who may hand out each scope ──

    [Theory]
    [InlineData(ApiScopes.DatabasesRead, "Databases:View")]
    [InlineData(ApiScopes.DatabasesWrite, "Databases:Edit")]
    [InlineData(ApiScopes.DatabasesManage, "Databases:Manage")]
    public void DatabaseScopes_AskWhatTheDatabasesTabAsksForTheSameAction(string scope, params string[] page)
    {
        ApiScopes.RolesNeededFor(scope).Select(r => $"{r.Feature}:{r.Level}").Should().BeEquivalentTo(page);
    }
}
