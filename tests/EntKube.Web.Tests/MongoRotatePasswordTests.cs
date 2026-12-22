using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Rotating the password of a MongoDB database's owner, the user the application logs in as.
///
/// <para>The rotation dropped the owner and then created it again with the new password. If the
/// create failed (not primary, a lost connection, anything), the owner was gone: the application
/// could not log in with the old password or the new one. The owner also came back with only
/// readWrite on its database, so any role given to it since was lost. A refusal ended the script
/// with <c>process.exit(1)</c>, and kubectl then kept nothing of what it printed.</para>
///
/// <para>Then the new password went into the vault and stopped there. The Secret in the cluster's
/// namespace and the Secret of every bound deployment kept the old one, which no longer logged in.
/// The Postgres rotation delivers; this one did not, and only the portal's page delivered it
/// afterwards.</para>
///
/// <para>Now the password is changed in place, on the owner that is there, and the owner is created
/// only when it is missing. The script always ends normally. Once the new password is stored, it is
/// delivered to the cluster's namespace and every bound deployment.</para>
/// </summary>
public class MongoRotatePasswordTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private Guid tenantId, clusterId, mongoId;

    public MongoRotatePasswordTests()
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

    /// <summary>
    /// The owner is never dropped from where it logs in. Its password is changed where it stands,
    /// and it is created only if it is not there. The one user that may go is the copy an older
    /// EntKube made in the database itself, and only once the owner in admin has the new password.
    /// </summary>
    [Fact]
    public async Task The_owner_keeps_its_login_while_its_password_changes()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        List<string> scripts = RecordScripts("ENTK_SUCCESS");

        await Mongo().RotateDatabasePasswordAsync(tenantId, mongoId, database.Id);

        string script = scripts.Should().ContainSingle().Subject;
        int changed = script.IndexOf("updateUser", StringComparison.Ordinal);
        int created = script.IndexOf("createUser", StringComparison.Ordinal);
        changed.Should().BeGreaterThan(-1, "the password is changed on the owner that is there");
        created.Should().BeGreaterThan(-1, "an owner that is missing is created");
        script.Should().Contain("getUser(", "the owner is created only when MongoDB does not have it");

        // Every dropUser in the script is of the older copy in the database itself, and comes
        // after the owner in admin has its new password.
        foreach (int at in Occurrences(script, "dropUser"))
        {
            at.Should().BeGreaterThan(Math.Max(changed, created), "nothing is dropped before the new password is set");
            script[..at].Should().EndWith($"getSiblingDB(\"{database.Name}\").",
                "the only user that may be dropped is the copy in the database itself, never the owner in admin");
        }
    }

    [Fact]
    public async Task A_refusal_keeps_the_old_password_and_says_why_in_mongodbs_words()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        string before = (await Mongo().GetDatabaseCredentialsAsync(tenantId, database.Id))["PASSWORD"];
        List<string> scripts = RecordScripts(
            "orders [direct: secondary] test> ENTK_ERROR: MongoServerError: not primary\norders [direct: secondary] test> ");

        Func<Task> rotate = () => Mongo().RotateDatabasePasswordAsync(tenantId, mongoId, database.Id);

        string message = (await rotate.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("MongoServerError: not primary");
        message.Should().NotContain("[direct", "the shell's prompts are noise around the reason");
        (await Mongo().GetDatabaseCredentialsAsync(tenantId, database.Id))["PASSWORD"]
            .Should().Be(before, "MongoDB kept the old password, so the vault must too");
        scripts.Single().Should().NotContain("process.exit(1)", "kubectl would keep nothing of what it printed");
    }

    /// <summary>
    /// The new password reaches the Secret in the cluster's namespace and the Secret of every
    /// deployment bound to the database, as the Postgres rotation does. Otherwise every running
    /// application keeps a password that no longer logs in.
    /// </summary>
    [Fact]
    public async Task A_new_password_reaches_the_cluster_namespace_and_every_bound_deployment()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        Guid bindingId = await BindAsync(database);
        RecordScripts("ENTK_SUCCESS");

        await Mongo().RotateDatabasePasswordAsync(tenantId, mongoId, database.Id);

        string after = (await Mongo().GetDatabaseCredentialsAsync(tenantId, database.Id))["PASSWORD"];
        k8s.Verify(x => x.ApplyManifestAsync(
            It.Is<string>(m => m.Contains("name: app-mongo-orders-credentials") && m.Contains(after)),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        (await db.Set<DatabaseBinding>().AsNoTracking().SingleAsync(b => b.Id == bindingId)).LastSyncedAt
            .Should().NotBeNull("the bound deployment's Secret was written with the new password");
    }

    /// <summary>
    /// Once MongoDB has the new password, the vault keeps it whatever happens next. If delivering it
    /// fails, the person asking is told the password did change, and to deliver it again.
    /// </summary>
    [Fact]
    public async Task A_delivery_that_fails_says_the_password_changed_and_to_deliver_it_again()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        string before = (await Mongo().GetDatabaseCredentialsAsync(tenantId, database.Id))["PASSWORD"];
        List<string> scripts = RecordScripts("ENTK_SUCCESS");
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the server has asked for the client to provide credentials"));

        Func<Task> rotate = () => Mongo().RotateDatabasePasswordAsync(tenantId, mongoId, database.Id);

        string message = (await rotate.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("changed").And.Contain("sync the credentials again")
            .And.Contain("the server has asked for the client to provide credentials");
        string after = (await Mongo().GetDatabaseCredentialsAsync(tenantId, database.Id))["PASSWORD"];
        after.Should().NotBe(before, "MongoDB has the new password");
        scripts.Single().Should().Contain(after, "the vault holds the password MongoDB was given");
    }

    // ── Helpers ──

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    private static IEnumerable<int> Occurrences(string text, string value)
    {
        for (int at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + 1, StringComparison.Ordinal))
        {
            yield return at;
        }
    }

    /// <summary>A database made the way the page makes it, so its credentials are in the vault.</summary>
    private async Task<MongoDatabase> CreatedDatabaseAsync()
    {
        RecordScripts("ENTK_SUCCESS");
        MongoDatabase created = await Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");
        k8s.Invocations.Clear();
        (await vault.GetMongoDatabaseSecretsAsync(tenantId, created.Id)).Should().NotBeEmpty("the test needs a password to rotate");

        return created;
    }

    /// <summary>Every script mongosh is given, answered with what it prints.</summary>
    private List<string> RecordScripts(string output)
    {
        List<string> scripts = [];
        k8s.Setup(x => x.ExecuteMongoWithOutputAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, ChangeIntent, string?, string?, CancellationToken>(
                (_, _, script, _, _, _, _, _) => scripts.Add(script))
            .ReturnsAsync(output);

        return scripts;
    }

    /// <summary>An application deployment in the same tenant, bound to the database.</summary>
    private async Task<Guid> BindAsync(MongoDatabase database)
    {
        Guid customerId = Guid.NewGuid();
        Guid appId = Guid.NewGuid();
        Guid deploymentId = Guid.NewGuid();
        Guid bindingId = Guid.NewGuid();
        Guid environmentId = await db.KubernetesClusters.Where(k => k.Id == clusterId).Select(k => k.EnvironmentId).SingleAsync();

        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Shop AB" });
        await db.SaveChangesAsync();
        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "shop" });
        await db.SaveChangesAsync();
        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = "shop-web", EnvironmentId = environmentId,
            ClusterId = clusterId, Namespace = "shop", Type = DeploymentType.Yaml,
        });
        await db.SaveChangesAsync();
        db.Set<DatabaseBinding>().Add(new DatabaseBinding
        {
            Id = bindingId, MongoDatabaseId = database.Id, AppDeploymentId = deploymentId, KubernetesSecretName = "shop-mongo",
        });
        await db.SaveChangesAsync();

        return bindingId;
    }

    /// <summary>A tenant with a Kubernetes cluster, its kubeconfig in the vault, and a MongoDB cluster on it with its admin password.</summary>
    private async Task SeedAsync()
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        mongoId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.MongoClusters.Add(new MongoCluster
        {
            Id = mongoId, TenantId = tenantId, KubernetesClusterId = clusterId, Name = "app-mongo", Namespace = "databases",
            MongoVersion = "8.0.12", StorageSize = "10Gi", Status = MongoClusterStatus.Running,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);

        // The rotation logs in as the cluster's admin, as the page's create left it.
        await vault.SetMongoClusterSecretAsync(tenantId, mongoId, "ADMIN_PASSWORD", "admin-password",
            "app-mongo-admin-password", "databases");
    }
}
