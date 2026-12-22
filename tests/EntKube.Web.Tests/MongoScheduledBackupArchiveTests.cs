using System.Text.RegularExpressions;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Moq;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Tests;

/// <summary>
/// Where a scheduled MongoDB backup's archive goes, and where a restore looks for it.
///
/// <para>A scheduled backup is a Job the cluster's CronJob starts. EntKube learns of it by listing
/// the Jobs, and records it under the Job's name. A restore, and the expiry of old backups, look
/// for the archive at <c>{bucket}/{cluster}/{backup name}.archive</c>. The CronJob uploaded it as
/// <c>scheduled-{time}.archive</c> instead, so a restore of a scheduled backup downloaded nothing
/// and failed, and expiry never removed a scheduled archive from the bucket.</para>
///
/// <para>Now the CronJob names the archive after its Job, which the pod reads from the
/// <c>job-name</c> label Kubernetes sets on it. The upload refuses to run without it, so an empty
/// name can never overwrite one archive with the next.</para>
/// </summary>
public class MongoScheduledBackupArchiveTests : IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly List<string> applied = [];

    private Guid tenantId, clusterId, mongoId;

    public MongoScheduledBackupArchiveTests()
    {
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((manifest, _, _) => applied.Add(manifest))
            .ReturnsAsync(string.Empty);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The archive a scheduled Job uploads, with the Job's name filled in, is the archive a
    /// restore of that backup downloads.
    /// </summary>
    [Fact]
    public async Task A_restore_of_a_scheduled_backup_downloads_the_archive_its_Job_uploaded()
    {
        await SeedAsync();
        const string jobName = "app-mongo-scheduled-backup-29437560";

        await Mongo().UpdateBackupSettingsAsync(tenantId, mongoId, "0 2 * * *", 30, 20);
        string cronJob = applied.Single(m => m.Contains("kind: CronJob"));
        string uploaded = UploadTarget(cronJob).Replace("${JOB_NAME}", jobName);

        Guid backupId = await RecordScheduledBackupAsync(jobName);
        applied.Clear();
        await Mongo().RestoreAsync(tenantId, mongoId, backupId);
        string restore = applied.Single(m => m.Contains("kind: Job"));

        uploaded.Should().Be("s3://mongo-backups/app-mongo/app-mongo-scheduled-backup-29437560.archive");
        restore.Should().Contain($"\"{uploaded}\"", "the restore must download what the scheduled Job uploaded");
    }

    /// <summary>
    /// The Job's name reaches the pod from the label Kubernetes sets on every pod of a Job, and
    /// the upload stops when it is missing instead of uploading to an archive with no name.
    /// </summary>
    [Fact]
    public async Task The_upload_takes_the_Jobs_name_from_its_pod_and_refuses_to_run_without_it()
    {
        await SeedAsync();

        await Mongo().UpdateBackupSettingsAsync(tenantId, mongoId, "0 2 * * *", 30, 20);
        string cronJob = applied.Single(m => m.Contains("kind: CronJob"));

        cronJob.Should().Contain("- name: JOB_NAME");
        cronJob.Should().Contain("fieldPath: metadata.labels['job-name']");
        cronJob.Should().Contain("${JOB_NAME:?", "an empty name would overwrite one archive with the next");
        cronJob.Should().NotContain("scheduled-$(date", "an archive named by time is one no restore can find");

        // The command passes through C#, YAML and the shell. Read as YAML, it is exactly the
        // command the shell is given.
        YamlMappingNode root = (YamlMappingNode)ParseYaml(cronJob);
        YamlMappingNode upload = (YamlMappingNode)((YamlSequenceNode)Path(root,
            "spec", "jobTemplate", "spec", "template", "spec", "containers"))[0];
        string command = ((YamlScalarNode)((YamlSequenceNode)upload["args"])[0]).Value!;

        command.Should().Be(
            ": \"${JOB_NAME:?the pod has no job-name label, so the archive would have no name}\" && "
            + "aws s3 cp /backup/dump.archive \"s3://mongo-backups/app-mongo/${JOB_NAME}.archive\" --endpoint-url https://s3.example.com");
    }

    private static YamlNode ParseYaml(string yaml)
    {
        YamlStream stream = [];
        stream.Load(new StringReader(yaml));

        return stream.Documents[0].RootNode;
    }

    private static YamlNode Path(YamlMappingNode node, params string[] keys)
    {
        YamlNode at = node;

        foreach (string key in keys)
        {
            at = ((YamlMappingNode)at)[key];
        }

        return at;
    }

    // ──────── Helpers ────────

    private MongoService Mongo() => new MongoService(
        testDb.Factory, vault, new ClusterClientFactory(testDb.Factory, k8s.Object),
        new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
        new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
        TestServices.NewGate());

    /// <summary>The s3:// address the CronJob's upload writes to, as written in its shell command.</summary>
    private static string UploadTarget(string cronJob)
    {
        System.Text.RegularExpressions.Match upload = Regex.Match(cronJob, @"aws s3 cp /backup/dump\.archive (?:\\"")?(s3://[^ \\""]+)");
        upload.Success.Should().BeTrue("the CronJob uploads its archive with aws s3 cp");

        return upload.Groups[1].Value;
    }

    /// <summary>A completed scheduled backup, recorded under its Job's name as the page records one.</summary>
    private async Task<Guid> RecordScheduledBackupAsync(string jobName)
    {
        MongoBackup backup = new()
        {
            Id = Guid.NewGuid(), MongoClusterId = mongoId, Name = jobName,
            Type = MongoBackupType.Scheduled, Status = MongoBackupStatus.Completed,
            StartedAt = DateTime.UtcNow.AddHours(-3), CompletedAt = DateTime.UtcNow.AddHours(-3).AddMinutes(4),
        };
        db.MongoBackups.Add(backup);
        await db.SaveChangesAsync();

        return backup.Id;
    }

    /// <summary>A tenant with a Kubernetes cluster and a MongoDB cluster on it with a bucket for its backups.</summary>
    private async Task SeedAsync()
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        mongoId = Guid.NewGuid();
        Guid environmentId = Guid.NewGuid();
        Guid storageLinkId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.StorageLinks.Add(new StorageLink
        {
            Id = storageLinkId, TenantId = tenantId, EnvironmentId = environmentId, Provider = StorageProvider.CleuraS3,
            Name = "Backups", Endpoint = "https://s3.example.com", BucketName = "mongo-backups", Region = "Kna1",
        });
        db.MongoClusters.Add(new MongoCluster
        {
            Id = mongoId, TenantId = tenantId, KubernetesClusterId = clusterId, Name = "app-mongo", Namespace = "databases",
            MongoVersion = "8.0.12", StorageSize = "10Gi", Status = MongoClusterStatus.Running, StorageLinkId = storageLinkId,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "ACCESS_KEY", "test-access-key");
        await vault.SetStorageLinkSecretAsync(tenantId, storageLinkId, "SECRET_KEY", "test-secret-key");
    }
}
