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
