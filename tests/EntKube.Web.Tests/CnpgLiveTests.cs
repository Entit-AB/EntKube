using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The two Postgres actions that replace a running cluster, a major-version upgrade and a restore in
/// place, against a real cluster running a real CloudNativePG operator, the Barman Cloud plugin and an
/// S3 store: real kubectl, real backups, real restores, and nothing mocked below <see cref="CnpgService"/>.
///
/// <para>The question an operator has when they press "Upgrade to 18" or "Restore" is the only one
/// asked here: what is in my database afterwards? Every other test of these actions mocks the cluster
/// and checks which calls were made, and a list of calls cannot say whether the database that comes
/// out at the end holds anything.</para>
///
/// <para>These no-op unless <c>ENTKUBE_CNPG_TEST_KUBECONFIG</c> names a kubeconfig file. The cluster
/// needs cert-manager, the cloudnative-pg operator, the plugin-barman-cloud plugin, and an S3 store at
/// <c>seaweedfs.s3.svc.cluster.local:8333</c> with a bucket <c>cnpg-backups</c> (access key
/// <c>entkube</c>, secret key <c>entkube-repro-secret</c>). The namespace each run makes is left
/// behind for inspection; the kind cluster is disposable.</para>
/// </summary>
public sealed class CnpgLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? KubeconfigPath => System.Environment.GetEnvironmentVariable("ENTKUBE_CNPG_TEST_KUBECONFIG");

    private const string HealthyPhase = "Cluster in healthy state";

    private readonly InterceptingTestDb testDb = new InterceptingTestDb(Convert.FromBase64String(TestServices.TestRootKeyBase64));

    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    /// <summary>Everything a test needs once the Postgres cluster stands with rows 1, 2 and 3 in it.</summary>
    private sealed record Stage(CnpgService Sut, IClusterClient Cluster, Guid TenantId, CnpgCluster Created, string Name, string Ns)
    {
        /// <summary>The way into the Kubernetes cluster, for what is built on the service.</summary>
        public ClusterClientFactory Clients { get; init; } = null!;
    }

    [Fact]
    public async Task A_major_upgrade_keeps_the_rows_the_cluster_held()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpClusterWithRowsAsync("pg-upgrade");
        (CnpgService sut, IClusterClient cluster, Guid tenantId, CnpgCluster created, string name, string ns) = stage;

        // The kindest case for the upgrade: a completed backup already in the bucket, and the WAL
        // holding the rows switched out and archived. A cluster that has run for a while with a
        // schedule is in this state, and if the rows are lost even here, they are lost always.
        await BackUpAndArchiveAsync(stage);

        // The upgrade itself, exactly as the page calls it.
        Stopwatch upgrade = Stopwatch.StartNew();

        try
        {
            await sut.MajorUpgradeAsync(tenantId, created.Id, "18");
            output.WriteLine($"MajorUpgradeAsync returned after {upgrade.Elapsed.TotalSeconds:F0}s");
        }
        catch (Exception ex)
        {
            output.WriteLine($"MajorUpgradeAsync threw after {upgrade.Elapsed.TotalSeconds:F0}s: {ex}");
            await DescribeAsync(cluster, ns);
            throw;
        }

        await DescribeAsync(cluster, ns);

        // What is left once the operator has settled: a cluster under the original name, on 18.
        await WaitForHealthyAsync(cluster, ns, name, "18", TimeSpan.FromMinutes(10));
        await DescribeAsync(cluster, ns);

        string version = await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(
            name, ns, "postgres", "SHOW server_version;", ChangeIntent.Read);
        string databases = await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(
            name, ns, "postgres", "SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database;", ChangeIntent.Read);
        output.WriteLine($"after the upgrade: server_version {version.Trim()}, databases [{databases.Trim()}]");

        databases.Should().Contain("shop", "the upgrade must keep the databases the cluster held");

        string after = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows after the upgrade: {after}");
        after.Should().Be("1,2,3", "the upgrade must keep the rows the cluster held");

        // An upgraded cluster that cannot be backed up has lost its way back, so the upgrade is not
        // done until it can: it archives again, a new backup completes, and that backup restores.
        await WaitForArchivingAsync(cluster, ns, name, TimeSpan.FromMinutes(5));

        HashSet<string> earlier = await BackupNamesAsync(cluster, ns);
        await sut.BackupAsync(tenantId, created.Id);
        await WaitForCompletedBackupAsync(cluster, ns, TimeSpan.FromMinutes(5), earlier);

        string copy = $"{name}r";
        await sut.RestoreAsync(tenantId, created.Id, copy);
        await WaitForHealthyAsync(cluster, ns, copy, "18", TimeSpan.FromMinutes(10));

        string restored = await ListRowsAsync(cluster, copy, ns);
        output.WriteLine($"rows in a cluster restored from the upgraded one's backup: {restored}");
        restored.Should().Be("1,2,3", "a backup taken after the upgrade must restore");
    }

    [Fact]
    public async Task A_restore_in_place_returns_the_cluster_to_the_moment_asked_for()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpClusterWithRowsAsync("pg-restore");
        (CnpgService sut, IClusterClient cluster, Guid tenantId, CnpgCluster created, string name, string ns) = stage;

        // A backup with rows 1, 2 and 3 in it, then the moment the operator will want back.
        // The moment is read from the database's own clock, so it is the clock the recovery
        // compares against, and it is a few seconds clear of both what came before and after.
        await BackUpAndArchiveAsync(stage);
        await Task.Delay(TimeSpan.FromSeconds(3));

        string clock = await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(
            name, ns, "postgres", """SELECT to_char(now() AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS');""", ChangeIntent.Read);
        DateTime moment = DateTime.SpecifyKind(
            DateTime.ParseExact(clock.Trim(), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Utc);
        output.WriteLine($"the moment to return to: {moment:O}");

        await Task.Delay(TimeSpan.FromSeconds(3));

        // The mistake the restore is for: a row deleted and a row added after that moment, both
        // switched out of the WAL and archived, so the recovery has to stop short of them.
        await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(name, ns, "shop", """
            DELETE FROM marker WHERE id = 3;
            INSERT INTO marker VALUES (4, 'after the moment');
            """, ChangeIntent.Change);
        await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(name, ns, "postgres", "SELECT pg_switch_wal();", ChangeIntent.Change);
        await Task.Delay(TimeSpan.FromSeconds(30));

        string damaged = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows after the mistake: {damaged}");
        damaged.Should().Be("1,2,4", "the mistake was just made; without it the test proves nothing");

        // The restore itself, exactly as the page calls it.
        Stopwatch restore = Stopwatch.StartNew();

        try
        {
            await sut.RestoreInPlaceAsync(tenantId, created.Id, moment);
            output.WriteLine($"RestoreInPlaceAsync returned after {restore.Elapsed.TotalSeconds:F0}s");
        }
        catch (Exception ex)
        {
            output.WriteLine($"RestoreInPlaceAsync threw after {restore.Elapsed.TotalSeconds:F0}s: {ex}");
            await DescribeAsync(cluster, ns);
            throw;
        }

        await DescribeAsync(cluster, ns);

        // What is left once the operator has settled: the same cluster, as it was at the moment.
        await WaitForHealthyAsync(cluster, ns, name, "17", TimeSpan.FromMinutes(10));

        await DescribeAsync(cluster, ns);

        string after = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows after the restore: {after}");
        after.Should().Be("1,2,3", "the restore must bring back the rows as they were at the moment asked for");

        // A restored cluster that cannot be backed up has lost its way back: it must archive again.
        await WaitForArchivingAsync(cluster, ns, name, TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// The page's "restore from this backup" over the running cluster: the cluster goes back to the
    /// moment the backup finished, as the cluster reports it. The cluster reports it to the whole
    /// second, while the backup ended a fraction of a second later, and a recovery to before a
    /// backup ended cannot start from it.
    /// </summary>
    [Fact]
    public async Task A_restore_in_place_to_when_a_backup_finished_comes_back_as_the_backup_left_it()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpClusterWithRowsAsync("pg-to-backup");
        (CnpgService sut, IClusterClient cluster, Guid tenantId, CnpgCluster created, string name, string ns) = stage;

        await BackUpAndArchiveAsync(stage);
        CnpgBackup backup = (await sut.ListBackupsAsync(tenantId, created.Id))
            .First(b => b.Status == CnpgBackupStatus.Completed && b.CompletedAt is not null);
        output.WriteLine($"the backup to return to finished {backup.CompletedAt:O}");

        // The mistake, after the backup, switched out of the WAL and archived.
        await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(name, ns, "shop", """
            DELETE FROM marker WHERE id = 3;
            INSERT INTO marker VALUES (4, 'after the backup');
            """, ChangeIntent.Change);
        await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(name, ns, "postgres", "SELECT pg_switch_wal();", ChangeIntent.Change);
        await Task.Delay(TimeSpan.FromSeconds(30));
        (await ListRowsAsync(cluster, name, ns)).Should().Be("1,2,4", "the mistake was just made");

        // Exactly as the page calls it: the moment is the backup's.
        await RestoreInPlaceAndWatchAsync(stage, backup.CompletedAt!.Value);

        await WaitForHealthyAsync(cluster, ns, name, "17", TimeSpan.FromMinutes(6));
        string after = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows after the restore: {after}");
        after.Should().Be("1,2,3", "the cluster must be back as the backup left it");
        await WaitForArchivingAsync(cluster, ns, name, TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// A restore in place to a moment after which nobody wrote anything. A recovery to a time stops
    /// at the first commit after that time; with none in the archive, PostgreSQL ends the recovery
    /// as failed ("recovery ended before configured recovery target was reached"), and the cluster
    /// it was meant to bring back is already deleted.
    /// </summary>
    [Fact]
    public async Task A_restore_in_place_of_a_cluster_nobody_wrote_to_since_comes_back()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpClusterWithRowsAsync("pg-idle-restore");
        (CnpgService sut, IClusterClient cluster, Guid tenantId, CnpgCluster created, string name, string ns) = stage;

        await BackUpAndArchiveAsync(stage);
        await Task.Delay(TimeSpan.FromSeconds(5));

        // The moment, from the database's own clock, and nothing written after it.
        string clock = await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(
            name, ns, "postgres", """SELECT to_char(now() AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS');""", ChangeIntent.Read);
        DateTime moment = DateTime.SpecifyKind(
            DateTime.ParseExact(clock.Trim(), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Utc);
        output.WriteLine($"the moment to return to: {moment:O}; nothing is written after it");
        await Task.Delay(TimeSpan.FromSeconds(5));

        await RestoreInPlaceAndWatchAsync(stage, moment);

        await WaitForHealthyAsync(cluster, ns, name, "17", TimeSpan.FromMinutes(6));
        string after = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows after the restore: {after}");
        after.Should().Be("1,2,3");
        await WaitForArchivingAsync(cluster, ns, name, TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// The restore in place as the API offers it: the operator names a backup from
    /// ListPostgresBackups, and the cluster goes back to the moment that backup finished, which is
    /// how the Databases tab restores too. A row deleted and one added after the backup must be
    /// undone, and the cluster must archive again afterwards.
    /// </summary>
    [Fact]
    public async Task A_restore_in_place_through_the_api_returns_to_when_the_named_backup_finished()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        Stage stage = await StandUpClusterWithRowsAsync("pg-api-restore");
        (CnpgService sut, IClusterClient cluster, Guid tenantId, CnpgCluster created, string name, string ns) = stage;

        // The API's own layer, on the same service and the same way into the cluster. Which
        // Kubernetes cluster it is called is only for the answer's display, so the fleet is a stand-in.
        Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new Mock<EntKube.Contracts.Fleet.IFleetApi>();
        fleet.Setup(f => f.GetClustersAsync(tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<EntKube.Contracts.Fleet.ClusterSummary>());
        EntKube.Contracts.DataServices.IPostgresOperations api = new EntKube.Web.Modules.Api.PostgresOperationsApi(
            testDb.Factory, sut, stage.Clients, fleet.Object,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DataServicesApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory));

        // A backup with rows 1, 2 and 3 in it, named the way ListPostgresBackups names it.
        await BackUpAndArchiveAsync(stage);

        EntKube.Contracts.DataServices.PostgresChange<IReadOnlyList<EntKube.Contracts.DataServices.PostgresBackupView>> listed =
            await api.ListBackupsAsync(tenantId, created.Id);
        listed.Outcome.Should().Be(EntKube.Contracts.DataServices.PostgresOutcome.Done, listed.Refusal);
        EntKube.Contracts.DataServices.PostgresBackupView backup =
            listed.Value!.First(b => b.Status == "Completed" && b.BackupId is not null);
        output.WriteLine($"the backup to return to: {backup.BackupId}, finished {backup.CompletedAt:O}");

        await Task.Delay(TimeSpan.FromSeconds(3));

        // The mistake, after the backup finished, switched out of the WAL and archived.
        await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(name, ns, "shop", """
            DELETE FROM marker WHERE id = 3;
            INSERT INTO marker VALUES (4, 'after the backup');
            """, ChangeIntent.Change);
        await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(name, ns, "postgres", "SELECT pg_switch_wal();", ChangeIntent.Change);
        await Task.Delay(TimeSpan.FromSeconds(30));

        string damaged = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows after the mistake: {damaged}");
        damaged.Should().Be("1,2,4", "the mistake was just made; without it the test proves nothing");

        Stopwatch restore = Stopwatch.StartNew();
        EntKube.Contracts.DataServices.PostgresChange<EntKube.Contracts.DataServices.PostgresClusterView> restored =
            await api.RestoreInPlaceAsync(tenantId, created.Id,
                new EntKube.Contracts.DataServices.PostgresRestoreInPlace(null, backup.BackupId));
        output.WriteLine($"RestorePostgresClusterInPlace answered {restored.Outcome} after {restore.Elapsed.TotalSeconds:F0}s "
            + $"({restored.Value?.Status}) {restored.Refusal}");

        if (restored.Outcome != EntKube.Contracts.DataServices.PostgresOutcome.Done)
        {
            await DescribeAsync(cluster, ns);
        }

        restored.Outcome.Should().Be(EntKube.Contracts.DataServices.PostgresOutcome.Done, restored.Refusal);

        await WaitForHealthyAsync(cluster, ns, name, "17", TimeSpan.FromMinutes(10));
        await DescribeAsync(cluster, ns);

        string after = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows after the restore: {after}");
        after.Should().Be("1,2,3", "the cluster must be back as it was when the backup finished");

        await WaitForArchivingAsync(cluster, ns, name, TimeSpan.FromMinutes(5));
    }

    /// <summary>Restores in place through the service, saying how long it took, and what the cluster says if it fails.</summary>
    private async Task RestoreInPlaceAndWatchAsync(Stage stage, DateTime moment)
    {
        Stopwatch restore = Stopwatch.StartNew();

        try
        {
            await stage.Sut.RestoreInPlaceAsync(stage.TenantId, stage.Created.Id, moment);
            output.WriteLine($"RestoreInPlaceAsync returned after {restore.Elapsed.TotalSeconds:F0}s");
        }
        catch (Exception ex)
        {
            output.WriteLine($"RestoreInPlaceAsync threw after {restore.Elapsed.TotalSeconds:F0}s: {ex.Message}");
            await DescribeAsync(stage.Cluster, stage.Ns);
            throw;
        }
    }

    /// <summary>
    /// Seeds a tenant with a Kubernetes cluster that runs the operator and an S3 bucket to back up to,
    /// creates a Postgres 17 cluster the way the page does, and writes rows 1, 2 and 3 into a database.
    /// </summary>
    private async Task<Stage> StandUpClusterWithRowsAsync(string prefix)
    {
        string kubeconfig = await File.ReadAllTextAsync(KubeconfigPath!);

        // Every run gets its own namespace and its own cluster name. The name matters as much as
        // the namespace: backups are filed in the bucket under the cluster's name, and the
        // archiver refuses to write where an earlier run's archive already lies.
        string suffix = Guid.NewGuid().ToString("N")[..6];
        string ns = $"{prefix}-{suffix}";
        string name = $"orders{suffix}";

        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), clusterId = Guid.NewGuid(), storageLinkId = Guid.NewGuid();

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
                Id = Guid.NewGuid(), ClusterId = clusterId, Name = "cloudnative-pg", HelmChartName = "cloudnative-pg",
                HelmChartVersion = "0.27.0", ComponentType = "HelmChart", Namespace = "cnpg-system",
                Status = Data.ComponentStatus.Installed,
            });
            db.StorageLinks.Add(new StorageLink
            {
                Id = storageLinkId, TenantId = tenantId, EnvironmentId = envId, Provider = StorageProvider.MinIO,
                Name = "repro backups", Endpoint = "http://seaweedfs.s3.svc.cluster.local:8333",
                BucketName = "cnpg-backups", Region = "us-east-1",
            });

            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, kubeconfig);
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "ACCESS_KEY", "entkube");
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "SECRET_KEY", "entkube-repro-secret");

        ClusterChangeGate gate = new ClusterChangeGate(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("cnpg-live-test");

        KubernetesClientFactory k8s = new KubernetesClientFactory(
            gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ClusterClientFactory clients = new ClusterClientFactory(testDb.Factory, k8s);
        IClusterClient cluster = (await clients.ForAsync(tenantId, clusterId))!;

        CnpgService sut = new CnpgService(
            testDb.Factory, vault, clients,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory), gate, NullLogger<CnpgService>.Instance);

        output.WriteLine($"namespace {ns}, cluster {name}");

        CnpgCluster created = await sut.CreateClusterAsync(
            tenantId, clusterId, name, ns, instances: 1, storageSize: "1Gi",
            storageLinkId: storageLinkId, backupSchedule: null, postgresVersion: "17");

        await WaitForHealthyAsync(cluster, ns, name, "17", TimeSpan.FromMinutes(10));

        await sut.CreateDatabaseAsync(tenantId, created.Id, "shop");
        await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(name, ns, "shop", """
            CREATE TABLE marker (id int PRIMARY KEY, note text);
            INSERT INTO marker VALUES (1, 'first'), (2, 'second'), (3, 'third');
            """, ChangeIntent.Change);

        string before = await ListRowsAsync(cluster, name, ns);
        output.WriteLine($"rows written: {before}");
        before.Should().Be("1,2,3", "the rows were just written; without them the test proves nothing");

        return new Stage(sut, cluster, tenantId, created, name, ns) { Clients = clients };
    }

    /// <summary>
    /// Takes a backup through the service and waits for it to complete, then switches the WAL out
    /// and gives the archiver time to ship it, so everything written so far is in the bucket.
    /// </summary>
    private async Task BackUpAndArchiveAsync(Stage stage)
    {
        await stage.Sut.BackupAsync(stage.TenantId, stage.Created.Id);
        await WaitForCompletedBackupAsync(stage.Cluster, stage.Ns, TimeSpan.FromMinutes(5));
        await stage.Cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(
            stage.Name, stage.Ns, "postgres", "SELECT pg_switch_wal();", ChangeIntent.Change);
        await Task.Delay(TimeSpan.FromSeconds(30));
    }

    /// <summary>The ids in the marker table, in order and comma-separated, or what psql said instead.</summary>
    private static async Task<string> ListRowsAsync(IClusterClient cluster, string name, string ns)
    {
        try
        {
            string text = await cluster.ExecuteSqlInCnpgDatabaseWithOutputAsync(
                name, ns, "shop", "SELECT string_agg(id::text, ',' ORDER BY id) FROM marker;", ChangeIntent.Read);
            return text.Trim();
        }
        catch (Exception ex)
        {
            return $"(could not read: {ex.Message.Trim()})";
        }
    }

    /// <summary>
    /// Waits until the named cluster runs the given major version with every instance ready.
    /// A Stopwatch, not the wall clock: the deadline is about how long we waited.
    /// </summary>
    private async Task WaitForHealthyAsync(IClusterClient cluster, string ns, string name, string major, TimeSpan limit)
    {
        Stopwatch waited = Stopwatch.StartNew();
        string last = "";

        while (waited.Elapsed < limit)
        {
            string json = await cluster.GetJsonAsync("clusters.postgresql.cnpg.io", ns);

            foreach (JsonElement item in Items(json))
            {
                if (item.GetProperty("metadata").GetProperty("name").GetString() != name)
                {
                    continue;
                }

                string image = item.GetProperty("spec").TryGetProperty("imageName", out JsonElement i) ? i.GetString() ?? "" : "";
                JsonElement status = item.TryGetProperty("status", out JsonElement s) ? s : default;
                string phase = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("phase", out JsonElement p) ? p.GetString() ?? "" : "";
                int ready = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("readyInstances", out JsonElement r) ? r.GetInt32() : 0;
                int wanted = item.GetProperty("spec").GetProperty("instances").GetInt32();

                string now = $"{name}: {phase} ({ready}/{wanted} ready, {image})";

                if (now != last)
                {
                    output.WriteLine($"[{waited.Elapsed.TotalSeconds:F0}s] {now}");
                    last = now;
                }

                if (phase == HealthyPhase && ready == wanted && image.EndsWith($":{major}"))
                {
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        await DescribeAsync(cluster, ns);
        throw new TimeoutException($"{name} was not healthy on {major} within {limit}; last seen: {last}");
    }

    /// <summary>The names of the Backups that stand in the namespace now.</summary>
    private static async Task<HashSet<string>> BackupNamesAsync(IClusterClient cluster, string ns)
    {
        string json = await cluster.GetJsonAsync("backups.postgresql.cnpg.io", ns);
        return [.. Items(json).Select(i => i.GetProperty("metadata").GetProperty("name").GetString() ?? "")];
    }

    /// <summary>
    /// Waits until the cluster's ContinuousArchiving condition is True: WAL is reaching the bucket,
    /// so what is written from now on can be recovered.
    /// </summary>
    private async Task WaitForArchivingAsync(IClusterClient cluster, string ns, string name, TimeSpan limit)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (waited.Elapsed < limit)
        {
            string json = await cluster.GetJsonAsync("clusters.postgresql.cnpg.io", ns);
            JsonElement? mine = Items(json).Cast<JsonElement?>()
                .FirstOrDefault(i => i!.Value.GetProperty("metadata").GetProperty("name").GetString() == name);

            if (mine is { } item && item.TryGetProperty("status", out JsonElement status)
                && status.TryGetProperty("conditions", out JsonElement conditions)
                && conditions.EnumerateArray().Any(c =>
                    c.GetProperty("type").GetString() == "ContinuousArchiving" && c.GetProperty("status").GetString() == "True"))
            {
                output.WriteLine($"[{waited.Elapsed.TotalSeconds:F0}s] {name} archives WAL");
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        await DescribeAsync(cluster, ns);
        throw new TimeoutException($"{name} was not archiving WAL within {limit}.");
    }

    /// <summary>
    /// Waits until a Backup in the namespace, other than the ones in <paramref name="ignore"/>, has
    /// completed, and fails the test if one fails.
    /// </summary>
    private async Task WaitForCompletedBackupAsync(
        IClusterClient cluster, string ns, TimeSpan limit, IReadOnlySet<string>? ignore = null)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (waited.Elapsed < limit)
        {
            string json = await cluster.GetJsonAsync("backups.postgresql.cnpg.io", ns);

            foreach (JsonElement item in Items(json))
            {
                if (ignore is not null && ignore.Contains(item.GetProperty("metadata").GetProperty("name").GetString() ?? ""))
                {
                    continue;
                }

                string phase = item.TryGetProperty("status", out JsonElement s) && s.TryGetProperty("phase", out JsonElement p)
                    ? p.GetString() ?? "" : "";

                if (phase == "completed")
                {
                    output.WriteLine($"[{waited.Elapsed.TotalSeconds:F0}s] backup {item.GetProperty("metadata").GetProperty("name").GetString()} completed");
                    return;
                }

                if (phase == "failed")
                {
                    throw new InvalidOperationException($"The backup failed: {item}");
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"No backup completed within {limit}.");
    }

    /// <summary>
    /// Writes what stands in the namespace: every Postgres cluster with its phase and conditions
    /// (ContinuousArchiving among them), every backup, every pod and every volume claim.
    /// </summary>
    private async Task DescribeAsync(IClusterClient cluster, string ns)
    {
        foreach (string kind in new[] { "clusters.postgresql.cnpg.io", "backups.postgresql.cnpg.io", "pods", "pvc" })
        {
            try
            {
                string json = await cluster.GetJsonAsync(kind, ns);

                foreach (JsonElement item in Items(json))
                {
                    string itemName = item.GetProperty("metadata").GetProperty("name").GetString() ?? "";
                    JsonElement status = item.TryGetProperty("status", out JsonElement s) ? s : default;
                    string phase = status.ValueKind == JsonValueKind.Object
                        && status.TryGetProperty("phase", out JsonElement p) ? p.GetString() ?? "" : "";
                    output.WriteLine($"  {kind} {itemName}: {phase}");

                    if (kind.StartsWith("clusters.") && status.ValueKind == JsonValueKind.Object
                        && status.TryGetProperty("conditions", out JsonElement conditions))
                    {
                        foreach (JsonElement condition in conditions.EnumerateArray())
                        {
                            string message = condition.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : "";
                            output.WriteLine($"    {condition.GetProperty("type").GetString()}={condition.GetProperty("status").GetString()} {message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                output.WriteLine($"  {kind}: could not be listed: {ex.Message.Trim()}");
            }
        }
    }

    private static List<JsonElement> Items(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using JsonDocument doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("items", out JsonElement items))
        {
            return [doc.RootElement.Clone()];
        }

        return items.EnumerateArray().Select(e => e.Clone()).ToList();
    }
}
