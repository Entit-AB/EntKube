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
/// MongoDB clusters as the Databases tab runs them, against a real cluster running the real MongoDB
/// Community Operator: real kubectl, real replica sets, real mongosh, and nothing mocked below
/// <see cref="MongoService"/>.
///
/// <para>A replica set has one primary, and it does not stay put: a restart, a node going away or
/// an election moves it to another member. Every other test of these actions mocks the cluster, and
/// a mock answers the same whichever member is primary, so only a real replica set can say whether
/// what EntKube asks of it still works once the primary has moved.</para>
///
/// <para>These no-op unless <c>ENTKUBE_MONGO_TEST_KUBECONFIG</c> names a kubeconfig file. The
/// cluster needs the MongoDB Community Operator (chart <c>mongodb/community-operator</c>) watching
/// every namespace. The restore test also needs an S3 store at
/// <c>seaweedfs.s3.svc.cluster.local:8333</c> with a bucket <c>mongo-backups</c> (access key
/// <c>entkube</c>, secret key <c>entkube-repro-secret</c>). The namespace each run makes is left
/// behind for inspection; the kind cluster is disposable.</para>
/// </summary>
public sealed class MongoLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? KubeconfigPath => System.Environment.GetEnvironmentVariable("ENTKUBE_MONGO_TEST_KUBECONFIG");

    private readonly InterceptingTestDb testDb = new InterceptingTestDb(Convert.FromBase64String(TestServices.TestRootKeyBase64));

    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    /// <summary>Everything a test needs once the replica set stands and answers.</summary>
    private sealed record Stage(
        MongoService Sut, IClusterClient Cluster, Guid TenantId, MongoCluster Created, string Name, string Ns, string AdminPassword);

    /// <summary>
    /// The page's "Add database" on a replica set whose primary is no longer its first member. The
    /// database's owner is a user, and users are written on the primary; wherever the primary is,
    /// the owner must come out of it able to log in and write.
    /// </summary>
    [Fact]
    public async Task A_database_is_created_whichever_member_is_primary()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpReplicaSetAsync("mongo-primary");
        (MongoService sut, IClusterClient cluster, Guid tenantId, MongoCluster created, string name, string ns, string _) = stage;

        // The primary moves, as it does after any restart or election: the first member steps down
        // and another is elected. Without that the test proves nothing, so it is checked.
        await StepDownFirstMemberAsync(stage);

        string primary = await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(2));
        output.WriteLine($"primary after the step-down: {primary}");
        primary.Should().NotStartWith($"{name}-0.", "the first member stepped down; without that the test proves nothing");

        // The database, exactly as the page creates it.
        MongoDatabase database;

        try
        {
            database = await sut.CreateDatabaseAsync(tenantId, created.Id, "shop");
        }
        catch (Exception ex)
        {
            output.WriteLine($"CreateDatabaseAsync threw: {ex.Message}");
            throw;
        }

        database.Status.Should().Be(MongoDatabaseStatus.Ready);

        // The owner, with the credentials EntKube delivers, logs in to the replica set and writes.
        Dictionary<string, string> credentials = await sut.GetDatabaseCredentialsAsync(tenantId, database.Id);
        string written = await MongoshAsync(stage, credentials["CONNECTION_STRING"],
            "db.marker.insertOne({ _id: 1, note: 'first' }); print('ENTK_WROTE:' + db.marker.countDocuments());");
        output.WriteLine($"the owner's write: {written.Trim()}");

        written.Should().Contain("ENTK_WROTE:1", "the owner EntKube created must be able to write to its database");
    }

    /// <summary>
    /// The page's "Delete database", for real. Its owner must be gone afterwards: the connection
    /// string EntKube delivered no longer logs in. And a database whose owner is already gone (a
    /// delete that dropped the owner and failed before removing the record) is deleted when asked
    /// again, instead of failing on "user not found" forever.
    /// </summary>
    [Fact]
    public async Task A_deleted_database_takes_its_owner_with_it_and_one_already_without_an_owner_is_deleted_too()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpReplicaSetAsync("mongo-delete");
        (MongoService sut, IClusterClient _, Guid tenantId, MongoCluster created, string _, string _, string _) = stage;

        // A database, its owner able to write, then deleted.
        MongoDatabase shop = await sut.CreateDatabaseAsync(tenantId, created.Id, "shop");
        string connection = (await sut.GetDatabaseCredentialsAsync(tenantId, shop.Id))["CONNECTION_STRING"];
        (await MongoshAsync(stage, connection, "db.marker.insertOne({ _id: 1 }); print('ENTK_WROTE');"))
            .Should().Contain("ENTK_WROTE", "the owner must work before it is dropped, or its failing after proves nothing");

        await sut.DeleteDatabaseAsync(tenantId, created.Id, shop.Id);

        string afterDelete;

        try
        {
            afterDelete = await MongoshAsync(stage, connection, "db.marker.countDocuments(); print('ENTK_STILL_IN');");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            afterDelete = ex.Message;
        }

        output.WriteLine($"the dropped owner's login: {afterDelete.Split('\n')[0]}");
        afterDelete.Should().NotContain("ENTK_STILL_IN", "a deleted database's owner must not log in any more");

        // A second database whose owner is dropped behind EntKube's back, on the primary, and
        // then deleted through EntKube.
        MongoDatabase cart = await sut.CreateDatabaseAsync(tenantId, created.Id, "cart");
        string primaryPod = (await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(2))).Split('.')[0];
        string dropped = await AdminMongoshOnPodAsync(stage, primaryPod,
            $"db.getSiblingDB('admin').dropUser('{cart.Owner}'); print('ENTK_DROPPED');");
        dropped.Should().Contain("ENTK_DROPPED");

        await sut.DeleteDatabaseAsync(tenantId, created.Id, cart.Id);

        (await sut.GetClustersAsync(tenantId)).Single().Databases.Select(d => d.Name)
            .Should().NotContain(["shop", "cart"], "both databases were deleted");
    }

    /// <summary>
    /// The page's "Rotate password", for real. The password changes in place: a role the owner was
    /// given after it was created is still there, which a drop and a create again would lose. The
    /// new password logs in and writes; the old one no longer logs in; and the Secret EntKube
    /// keeps in the cluster's namespace holds the new password.
    /// </summary>
    [Fact]
    public async Task A_rotated_password_changes_in_place_and_reaches_the_clusters_secret()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpReplicaSetAsync("mongo-rotate");
        (MongoService sut, IClusterClient cluster, Guid tenantId, MongoCluster created, string name, string ns, string _) = stage;

        MongoDatabase shop = await sut.CreateDatabaseAsync(tenantId, created.Id, "shop");
        string oldConnection = (await sut.GetDatabaseCredentialsAsync(tenantId, shop.Id))["CONNECTION_STRING"];

        // A role given to the owner after it was created, as someone might give it by hand.
        string primaryPod = (await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(2))).Split('.')[0];
        (await AdminMongoshOnPodAsync(stage, primaryPod,
            $"db.getSiblingDB('admin').grantRolesToUser('{shop.Owner}', [{{ role: 'read', db: 'reports' }}]); print('ENTK_GRANTED');"))
            .Should().Contain("ENTK_GRANTED");

        await sut.RotateDatabasePasswordAsync(tenantId, created.Id, shop.Id);

        Dictionary<string, string> after = await sut.GetDatabaseCredentialsAsync(tenantId, shop.Id);
        after["CONNECTION_STRING"].Should().NotBe(oldConnection, "the rotation stored a new password");

        // The new password logs in and writes.
        (await MongoshAsync(stage, after["CONNECTION_STRING"], "db.marker.insertOne({ _id: 1 }); print('ENTK_WROTE');"))
            .Should().Contain("ENTK_WROTE", "the owner logs in with the new password");

        // The old one does not.
        string oldLogin;

        try
        {
            oldLogin = await MongoshAsync(stage, oldConnection, "db.marker.countDocuments(); print('ENTK_STILL_IN');");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            oldLogin = ex.Message;
        }

        output.WriteLine($"the old password's login: {oldLogin.Split('\n')[0]}");
        oldLogin.Should().NotContain("ENTK_STILL_IN", "a rotated password must not log in any more");

        // The role given by hand survived, so the owner was changed, not dropped and made again.
        primaryPod = (await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(2))).Split('.')[0];
        string roles = await AdminMongoshOnPodAsync(stage, primaryPod,
            $"print('ENTK_ROLES:' + JSON.stringify(db.getSiblingDB('admin').getUser('{shop.Owner}').roles));");
        output.WriteLine($"the owner's roles: {roles.Trim()}");
        roles.Should().Contain("reports", "the password changes in place; the owner keeps every role it has");

        // The Secret in the cluster's namespace has the new password, not the old one.
        (await cluster.GetSecretValueAsync($"{name}-shop-credentials", "PASSWORD", ns))
            .Should().Be(after["PASSWORD"], "the rotation delivers what it stored");
    }

    /// <summary>
    /// The page's "Restore", of a backup taken before a database was added and before another
    /// database's password was rotated. A backup is a dump of the whole deployment, the admin
    /// database's users with it, and it is put back with <c>mongorestore --drop</c>. What the people
    /// using these databases need afterwards is that the logins EntKube handed out — the ones in the
    /// vault and in each database's Secret — still log in.
    /// </summary>
    [Fact]
    public async Task A_restore_keeps_the_logins_handed_out_since_the_backup()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpReplicaSetAsync("mongo-restore", withBackupStorage: true);
        (MongoService sut, IClusterClient _, Guid tenantId, MongoCluster created, string _, string _, string _) = stage;

        // Before the backup: a database with one order in it.
        MongoDatabase shop = await sut.CreateDatabaseAsync(tenantId, created.Id, "shop");
        string shopAtBackup = (await sut.GetDatabaseCredentialsAsync(tenantId, shop.Id))["CONNECTION_STRING"];
        (await MongoshAsync(stage, shopAtBackup, "db.orders.insertOne({ _id: 'before' }); print('ENTK_WROTE');"))
            .Should().Contain("ENTK_WROTE");

        MongoBackup backup = await sut.BackupAsync(tenantId, created.Id);
        await WaitForJobAsync(stage, backup.Name, TimeSpan.FromMinutes(10));

        // After the backup: another database, and the first one's password rotated.
        MongoDatabase reports = await sut.CreateDatabaseAsync(tenantId, created.Id, "reports");
        await sut.RotateDatabasePasswordAsync(tenantId, created.Id, shop.Id);

        string shopNow = (await sut.GetDatabaseCredentialsAsync(tenantId, shop.Id))["CONNECTION_STRING"];
        string reportsNow = (await sut.GetDatabaseCredentialsAsync(tenantId, reports.Id))["CONNECTION_STRING"];

        HashSet<string> jobsBefore = await JobNamesAsync(stage);
        await sut.RestoreAsync(tenantId, created.Id, backup.Id);

        string restoreJob = await WaitForNewJobAsync(stage, jobsBefore, $"{stage.Name}-restore-", TimeSpan.FromMinutes(2));
        await WaitForJobAsync(stage, restoreJob, TimeSpan.FromMinutes(10));

        // The data came back: that part of a restore is not in question.
        string primaryPod = (await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(5))).Split('.')[0];
        (await AdminMongoshOnPodAsync(stage, primaryPod,
            "print('ENTK_ORDERS:' + db.getSiblingDB('shop').orders.countDocuments());"))
            .Should().Contain("ENTK_ORDERS:1");

        // Who still logs in, with what EntKube has handed out.
        string shopLogin = await LoginAsync(stage, shopNow);
        string reportsLogin = await LoginAsync(stage, reportsNow);
        string users = await AdminMongoshOnPodAsync(stage, primaryPod,
            "print('ENTK_USERS:' + JSON.stringify(db.getSiblingDB('admin').getUsers().users.map(u => u.user)));");

        output.WriteLine($"shop's current password after the restore: {shopLogin}");
        output.WriteLine($"reports' owner after the restore: {reportsLogin}");
        output.WriteLine($"users after the restore: {users.Trim()}");

        using (new FluentAssertions.Execution.AssertionScope())
        {
            shopLogin.Should().Contain("ENTK_IN", "the password in the vault and the Secret is the one the app logs in with");
            reportsLogin.Should().Contain("ENTK_IN", "a database added after the backup keeps its owner");
        }
    }

    /// <summary>
    /// The page's "Upgrade", given an older version than the cluster runs, as its free-text field
    /// allows. A MongoDB binary will not start on data files whose feature compatibility version is
    /// newer than it knows, so stepping 8.0 back to 7.0 by changing the version alone can only work
    /// if the compatibility version is moved back first. What the operator needs afterwards is a
    /// replica set that still answers with its data in it: either the downgrade is refused before
    /// anything changes, or it is carried out safely.
    /// </summary>
    [Fact]
    public async Task Asking_for_an_older_version_leaves_a_replica_set_that_still_answers()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpReplicaSetAsync("mongo-downgrade");
        (MongoService sut, IClusterClient _, Guid tenantId, MongoCluster created, string _, string _, string _) = stage;

        MongoDatabase shop = await sut.CreateDatabaseAsync(tenantId, created.Id, "shop");
        string shopLogin = (await sut.GetDatabaseCredentialsAsync(tenantId, shop.Id))["CONNECTION_STRING"];
        (await MongoshAsync(stage, shopLogin, "db.orders.insertOne({ _id: 'kept' }); print('ENTK_WROTE');"))
            .Should().Contain("ENTK_WROTE");

        string fcv = await AdminMongoshOnPodAsync(stage, (await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(2))).Split('.')[0],
            "print('ENTK_FCV:' + db.adminCommand({ getParameter: 1, featureCompatibilityVersion: 1 }).featureCompatibilityVersion.version);");
        output.WriteLine($"feature compatibility version before: {fcv.Trim()}");

        string outcome;

        try
        {
            await sut.UpgradeClusterAsync(tenantId, created.Id, "7.0.14");
            outcome = "applied";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = $"refused: {ex.Message}";
        }

        output.WriteLine($"asking for 7.0.14: {outcome}");

        // Carried out or not, the replica set must settle Running: every member up. A member that
        // cannot open its data leaves the operator waiting, the set short of a member, and the
        // cluster Pending.
        string settled;

        try
        {
            await WaitForRunningAsync(stage.Cluster, stage.Ns, stage.Name, outcome == "applied" ? TimeSpan.FromMinutes(8) : TimeSpan.FromMinutes(1));
            settled = "Running";
        }
        catch (TimeoutException ex)
        {
            settled = ex.Message;
        }

        output.WriteLine($"afterwards: {settled}");

        string pods = await stage.Cluster.GetJsonAsync("pods", stage.Ns, $"app={stage.Name}-svc");
        using (JsonDocument doc = JsonDocument.Parse(pods))
        {
            foreach (JsonElement pod in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                string podName = pod.GetProperty("metadata").GetProperty("name").GetString()!;
                string states = string.Join(", ", pod.GetProperty("status").TryGetProperty("containerStatuses", out JsonElement cs)
                    ? cs.EnumerateArray().Select(c => $"{c.GetProperty("name").GetString()} ready={c.GetProperty("ready").GetBoolean()} restarts={c.GetProperty("restartCount").GetInt32()}")
                    : []);
                output.WriteLine($"{podName}: {states}");
            }
        }

        // Whatever happened, the data must still be there to read.
        string read;

        try
        {
            string primary = (await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(3))).Split('.')[0];
            read = await AdminMongoshOnPodAsync(stage, primary,
                "print('ENTK_ORDERS:' + db.getSiblingDB('shop').orders.countDocuments());");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            read = ex.Message.Split('\n')[0];
        }

        output.WriteLine($"reading the data afterwards: {read.Trim()}");

        // Both are reported, so a failure says whether the set was short of a member, unreadable,
        // or both.
        List<string> problems = [];

        if (settled != "Running")
        {
            problems.Add($"not every member can open its data: {settled}");
        }

        if (!read.Contains("ENTK_ORDERS:1", StringComparison.Ordinal))
        {
            problems.Add($"the replica set does not answer with its data: {read.Trim()}");
        }

        problems.Should().BeEmpty("the replica set must still stand and answer, with its data in it");
    }

    // ── Standing up a replica set ──

    /// <summary>
    /// A tenant, a Kubernetes cluster with the operator installed and its kubeconfig in the vault,
    /// and a three-member replica set created through the service the way the page does, running.
    /// </summary>
    private async Task<Stage> StandUpReplicaSetAsync(string prefix, bool withBackupStorage = false)
    {
        string kubeconfig = await File.ReadAllTextAsync(KubeconfigPath!);

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string ns = $"{prefix}-{suffix}";
        string name = $"orders{suffix}";

        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), clusterId = Guid.NewGuid();
        Guid? storageLinkId = withBackupStorage ? Guid.NewGuid() : null;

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

            // Backups go to the S3 store in the cluster, as a storage link the tenant set up.
            if (storageLinkId is Guid link)
            {
                db.StorageLinks.Add(new StorageLink
                {
                    Id = link, TenantId = tenantId, EnvironmentId = envId, Provider = StorageProvider.MinIO,
                    Name = "repro backups", Endpoint = "http://seaweedfs.s3.svc.cluster.local:8333",
                    BucketName = "mongo-backups", Region = "us-east-1",
                });
            }

            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, kubeconfig);

        if (storageLinkId is Guid linked)
        {
            await vault.SetStorageLinkSecretAsync(tenantId, linked, "ACCESS_KEY", "entkube");
            await vault.SetStorageLinkSecretAsync(tenantId, linked, "SECRET_KEY", "entkube-repro-secret");
        }

        ClusterChangeGate gate = new ClusterChangeGate(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("mongo-live-test");

        KubernetesClientFactory k8s = new KubernetesClientFactory(
            gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ClusterClientFactory clients = new ClusterClientFactory(testDb.Factory, k8s);
        IClusterClient cluster = (await clients.ForAsync(tenantId, clusterId))!;

        MongoService sut = new MongoService(
            testDb.Factory, vault, clients,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory), gate);

        output.WriteLine($"namespace {ns}, cluster {name}");

        MongoCluster created = await sut.CreateClusterAsync(
            tenantId, clusterId, name, ns, members: 3, storageSize: "1Gi",
            storageLinkId: storageLinkId, backupSchedule: null, mongoVersion: "8.0.12");

        await WaitForRunningAsync(cluster, ns, name, TimeSpan.FromMinutes(15));

        string adminPassword = (await vault.GetMongoClusterSecretValueAsync(tenantId, created.Id, "ADMIN_PASSWORD"))!;
        Stage stage = new Stage(sut, cluster, tenantId, created, name, ns, adminPassword);

        string primary = await WaitForPrimaryAsync(stage, TimeSpan.FromMinutes(5));
        output.WriteLine($"replica set running, primary {primary}");

        return stage;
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
                output.WriteLine($"Running after {waited.Elapsed.TotalSeconds:F0}s");
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(10));
        }

        throw new TimeoutException($"{name} was not Running within {limit.TotalMinutes:F0} minutes; last phase '{phase}'.");
    }

    // ── Moving the primary ──

    /// <summary>Asks the first member to step down, if it is primary, so that another member is elected.</summary>
    private async Task StepDownFirstMemberAsync(Stage stage)
    {
        try
        {
            string said = await AdminMongoshOnPodAsync(stage, $"{stage.Name}-0",
                "if (db.hello().isWritablePrimary) { rs.stepDown(120, 10); } print('ENTK_DONE');");
            output.WriteLine($"step-down: {said.Trim()}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A primary that steps down closes the connection it was asked on; that is success.
            output.WriteLine($"step-down closed the connection, as it does: {ex.Message.Split('\n')[0]}");
        }
    }

    /// <summary>The member that is primary, as the replica set reports it, once there is one.</summary>
    private async Task<string> WaitForPrimaryAsync(Stage stage, TimeSpan limit)
    {
        Stopwatch waited = Stopwatch.StartNew();
        string last = "";

        while (waited.Elapsed < limit)
        {
            try
            {
                last = await AdminMongoshOnPodAsync(stage, $"{stage.Name}-0",
                    "const p = rs.status().members.filter(m => m.stateStr === 'PRIMARY'); print('ENTK_PRIMARY:' + (p.length ? p[0].name : ''));");

                int at = last.IndexOf("ENTK_PRIMARY:", StringComparison.Ordinal);
                string primary = at < 0 ? "" : last[(at + "ENTK_PRIMARY:".Length)..].Split('\n')[0].Trim();

                if (primary.Length > 0)
                {
                    return primary;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"No primary within {limit.TotalSeconds:F0}s; last answer: {last}");
    }

    // ── Jobs: backups and restores ──

    /// <summary>Waits until a Job has succeeded, or fails with what it reported when it failed or ran out of time.</summary>
    private async Task WaitForJobAsync(Stage stage, string job, TimeSpan limit)
    {
        Stopwatch waited = Stopwatch.StartNew();
        string last = "";

        while (waited.Elapsed < limit)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(await stage.Cluster.GetJsonAsync($"job.batch/{job}", stage.Ns));
                JsonElement status = doc.RootElement.GetProperty("status");
                int succeeded = status.TryGetProperty("succeeded", out JsonElement s) ? s.GetInt32() : 0;
                int failed = status.TryGetProperty("failed", out JsonElement f) ? f.GetInt32() : 0;
                last = $"succeeded {succeeded}, failed {failed}";

                if (succeeded > 0)
                {
                    output.WriteLine($"job {job} succeeded after {waited.Elapsed.TotalSeconds:F0}s");
                    return;
                }

                if (failed > 0 && !status.TryGetProperty("active", out _))
                {
                    throw new InvalidOperationException($"Job {job} failed: {status}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
            {
                last = ex.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"Job {job} did not succeed within {limit.TotalMinutes:F0} minutes; last: {last}");
    }

    private static async Task<HashSet<string>> JobNamesAsync(Stage stage)
    {
        using JsonDocument doc = JsonDocument.Parse(await stage.Cluster.GetJsonAsync("jobs.batch", stage.Ns));

        return doc.RootElement.GetProperty("items").EnumerateArray()
            .Select(j => j.GetProperty("metadata").GetProperty("name").GetString()!)
            .ToHashSet();
    }

    /// <summary>The Job that appeared since <paramref name="before"/> and whose name starts as given.</summary>
    private static async Task<string> WaitForNewJobAsync(Stage stage, HashSet<string> before, string prefix, TimeSpan limit)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (waited.Elapsed < limit)
        {
            string? found = (await JobNamesAsync(stage)).FirstOrDefault(n => !before.Contains(n) && n.StartsWith(prefix, StringComparison.Ordinal));

            if (found is not null)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        throw new TimeoutException($"No Job named {prefix}… appeared within {limit.TotalSeconds:F0}s.");
    }

    /// <summary>Whether a connection string logs in and reads: ENTK_IN if it does, the refusal if not.</summary>
    private async Task<string> LoginAsync(Stage stage, string connectionString)
    {
        try
        {
            string said = await MongoshAsync(stage, connectionString, "db.getCollectionNames(); print('ENTK_IN');");
            return said.Contains("ENTK_IN", StringComparison.Ordinal) ? "ENTK_IN" : said.Trim().Split('\n')[0];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message.Split('\n')[0];
        }
    }

    // ── Talking to the replica set ──

    /// <summary>A script run as the cluster's admin by mongosh in one member, connected to that member alone.</summary>
    private Task<string> AdminMongoshOnPodAsync(Stage stage, string pod, string script) =>
        stage.Cluster.RunCommandOnPodWithStdinAsync(pod, stage.Ns,
            ["mongosh", "--quiet", "--username", "admin", "--password", stage.AdminPassword, "--authenticationDatabase", "admin"],
            script, ChangeIntent.Change, container: "mongod");

    /// <summary>A script run by mongosh in the first member, connected with the connection string given.</summary>
    private Task<string> MongoshAsync(Stage stage, string connectionString, string script) =>
        stage.Cluster.RunCommandOnPodWithStdinAsync($"{stage.Name}-0", stage.Ns,
            ["mongosh", connectionString, "--quiet"], script, ChangeIntent.Change, container: "mongod");
}
