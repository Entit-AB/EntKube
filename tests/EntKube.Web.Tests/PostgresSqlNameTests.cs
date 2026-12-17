using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A database's name and its owner role are written into SQL that runs as the Postgres superuser:
/// <c>CREATE ROLE "{owner}"</c>, <c>CREATE DATABASE "{name}"</c>, <c>DROP</c>, <c>ALTER ROLE</c>,
/// <c>GRANT</c>. The names come from a person typing in a form, and nothing checked them, so a
/// name with a double quote in it closed the identifier and ran whatever followed — as the
/// superuser, on a cluster that also holds the tenant's other apps' databases.
///
/// <para>Two rules close it. A database EntKube <b>creates</b> must have a name every later step
/// can use: Postgres, the <c>{name}_owner</c> role, and the Kubernetes Secret
/// <c>{cluster}-{name}-credentials</c>. A name that is already <b>stored</b> — imported from a
/// server, or left by an earlier version — is put into SQL only when it cannot leave its quotes:
/// no double or single quote, backslash or control character. Each refusal comes before anything
/// is stored or sent, so a refused request leaves nothing behind.</para>
/// </summary>
public class PostgresSqlNameTests : IDisposable
{
    private const string Escapes = "x\"; DROP DATABASE orders; --";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ClusterChangeGate gate = (ClusterChangeGate)TestServices.NewGate();

    private Guid tenantId, clusterId, cnpgId, instanceId;

    public PostgresSqlNameTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── The two rules ──

    [Theory]
    [InlineData("orders")]
    [InlineData("orders-2024")]
    [InlineData("a")]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefg")]
    public void A_name_every_step_can_use_is_a_new_database_name(string name)
    {
        PostgresNames.WhyNotANewDatabaseName(name).Should().BeNull();
    }

