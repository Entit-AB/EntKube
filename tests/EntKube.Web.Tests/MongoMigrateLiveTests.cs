using System.Diagnostics;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The page's "Migrate" on one database, against a real cluster running the real MongoDB Community
/// Operator: two replica sets of one tenant, each in a namespace of its own, as the page creates them.
///
/// <para>The migration is a Job that dumps the database from one replica set and loads it into the
/// other. It runs beside the source, and it needs the target's admin password to load anything. Only
/// a real cluster says whether the Job can get hold of that password at all; a mocked cluster accepts
/// any manifest.</para>
///
/// <para>These no-op unless <c>ENTKUBE_MONGO_TEST_KUBECONFIG</c> names a kubeconfig file, as
/// <see cref="MongoLiveTests"/> do. The namespaces each run makes are left behind for inspection.</para>
/// </summary>
public sealed class MongoMigrateLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? KubeconfigPath => System.Environment.GetEnvironmentVariable("ENTKUBE_MONGO_TEST_KUBECONFIG");

    private readonly InterceptingTestDb testDb = new InterceptingTestDb(Convert.FromBase64String(TestServices.TestRootKeyBase64));

    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    /// <summary>One replica set that stands and answers, and how to talk to it as its admin.</summary>
    private sealed record ReplicaSet(MongoCluster Created, string Name, string Ns, string AdminPassword);

    /// <summary>
    /// A database is migrated from one replica set to another in a different namespace, the way the
    /// page offers it for any two clusters of the tenant. What was written in the source must be
    /// readable in the target afterwards.
    /// </summary>
    [Fact]
    public async Task A_database_migrated_to_a_cluster_in_another_namespace_arrives_there()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        // One tenant, one Kubernetes cluster, and two replica sets on it, each in a namespace of
        // its own. One member each is enough: the question is about the Job, not about elections.

        (MongoService sut, IClusterClient cluster, Guid tenantId, Guid clusterId) = await StandUpTenantAsync();
        string suffix = Guid.NewGuid().ToString("N")[..6];

        ReplicaSet source = await StandUpReplicaSetAsync(sut, cluster, tenantId, clusterId, $"mongo-migsrc-{suffix}", $"src{suffix}");
        ReplicaSet target = await StandUpReplicaSetAsync(sut, cluster, tenantId, clusterId, $"mongo-migdst-{suffix}", $"dst{suffix}");

        // The source has a database with something in it, written by its owner the way an
        // application would.

        MongoDatabase shop = await sut.CreateDatabaseAsync(tenantId, source.Created.Id, "shop");
        Dictionary<string, string> credentials = await sut.GetDatabaseCredentialsAsync(tenantId, shop.Id);
        string written = await RunMongoshAsync(cluster, source, ["mongosh", credentials["CONNECTION_STRING"], "--quiet"],
            "db.marker.insertOne({ _id: 1, note: 'migrated' }); print('ENTK_WROTE:' + db.marker.countDocuments());");
        written.Should().Contain("ENTK_WROTE:1", "without data in the source the test proves nothing");

        // The page's Migrate, into the other replica set under the same name.

        await sut.MigrateDatabaseAsync(tenantId, source.Created.Id, shop.Id, target.Created.Id, "shop");

        string job = await WaitForJobAsync(cluster, source.Ns, TimeSpan.FromMinutes(6));

        // What the source held is now in the target.

        string read = await RunMongoshAsync(cluster, target, AdminMongosh(target),
            "print('ENTK_MARKERS:' + db.getSiblingDB('shop').marker.countDocuments({ note: 'migrated' }));");
        output.WriteLine($"in the target: {read.Trim()}");

        // Both are reported, so a failure says whether the Job never ran, or ran and lost the data.
        List<string> problems = [];

        if (job != "succeeded")
        {
            problems.Add($"the migration Job did not succeed: {job}");
        }

        if (!read.Contains("ENTK_MARKERS:1", StringComparison.Ordinal))
        {
            problems.Add($"the database did not arrive in the target: {read.Trim()}");
        }

        problems.Should().BeEmpty("a migration into another namespace must run and carry the data over");
    }

    // ── Standing up the tenant and its replica sets ──

    /// <summary>
    /// A tenant with a Kubernetes cluster that has the operator installed and its kubeconfig in the
    /// vault, and the service the page uses, wired to it.
    /// </summary>
    private async Task<(MongoService Sut, IClusterClient Cluster, Guid TenantId, Guid ClusterId)> StandUpTenantAsync()
    {
        string kubeconfig = await File.ReadAllTextAsync(KubeconfigPath!);
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), clusterId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "live" });
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = envId, Name = "live", ApiServerUrl = "https://live",
            });
            db.ClusterComponents.Add(new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = clusterId, Name = "mongodb-community-operator",
                HelmChartName = "community-operator", HelmChartVersion = "0.13.0", ComponentType = "HelmChart",
                Namespace = "mongodb-system", Status = Data.ComponentStatus.Installed,
            });

            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, kubeconfig);

        ClusterChangeGate gate = new ClusterChangeGate(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("mongo-migrate-live-test");

        KubernetesClientFactory k8s = new KubernetesClientFactory(
            gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ClusterClientFactory clients = new ClusterClientFactory(testDb.Factory, k8s);
        IClusterClient cluster = (await clients.ForAsync(tenantId, clusterId))!;

        MongoService sut = new MongoService(
            testDb.Factory, vault, clients,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory), gate);

        return (sut, cluster, tenantId, clusterId);
    }

    /// <summary>A one-member replica set created the way the page creates one, once it is Running and has a primary.</summary>
    private async Task<ReplicaSet> StandUpReplicaSetAsync(
        MongoService sut, IClusterClient cluster, Guid tenantId, Guid clusterId, string ns, string name)
    {
        output.WriteLine($"namespace {ns}, cluster {name}");

        MongoCluster created = await sut.CreateClusterAsync(
            tenantId, clusterId, name, ns, members: 1, storageSize: "1Gi",
            storageLinkId: null, backupSchedule: null, mongoVersion: "8.0.12");

        await WaitForRunningAsync(cluster, ns, name, TimeSpan.FromMinutes(15));

        VaultService vault = testDb.CreateVaultService();
        string adminPassword = (await vault.GetMongoClusterSecretValueAsync(tenantId, created.Id, "ADMIN_PASSWORD"))!;
        ReplicaSet set = new ReplicaSet(created, name, ns, adminPassword);

        // Running is the operator's word; a primary is what a write needs.

        Stopwatch waited = Stopwatch.StartNew();
        string last = "";

        while (waited.Elapsed < TimeSpan.FromMinutes(5))
        {
            try
            {
                last = await RunMongoshAsync(cluster, set, AdminMongosh(set), "print('ENTK_PRIMARY:' + db.hello().isWritablePrimary);");

                if (last.Contains("ENTK_PRIMARY:true", StringComparison.Ordinal))
                {
                    return set;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"{name} had no primary within 5 minutes; last answer: {last}");
    }

    /// <summary>Waits until the operator reports the replica set Running, or fails with what it reported last.</summary>
    private async Task WaitForRunningAsync(IClusterClient cluster, string ns, string name, TimeSpan limit)
    {
        Stopwatch waited = Stopwatch.StartNew();
        string phase = "";

        while (waited.Elapsed < limit)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(await cluster.GetJsonAsync(
                    $"mongodbcommunity.mongodbcommunity.mongodb.com/{name}", ns));

                phase = doc.RootElement.TryGetProperty("status", out JsonElement status)
                    && status.TryGetProperty("phase", out JsonElement p) ? p.GetString() ?? "" : "";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                phase = ex.Message;
            }

            if (phase == "Running")
            {
                output.WriteLine($"{name} Running after {waited.Elapsed.TotalSeconds:F0}s");
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(10));
        }

        throw new TimeoutException($"{name} was not Running within {limit.TotalMinutes:F0} minutes; last phase '{phase}'.");
    }

    // ── The migration Job ──

    /// <summary>
    /// Waits for the migration Job in the source namespace to finish, and says how it ended:
    /// "succeeded", "failed", or, when it never got that far, why its pod is still waiting.
    /// </summary>
    private async Task<string> WaitForJobAsync(IClusterClient cluster, string ns, TimeSpan limit)
    {
        Stopwatch waited = Stopwatch.StartNew();
        string last = "no Job yet";

        while (waited.Elapsed < limit)
        {
            try
            {
                using JsonDocument jobs = JsonDocument.Parse(await cluster.GetJsonAsync(
                    "jobs.batch", ns, "entkube.io/db-migration-target"));

                foreach (JsonElement job in jobs.RootElement.GetProperty("items").EnumerateArray())
                {
                    JsonElement status = job.GetProperty("status");

                    if (status.TryGetProperty("succeeded", out JsonElement s) && s.GetInt32() > 0)
                    {
                        output.WriteLine($"migration Job succeeded after {waited.Elapsed.TotalSeconds:F0}s");
                        return "succeeded";
                    }

                    if (status.TryGetProperty("failed", out JsonElement f) && f.GetInt32() > 0 && !status.TryGetProperty("active", out _))
                    {
                        output.WriteLine($"migration Job failed: {status}");
                        return "failed";
                    }
                }

                last = await PodWaitingReasonsAsync(cluster, ns);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        output.WriteLine($"migration Job did not finish within {limit.TotalMinutes:F0} minutes: {last}");
        return $"unfinished: {last}";
    }

    /// <summary>
    /// Why the migration pod's containers are waiting, if they are: the reason and Kubernetes's message.
    /// The Job's pods carry only the labels Kubernetes gives every Job's pods, and no other Job runs here.
    /// </summary>
    private static async Task<string> PodWaitingReasonsAsync(IClusterClient cluster, string ns)
    {
        using JsonDocument pods = JsonDocument.Parse(await cluster.GetJsonAsync("pods", ns, "job-name"));
        List<string> reasons = [];

        foreach (JsonElement pod in pods.RootElement.GetProperty("items").EnumerateArray())
        {
            JsonElement status = pod.GetProperty("status");

            foreach (string kind in new[] { "initContainerStatuses", "containerStatuses" })
            {
                if (!status.TryGetProperty(kind, out JsonElement containers))
                {
                    continue;
                }

                foreach (JsonElement c in containers.EnumerateArray())
                {
                    if (c.GetProperty("state").TryGetProperty("waiting", out JsonElement waiting))
                    {
                        string reason = waiting.TryGetProperty("reason", out JsonElement r) ? r.GetString() ?? "" : "";
                        string message = waiting.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : "";
                        reasons.Add($"{c.GetProperty("name").GetString()}: {reason} {message}".Trim());
                    }
                }
            }
        }

        return reasons.Count == 0 ? "no waiting containers" : string.Join("; ", reasons);
    }

    // ── Talking to a replica set ──

    private static string[] AdminMongosh(ReplicaSet set) =>
        ["mongosh", "--quiet", "--username", "admin", "--password", set.AdminPassword, "--authenticationDatabase", "admin"];

    /// <summary>A script run by mongosh in the replica set's first member.</summary>
    private static Task<string> RunMongoshAsync(IClusterClient cluster, ReplicaSet set, IReadOnlyList<string> command, string script) =>
        cluster.RunCommandOnPodWithStdinAsync($"{set.Name}-0", set.Ns, command, script, ChangeIntent.Change, container: "mongod");
}
