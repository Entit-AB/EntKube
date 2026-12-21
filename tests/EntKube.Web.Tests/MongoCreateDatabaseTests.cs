using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Adding a database to a MongoDB cluster, when the cluster does not make it.
///
/// <para>The service wrote the database's record, "Creating", before it asked the cluster for
/// anything, and left it there when the cluster could not be reached or refused the owner. The
/// record was listed as if the database existed, and since a cluster's database names are unique,
/// it refused the retry under the same name. And the refusal itself never reached the person
/// asking: the script ended with exit code 1, kubectl turned that into "kubectl failed (exit 1)",
/// and what MongoDB had said — "not primary", for one — was lost with the script's output.</para>
///
/// <para>Now a database that was not made leaves nothing behind, so the retry goes through, and
/// the refusal comes back in MongoDB's own words.</para>
/// </summary>
public class MongoCreateDatabaseTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();

    private Guid tenantId, clusterId, mongoId;

    public MongoCreateDatabaseTests()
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
    public async Task A_database_on_a_cluster_entkube_cannot_reach_leaves_nothing_behind()
    {
        await SeedAsync(withKubeconfig: false);

        Func<Task> create = () => Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");

        await create.Should().ThrowAsync<InvalidOperationException>();
        (await db.MongoDatabases.AnyAsync()).Should().BeFalse("a database that was never made must not be listed");
    }

    [Fact]
    public async Task An_owner_the_cluster_refuses_leaves_nothing_behind_and_says_why_in_mongodbs_words()
    {
        await SeedAsync();
        Answers(
            "orders [direct: secondary] test> ENTK_ERROR: MongoServerError: not primary\norders [direct: secondary] test> ",
            "ENTK_SUCCESS");

        Func<Task> create = () => Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");

        string message = (await create.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("MongoServerError: not primary", "the person asking needs MongoDB's reason");
        message.Should().NotContain("[direct", "the shell's prompts are noise around the reason");
        (await db.MongoDatabases.AnyAsync()).Should().BeFalse("a database that was never made must not be listed");

        MongoDatabase retried = await Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");

        retried.Status.Should().Be(MongoDatabaseStatus.Ready, "the retry under the same name must go through");
        (await db.MongoDatabases.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_create_whose_command_fails_leaves_nothing_behind_and_the_retry_goes_through()
    {
        await SeedAsync();
        k8s.SetupSequence(x => x.ExecuteMongoWithOutputAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("kubectl failed (exit 1): error: unable to upgrade connection"))
            .ReturnsAsync("ENTK_SUCCESS");

        Func<Task> create = () => Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");

        await create.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unable to upgrade connection*");
        (await db.MongoDatabases.AnyAsync()).Should().BeFalse("a database that was never made must not be listed");

        MongoDatabase retried = await Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");

        retried.Status.Should().Be(MongoDatabaseStatus.Ready, "the retry under the same name must go through");
    }

    /// <summary>
    /// kubectl reports a script that ends with a non-zero exit code as "kubectl failed (exit 1)"
    /// and keeps nothing of what it printed, so the script must end normally and say in what it
    /// prints whether the owner was made.
    /// </summary>
    [Fact]
    public async Task The_script_reports_a_refusal_in_what_it_prints_not_in_its_exit_code()
    {
        await SeedAsync();
        List<string> scripts = [];
        k8s.Setup(x => x.ExecuteMongoWithOutputAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, ChangeIntent, string?, string?, CancellationToken>(
                (_, _, script, _, _, _, _, _) => scripts.Add(script))
            .ReturnsAsync("ENTK_SUCCESS");

        await Mongo().CreateDatabaseAsync(tenantId, mongoId, "orders");

        scripts.Should().ContainSingle().Which.Should().NotContain("process.exit(1)");
    }

    // ── Helpers ──

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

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

    /// <summary>A tenant with a Kubernetes cluster, its kubeconfig in the vault unless told not to, and a MongoDB cluster on it.</summary>
    private async Task SeedAsync(bool withKubeconfig = true)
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

        if (withKubeconfig)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        }
    }
}
