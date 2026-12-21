using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Deleting a database from a MongoDB cluster, when MongoDB does not drop its owner.
///
/// <para>Deleting a database drops its owner, the user the application logs in as. The service
/// sent <c>dropUser</c> and never looked at the answer. Whatever MongoDB said ("not primary", or
/// "not authorized" with a wrong admin password), EntKube went on: it removed the database's
/// record and its credentials from the vault, and called the delete done. The owner was still on
/// the server and could still log in, and nothing in EntKube showed it any more.</para>
///
/// <para>Now the script reports whether the owner was dropped, in what it prints. A refusal keeps
/// the record and the credentials, and comes back in MongoDB's own words. An owner that is already
/// gone counts as dropped, so a delete that was half done before can be finished.</para>
/// </summary>
public class MongoDeleteDatabaseTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private Guid tenantId, clusterId, mongoId;

    public MongoDeleteDatabaseTests()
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

    [Fact]
    public async Task An_owner_the_cluster_will_not_drop_keeps_the_database_and_says_why_in_mongodbs_words()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        Answers("orders [direct: secondary] test> ENTK_ERROR: MongoServerError: not primary\norders [direct: secondary] test> ");

        Func<Task> delete = () => Mongo().DeleteDatabaseAsync(tenantId, mongoId, database.Id);

        string message = (await delete.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("MongoServerError: not primary", "the person asking needs MongoDB's reason");
        message.Should().NotContain("[direct", "the shell's prompts are noise around the reason");
        (await db.MongoDatabases.AnyAsync(d => d.Id == database.Id)).Should().BeTrue("the owner is still there, so the database is too");
        (await vault.GetMongoDatabaseSecretsAsync(tenantId, database.Id)).Should().NotBeEmpty("the owner can still log in with them");
    }

    [Fact]
    public async Task A_delete_whose_command_fails_keeps_the_database()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        k8s.Setup(x => x.ExecuteMongoWithOutputAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("kubectl failed (exit 1): error: unable to upgrade connection"));

        Func<Task> delete = () => Mongo().DeleteDatabaseAsync(tenantId, mongoId, database.Id);

        await delete.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unable to upgrade connection*");
        (await db.MongoDatabases.AnyAsync(d => d.Id == database.Id)).Should().BeTrue();
        (await vault.GetMongoDatabaseSecretsAsync(tenantId, database.Id)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task An_owner_that_is_dropped_takes_the_database_and_its_credentials_with_it()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        Answers("ENTK_SUCCESS");

        await Mongo().DeleteDatabaseAsync(tenantId, mongoId, database.Id);

        (await db.MongoDatabases.AnyAsync(d => d.Id == database.Id)).Should().BeFalse();
        (await vault.GetMongoDatabaseSecretsAsync(tenantId, database.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// A delete that dropped the owner and then failed before it removed the record leaves an owner
    /// MongoDB no longer has. Asking again must finish the job, not fail on "user not found" forever.
    /// </summary>
    [Fact]
    public async Task The_script_counts_an_owner_that_is_already_gone_as_dropped()
    {
        await SeedAsync();
        MongoDatabase database = await CreatedDatabaseAsync();
        List<string> scripts = [];
        k8s.Setup(x => x.ExecuteMongoWithOutputAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, ChangeIntent, string?, string?, CancellationToken>(
                (_, _, script, _, _, _, _, _) => scripts.Add(script))
            .ReturnsAsync("ENTK_SUCCESS");

        await Mongo().DeleteDatabaseAsync(tenantId, mongoId, database.Id);

        string script = scripts.Should().ContainSingle().Subject;
        script.Should().Contain("UserNotFound", "MongoDB's code for an owner that is already gone");
        script.Should().Contain("ENTK_SUCCESS").And.Contain("ENTK_ERROR");
        script.Should().NotContain("process.exit(1)", "kubectl would keep nothing of what it printed");
    }

    // ── Helpers ──

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    /// <summary>A database made the way the page makes it, so its credentials are in the vault.</summary>
    private async Task<MongoDatabase> CreatedDatabaseAsync()
    {
        Answers("ENTK_SUCCESS");
        MongoDatabase created = await Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");
        k8s.Invocations.Clear();
        (await vault.GetMongoDatabaseSecretsAsync(tenantId, created.Id)).Should().NotBeEmpty("the test needs credentials to keep or remove");

        return created;
    }

    /// <summary>What mongosh prints, one answer per script, in order.</summary>
    private void Answers(params string[] outputs)
    {
        Moq.Language.ISetupSequentialResult<Task<string>> sequence = k8s.SetupSequence(x => x.ExecuteMongoWithOutputAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ChangeIntent>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()));

        foreach (string output in outputs)
        {
            sequence = sequence.ReturnsAsync(output);
        }
    }

    /// <summary>A tenant with a Kubernetes cluster, its kubeconfig in the vault, and a MongoDB cluster on it.</summary>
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
    }
}
