using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// What EntKube remembers about a cluster on its own machines: which machines it has, what
/// state each is in, and whether somebody is changing its control plane right now.
///
/// The same whether the machines run Talos or a general-purpose Linux with kubeadm, which is
/// why it lives apart from both.
/// </summary>
public sealed class BareMetalRecords(IDbContextFactory<FleetDbContext> dbFactory)
{
    /// <summary>The cluster with its machines, or null when it is not this tenant's.</summary>
    public async Task<BareMetalCluster?> LoadAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        return await db.BareMetalClusters
            .AsNoTracking()
            .Include(b => b.Machines)
            .FirstOrDefaultAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId, ct);
    }

    /// <summary>
    /// Take the "changing" mark, in one statement so that two requests arriving together
    /// cannot both get it. A mark left behind by a run that died stops counting after a while.
    /// </summary>
    public async Task<bool> TryClaimChangeAsync(Guid bareMetalClusterId, string what, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        DateTime now = DateTime.UtcNow;
        DateTime abandonedBefore = now - BareMetalCluster.AbandonedAfter;

        int claimed = await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId && (b.ChangeInProgress == null || b.ChangeStartedAt == null || b.ChangeStartedAt < abandonedBefore))
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.ChangeInProgress, what).SetProperty(b => b.ChangeStartedAt, now), ct);

        return claimed == 1;
    }

    /// <summary>Give the "changing" mark back.</summary>
    public async Task ReleaseChangeAsync(Guid bareMetalClusterId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalCluster cluster = await db.BareMetalClusters.FirstAsync(b => b.Id == bareMetalClusterId, ct);
        cluster.EndChange();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Write down a machine that is about to join.</summary>
    public async Task<Guid> RememberMachineAsync(
        Guid bareMetalClusterId, string address, BareMetalMachineRole role, string? fingerprint, CancellationToken ct, string? providerId = null)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalMachine machine = new BareMetalMachine
        {
            Id = Guid.NewGuid(),
            BareMetalClusterId = bareMetalClusterId,
            Address = address,
            Role = role,
            Fingerprint = fingerprint,
            ProviderId = providerId,
        };

        db.BareMetalMachines.Add(machine);
        await db.SaveChangesAsync(ct);
        return machine.Id;
    }

    /// <summary>Record what state a machine is in, and why if something went wrong.</summary>
    public async Task SetMachineAsync(Guid machineId, BareMetalMachineState state, string? error, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalMachine machine = await db.BareMetalMachines.FirstAsync(m => m.Id == machineId, ct);
        machine.State = state;
        machine.LastError = error is { Length: > 2000 } ? error[..2000] : error;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Pin the identity a machine showed the first time EntKube reached it, so that anything
    /// else answering on that address later is refused.
    /// </summary>
    public async Task PinMachineAsync(Guid machineId, string fingerprint, string? nodeName, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalMachine machine = await db.BareMetalMachines.FirstAsync(m => m.Id == machineId, ct);
        machine.Fingerprint = fingerprint;
        machine.NodeName = nodeName ?? machine.NodeName;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Write down when the first certificate runs out, and when that was seen.</summary>
    public async Task SetCertificatesAsync(Guid bareMetalClusterId, DateTime runsOut, DateTime seenAt, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.CertificatesExpireAt, runsOut).SetProperty(b => b.CertificatesCheckedAt, seenAt), ct);
    }

    /// <summary>Write down when a machine's kubelet certificate runs out, and when that was seen.</summary>
    public async Task SetKubeletCertificateAsync(Guid machineId, DateTime runsOut, DateTime seenAt, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalMachines
            .Where(m => m.Id == machineId)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.KubeletCertificateExpiresAt, runsOut).SetProperty(m => m.KubeletCertificateCheckedAt, seenAt), ct);
    }

    /// <summary>Write down what a machine said about the updates of its operating system, and when it said so.</summary>
    public async Task SetOsPatchesAsync(Guid machineId, OsPatchReport report, DateTime seenAt, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalMachines
            .Where(m => m.Id == machineId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(m => m.OsPatchesWaiting, report.Waiting)
                .SetProperty(m => m.OsSecurityPatchesWaiting, report.Security)
                .SetProperty(m => m.OsRestartNeeded, report.RestartNeeded)
                .SetProperty(m => m.OsPackageListsFrom, report.ListsFrom)
                .SetProperty(m => m.OsPatchesCheckedAt, seenAt), ct);
    }

    /// <summary>Write down which Kubernetes the cluster runs, once every machine does. Machines added later get this one.</summary>
    public async Task SetKubernetesVersionAsync(Guid bareMetalClusterId, string version, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.KubernetesVersion, version), ct);
    }

    /// <summary>
    /// Begin an upgrade of Kubernetes: write down the release and the choice. Done in one
    /// statement, so that two requests arriving together cannot both begin one, and so that
    /// it does not begin while the machines are being restarted one at a time. Returns false
    /// when it did not begin.
    /// </summary>
    public async Task<bool> BeginKubernetesUpgradeAsync(Guid bareMetalClusterId, string to, bool withoutMovingWork, DateTime now, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        int begun = await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId && b.KubernetesUpgradeStartedAt == null && b.RestartAllStartedAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(b => b.KubernetesUpgradeTo, to)
                .SetProperty(b => b.KubernetesUpgradeStartedAt, now)
                .SetProperty(b => b.KubernetesUpgradeWithoutMovingWork, withoutMovingWork)
                .SetProperty(b => b.KubernetesUpgradeNote, (string?)null), ct);

        return begun == 1;
    }

    /// <summary>
    /// End an upgrade of Kubernetes, however it ended, with a note that says what happened.
    /// Returns false when none was running, so that two who end it at the same moment do
    /// not both write their note.
    /// </summary>
    public async Task<bool> EndKubernetesUpgradeAsync(Guid bareMetalClusterId, string note, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        int ended = await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId && b.KubernetesUpgradeStartedAt != null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(b => b.KubernetesUpgradeStartedAt, (DateTime?)null)
                .SetProperty(b => b.KubernetesUpgradeTo, (string?)null)
                .SetProperty(b => b.KubernetesUpgradeNote, note.Length <= 2000 ? note : note.Substring(0, 2000)), ct);

        return ended == 1;
    }

    /// <summary>
    /// Write down which image the cluster's machines are installed from. After an upgrade
    /// that is the new release, and a machine added later is installed from it.
    /// </summary>
    public async Task SetInstallImageAsync(Guid bareMetalClusterId, string image, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.InstallImage, image), ct);
    }

    /// <summary>
    /// Begin a restart of all machines: mark the cluster, and put every settled member in
    /// line. The cluster is marked in one statement, so that two requests arriving together
    /// cannot both begin one. Returns how many machines are in line, or null when a restart
    /// of all machines was already running. <paramref name="upgrades"/> says whether each
    /// machine is upgraded in its turn or only restarted; it is written every time, so that
    /// a plain restart after an upgrade does not upgrade anything.
    /// </summary>
    public async Task<int?> QueueRestartOfAllAsync(Guid bareMetalClusterId, bool withoutMovingWork, bool upgrades, DateTime now, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        int begun = await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId && b.RestartAllStartedAt == null && b.KubernetesUpgradeStartedAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(b => b.RestartAllStartedAt, now)
                .SetProperty(b => b.RestartAllWithoutMovingWork, withoutMovingWork)
                .SetProperty(b => b.RestartAllUpgrades, upgrades)
                .SetProperty(b => b.RestartAllNote, (string?)null), ct);

        if (begun == 0)
        {
            return null;
        }

        return await db.BareMetalMachines
            .Where(m => m.BareMetalClusterId == bareMetalClusterId && m.State == BareMetalMachineState.Member)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.RestartQueuedAt, now), ct);
    }

    /// <summary>
    /// End a restart of all machines, however it ended: nobody waits in line any more, and
    /// the note says what happened. Returns false when none was running, so that two who
    /// end it at the same moment do not both write their note.
    /// </summary>
    public async Task<bool> EndRestartOfAllAsync(Guid bareMetalClusterId, string note, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        int ended = await db.BareMetalClusters
            .Where(b => b.Id == bareMetalClusterId && b.RestartAllStartedAt != null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(b => b.RestartAllStartedAt, (DateTime?)null)
                .SetProperty(b => b.RestartAllNote, note.Length <= 2000 ? note : note.Substring(0, 2000)), ct);

        await db.BareMetalMachines
            .Where(m => m.BareMetalClusterId == bareMetalClusterId && m.RestartQueuedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.RestartQueuedAt, (DateTime?)null), ct);

        return ended == 1;
    }

    /// <summary>Is this machine still waiting for its turn in a restart of all machines?</summary>
    public async Task<bool> IsQueuedForRestartAsync(Guid machineId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        return await db.BareMetalMachines.AnyAsync(m => m.Id == machineId && m.RestartQueuedAt != null, ct);
    }

    /// <summary>The machine has been restarted: it no longer waits for its turn.</summary>
    public async Task UnqueueRestartAsync(Guid machineId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalMachines
            .Where(m => m.Id == machineId && m.RestartQueuedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.RestartQueuedAt, (DateTime?)null), ct);
    }

    /// <summary>Stop remembering a machine that has left.</summary>
    public async Task ForgetMachineAsync(Guid machineId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalMachines.Where(m => m.Id == machineId).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// The creation of a cluster is over, one way or the other: record how it ended on the
    /// cluster and on its first machine, and give the "changing" mark back.
    /// </summary>
    public async Task FinishAsync(Guid clusterId, Guid machineId, ClusterProvisioningStatus status, string? error, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        KubernetesCluster cluster = await db.KubernetesClusters.FirstAsync(c => c.Id == clusterId, ct);
        cluster.ProvisioningStatus = status;

        BareMetalCluster bareMetal = await db.BareMetalClusters.Include(b => b.Machines).FirstAsync(b => b.ClusterId == clusterId, ct);
        bareMetal.EndChange();

        BareMetalMachine machine = bareMetal.Machines.First(m => m.Id == machineId);
        machine.State = error is null ? BareMetalMachineState.Member : BareMetalMachineState.Failed;
        machine.LastError = error is { Length: > 2000 } ? error[..2000] : error;

        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Keeps a cluster's etcd snapshots: seals each with the cluster's own key, stores it outside
/// the cluster, writes down that it exists, and opens it again when a control plane has to be
/// rebuilt from it.
///
/// A snapshot of etcd holds every Secret in the cluster in plain form. The copy that leaves
/// EntKube is useless without the key, and the key never leaves the vault.
/// </summary>
/// <param name="keyName">The name the cluster's snapshot key has in the vault.</param>
public sealed class EtcdSnapshotKeeper(
    IDbContextFactory<FleetDbContext> dbFactory,
    VaultService vault,
    ISnapshotStore snapshots,
    string keyName,
    ILogger logger)
{
    /// <summary>
    /// Seal the plain copy at <paramref name="plainFile"/>, store it on the cluster's storage
    /// link and record it. Returns null when it is safely stored, and otherwise why it is not,
    /// in words for the operator.
    /// </summary>
    /// <param name="workDirectory">A folder only EntKube can read, for the sealed copy on its way out.</param>
    public async Task<string?> StoreAsync(
        Guid tenantId, BareMetalCluster cluster, string plainFile, string workDirectory, string reason, CancellationToken ct)
    {
        if (cluster.SnapshotStorageLinkId is null)
        {
            return "This cluster has nowhere to keep snapshots of etcd. Choose a storage link for them first; it must be storage this cluster does not serve itself.";
        }

        try
        {
            // The key is the cluster's own, made the first time it is needed and kept in the
            // vault. What is stored outside is useless without it.

            string? keyText = await vault.GetClusterSecretValueAsync(tenantId, cluster.ClusterId, keyName, ct);

            if (keyText is null)
            {
                keyText = Convert.ToBase64String(SnapshotSeal.NewKey());
                await vault.SetClusterSecretAsync(tenantId, cluster.ClusterId, keyName, keyText, ct);
            }

            string sealedFile = Path.Combine(workDirectory, "etcd.snapshot.sealed");

            await using (FileStream plain = File.OpenRead(plainFile))
            await using (FileStream sealedOut = new FileStream(sealedFile, FileMode.CreateNew, FileAccess.Write))
            {
                await SnapshotSeal.SealAsync(plain, sealedOut, Convert.FromBase64String(keyText), ct: ct);
            }

            // Store it, and only then write down that it exists.

            DateTime takenAt = DateTime.UtcNow;
            string objectKey = $"etcd-snapshots/{cluster.ClusterId:N}/{takenAt:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid():N}.sealed";

            await snapshots.PutAsync(tenantId, cluster.SnapshotStorageLinkId.Value, objectKey, sealedFile, ct);

            using FleetDbContext db = dbFactory.CreateDbContext();

            db.EtcdSnapshots.Add(new EtcdSnapshot
            {
                Id = Guid.NewGuid(),
                BareMetalClusterId = cluster.Id,
                TakenAt = takenAt,
                Reason = reason,
                StorageLinkId = cluster.SnapshotStorageLinkId.Value,
                ObjectKey = objectKey,
                SizeBytes = new FileInfo(sealedFile).Length,
            });

            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Storing a snapshot of bare-metal cluster {ClusterId} failed", cluster.ClusterId);
            return $"The snapshot could not be stored: {ex.Message}";
        }
    }

    /// <summary>
    /// Fetch a stored snapshot and open it into <paramref name="plainFile"/>. Returns null when
    /// the plain copy is there, and otherwise why it is not.
    /// </summary>
    public async Task<string?> OpenAsync(
        Guid tenantId, BareMetalCluster cluster, EtcdSnapshot snapshot, string workDirectory, string plainFile, CancellationToken ct)
    {
        try
        {
            string? keyText = await vault.GetClusterSecretValueAsync(tenantId, cluster.ClusterId, keyName, ct);

            if (keyText is null)
            {
                return "This cluster's snapshot key is not in the vault, so its snapshots cannot be opened.";
            }

            string sealedFile = Path.Combine(workDirectory, "etcd.snapshot.sealed");

            if (!await snapshots.GetAsync(tenantId, snapshot.StorageLinkId, snapshot.ObjectKey, sealedFile, ct))
            {
                return "The snapshot could not be opened: it is no longer on the storage it was kept on.";
            }

            await using FileStream sealedIn = File.OpenRead(sealedFile);
            await using FileStream plainOut = new FileStream(plainFile, FileMode.CreateNew, FileAccess.Write);
            await SnapshotSeal.OpenAsync(sealedIn, plainOut, Convert.FromBase64String(keyText), ct);
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException or Amazon.S3.AmazonS3Exception)
        {
            return $"The snapshot could not be opened: {ex.Message}";
        }
    }
}