    /// <summary>
    /// 57 is the longest name whose owner role, <c>{name}_owner</c>, still fits Postgres's 63.
    /// An underscore or a capital is a fine Postgres name, but the credentials Secret is named
    /// after the database and Kubernetes refuses both, so the database would be created and its
    /// credentials could never be delivered.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("Orders")]
    [InlineData("my_db")]
    [InlineData("1orders")]
    [InlineData("-orders")]
    [InlineData("orders-")]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefgh")]
    [InlineData(Escapes)]
    public void A_name_some_step_cannot_use_is_not_a_new_database_name(string name)
    {
        PostgresNames.WhyNotANewDatabaseName(name).Should().NotBeNull();
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("orders_app")]
    [InlineData("Legacy-Orders")]
    public void A_stored_name_that_cannot_leave_its_quotes_is_safe_in_sql(string name)
    {
        PostgresNames.WhyNotSafeInSql(name).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\"b")]
    [InlineData("a'b")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcd")]
    public void A_name_that_could_leave_its_quotes_is_not_safe_in_sql(string name)
    {
        PostgresNames.WhyNotSafeInSql(name).Should().NotBeNull();
    }

    // ── CloudNativePG ──

    [Fact]
    public async Task Creating_a_cnpg_database_whose_name_escapes_its_quotes_runs_nothing_and_stores_nothing()
    {
        await SeedCnpgAsync();

        Func<Task> create = () => Cnpg().CreateDatabaseAsync(tenantId, cnpgId, Escapes);

        (await create.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("name");
        NoSqlRan();
        (await db.CnpgDatabases.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Creating_a_cnpg_database_whose_credentials_could_never_be_delivered_is_refused()
    {
        await SeedCnpgAsync();

        Func<Task> create = () => Cnpg().CreateDatabaseAsync(tenantId, cnpgId, "my_db");

        await create.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
        (await db.CnpgDatabases.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Creating_a_cnpg_database_with_a_usable_name_sends_it_quoted()
    {
        await SeedCnpgAsync();
        string? sent = null;
        k8s.Setup(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string sql, string _, ChangeIntent _, CancellationToken _) => sent = sql)
            .Returns(Task.CompletedTask);

        await Cnpg().CreateDatabaseAsync(tenantId, cnpgId, "orders-2024");

        sent.Should().Contain("CREATE DATABASE \"orders-2024\" OWNER \"orders-2024_owner\"");
    }

    [Theory]
    [InlineData(Escapes, "orders_owner")]
    [InlineData("orders", "x\"; ALTER ROLE postgres PASSWORD 'mine'; --")]
    public async Task Importing_a_cnpg_database_whose_name_or_owner_escapes_its_quotes_stores_nothing(
        string name, string owner)
    {
        await SeedCnpgAsync();

        Func<Task> import = () => Cnpg().ImportDatabaseAsync(tenantId, cnpgId, name, owner, "secret");

        await import.Should().ThrowAsync<InvalidOperationException>();
        (await db.CnpgDatabases.AnyAsync()).Should().BeFalse();
    }

    /// <summary>
    /// Deleting carries on when its SQL fails, so the record is not stuck behind an unreachable
    /// cluster. A name that cannot be put into SQL must therefore be refused BEFORE that point —
    /// otherwise the record would go and the database would stay.
    /// </summary>
    [Fact]
    public async Task Deleting_a_cnpg_database_stored_with_an_unsafe_name_is_refused_and_keeps_the_record()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("orders\"; DROP DATABASE billing; --", "orders_owner");

        Func<Task> delete = () => Cnpg().DeleteDatabaseAsync(tenantId, cnpgId, databaseId);

        await delete.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
        (await db.CnpgDatabases.AnyAsync(d => d.Id == databaseId)).Should().BeTrue();
    }

    [Fact]
    public async Task Rotating_the_password_of_an_owner_stored_with_an_unsafe_name_runs_nothing()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("orders", "orders_owner\" SUPERUSER; --");

        Func<Task> rotate = () => Cnpg().RotateDatabasePasswordAsync(tenantId, cnpgId, databaseId);

        await rotate.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
    }

    [Fact]
    public async Task Granting_ownership_to_an_owner_stored_with_an_unsafe_name_runs_nothing()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("orders", "o', 'x'); DROP TABLE accounts; --");

        Func<Task> grant = () => Cnpg().GrantDatabaseOwnerPermissionsAsync(tenantId, cnpgId, databaseId);

        await grant.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
    }

    [Fact]
    public async Task Checking_ownership_of_a_database_stored_with_an_unsafe_owner_runs_nothing()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("orders", "o' OR pg_sleep(10) IS NULL --");

        Func<Task> check = () => Cnpg().IsDatabaseOwnershipCorrectAsync(tenantId, cnpgId, databaseId);

        await check.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
    }

    /// <summary>The database name is also handed to <c>psql -d "…"</c> inside one argument string.</summary>
    [Fact]
    public async Task Releasing_the_liquibase_lock_in_a_database_stored_with_an_unsafe_name_runs_nothing()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("orders\" -c \"DROP DATABASE billing", "orders_owner");

        Func<Task> release = () => Cnpg().ReleaseLiquibaseLockAsync(tenantId, cnpgId, databaseId);

        await release.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
    }

    /// <summary>
    /// Harbor asks for a database's schema version before an install and treats null as "could not
    /// tell". A name that cannot be put into SQL is one more reason it cannot tell — so it answers
    /// null, as for an unreachable cluster, rather than failing the install it was only advising.
    /// </summary>
    [Fact]
    public async Task Reading_the_schema_version_of_a_database_stored_with_an_unsafe_name_runs_nothing_and_cannot_tell()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("harbor\" -c \"DROP DATABASE billing", "harbor_owner");

        (int Version, bool Dirty)? schema = await Cnpg().ReadMigrateSchemaVersionAsync(tenantId, cnpgId, databaseId);

        schema.Should().BeNull();
        NoSqlRan();
    }

    [Fact]
    public async Task Fixing_keycloak_urls_in_a_database_stored_with_an_unsafe_name_runs_nothing()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("keycloak\" -c \"DROP DATABASE billing", "keycloak_owner");

        Func<Task> fix = () => Cnpg().FixKeycloakRealmFrontendUrlAsync(
            tenantId, cnpgId, databaseId, "https://id.example.com");

        await fix.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
    }

    /// <summary>
    /// The URL comes from the Keycloak component's admin URL, typed into a form, and is written
    /// between single quotes into an <c>INSERT</c>.
    /// </summary>
    [Theory]
    [InlineData("https://id.example.com'); DROP TABLE realm; --")]
    [InlineData("https://id.example.com\\")]
    [InlineData("not a url")]
    [InlineData("javascript:alert(1)")]
    public async Task Fixing_keycloak_urls_to_a_value_that_is_not_a_plain_url_runs_nothing(string url)
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("keycloak", "keycloak_owner");

        Func<Task> fix = () => Cnpg().FixKeycloakRealmFrontendUrlAsync(tenantId, cnpgId, databaseId, url);

        await fix.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
    }

    [Fact]
    public async Task Fixing_keycloak_urls_to_a_plain_url_writes_it()
    {
        await SeedCnpgAsync();
        Guid databaseId = await StoreCnpgDatabaseAsync("keycloak", "keycloak_owner");
        string? sent = null;
        k8s.Setup(x => x.ExecuteSqlInCnpgDatabaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string sql, string _, ChangeIntent _, CancellationToken _) => sent = sql)
            .Returns(Task.CompletedTask);

        await Cnpg().FixKeycloakRealmFrontendUrlAsync(tenantId, cnpgId, databaseId, "https://id.example.com/auth");

        sent.Should().Contain("'https://id.example.com/auth'");
    }

    // ── Registered (external) Postgres ──

    [Fact]
    public async Task Creating_a_registered_database_whose_name_escapes_its_quotes_runs_nothing_and_stores_nothing()
    {
        await SeedRegisteredAsync();

        Func<Task> create = () => Registered().CreateDatabaseAsync(tenantId, instanceId, Escapes);

        (await create.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("name");
        NoSqlRan();
        (await db.Set<RegisteredPostgresDatabase>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Importing_a_registered_database_whose_owner_escapes_its_quotes_stores_nothing()
    {
        await SeedRegisteredAsync();

        Func<Task> import = () => Registered().ImportDatabaseAsync(
            tenantId, instanceId, "orders", "o\"; DROP ROLE postgres; --", "secret");

        await import.Should().ThrowAsync<InvalidOperationException>();
        (await db.Set<RegisteredPostgresDatabase>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Dropping_a_registered_database_stored_with_an_unsafe_name_is_refused_and_keeps_the_record()
    {
        await SeedRegisteredAsync();
        Guid databaseId = await StoreRegisteredDatabaseAsync("orders\"; DROP DATABASE billing; --", "orders_owner");

        Func<Task> drop = () => Registered().DropDatabaseAsync(tenantId, instanceId, databaseId);

        await drop.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
        (await db.Set<RegisteredPostgresDatabase>().AnyAsync(d => d.Id == databaseId)).Should().BeTrue();
    }

    [Fact]
    public async Task Rotating_a_registered_owner_stored_with_an_unsafe_name_runs_nothing()
    {
        await SeedRegisteredAsync();
        Guid databaseId = await StoreRegisteredDatabaseAsync("orders", "orders_owner\" SUPERUSER; --");

        Func<Task> rotate = () => Registered().RotatePasswordAsync(tenantId, instanceId, databaseId);

        await rotate.Should().ThrowAsync<InvalidOperationException>();
        NoSqlRan();
    }

    /// <summary>
    /// Both ways of moving a registered database onto CNPG name the new database, and both write
    /// that name into <c>CREATE DATABASE</c>. The name is checked first, before anything is read.
    /// </summary>
    [Fact]
    public async Task Moving_a_registered_database_to_cnpg_under_a_name_that_escapes_its_quotes_is_refused_first()
    {
        Func<Task> restore = () => Registered().RestoreDumpToCnpgAsync(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Escapes);
        Func<Task> migrate = () => Registered().MigrateDirectlyToCnpgAsync(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Escapes);

        (await restore.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("name");
        (await migrate.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("name");
        NoSqlRan();
    }

    // ── Setup ──

    private CnpgService Cnpg() =>
        new(testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory), gate);

    private RegisteredPostgresService Registered() =>
        new(testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
            new StorageBrowserService(null!), NullLogger<RegisteredPostgresService>.Instance,
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory), gate);

    /// <summary>Not one statement reached a cluster, by any of the three ways SQL is sent.</summary>
    private void NoSqlRan()
    {
        k8s.Verify(x => x.ExecuteSqlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<CancellationToken>()), Times.Never);
        k8s.Verify(x => x.ExecuteSqlInCnpgDatabaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<CancellationToken>()), Times.Never);
        k8s.Verify(x => x.ExecuteSqlInCnpgDatabaseWithOutputAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<CancellationToken>()), Times.Never);
        k8s.Verify(x => x.ExecuteSqlOnPodAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task SeedTenantAsync()
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }

    private async Task SeedCnpgAsync()
    {
        await SeedTenantAsync();
        cnpgId = Guid.NewGuid();

        db.CnpgClusters.Add(new CnpgCluster
        {
            Id = cnpgId, TenantId = tenantId, KubernetesClusterId = clusterId,
            Name = "app-pg", Namespace = "databases", PostgresVersion = "18", StorageSize = "10Gi",
            Status = CnpgClusterStatus.Running,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A database row as an earlier version, or an import, could have left it.</summary>
    private async Task<Guid> StoreCnpgDatabaseAsync(string name, string owner)
    {
        Guid id = Guid.NewGuid();
        db.CnpgDatabases.Add(new CnpgDatabase
        {
            Id = id, CnpgClusterId = cnpgId, Name = name, Owner = owner, Status = CnpgDatabaseStatus.Ready,
        });
        await db.SaveChangesAsync();

        return id;
    }

    private async Task SeedRegisteredAsync()
    {
        await SeedTenantAsync();
        instanceId = Guid.NewGuid();

        db.Set<RegisteredPostgresInstance>().Add(new RegisteredPostgresInstance
        {
            Id = instanceId, TenantId = tenantId, KubernetesClusterId = clusterId,
            Name = "legacy-pg", Namespace = "databases", ServiceName = "legacy-pg", AdminPodName = "legacy-pg-0",
        });
        await db.SaveChangesAsync();
        await vault.SetRegisteredPostgresAdminPasswordAsync(tenantId, instanceId, "admin-pw");
    }

    private async Task<Guid> StoreRegisteredDatabaseAsync(string name, string owner)
    {
        Guid id = Guid.NewGuid();
        db.Set<RegisteredPostgresDatabase>().Add(new RegisteredPostgresDatabase
        {
            Id = id, RegisteredPostgresInstanceId = instanceId, Name = name, Owner = owner,
        });
        await db.SaveChangesAsync();

        return id;
    }
}
