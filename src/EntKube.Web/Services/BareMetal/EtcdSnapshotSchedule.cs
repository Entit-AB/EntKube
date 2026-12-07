using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.ClusterChanges;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Which stored snapshots have had their time. A snapshot is kept for a week, and the
/// three newest are kept however old they are: a cluster whose schedule stopped a month
/// ago should still have something to restore from.
/// </summary>
public static class SnapshotRetention
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    public const int KeepAtLeast = 3;

    public static IReadOnlyList<EtcdSnapshot> Expired(IEnumerable<EtcdSnapshot> snapshots, DateTime now) =>
        snapshots
            .OrderByDescending(s => s.TakenAt)
            .Skip(KeepAtLeast)
            .Where(s => now - s.TakenAt > KeepFor)
            .ToList();
}

/// <summary>
/// Keeps every bare-metal cluster's newest snapshot recent, and clears out the old ones.
///
/// A snapshot before each control-plane change protects against a change going wrong. It
/// does nothing for a cluster nobody touches for a year and which then loses two machines in
/// one night. So every cluster that has somewhere to keep snapshots gets one an hour.
/// A cluster with nowhere to keep them is left alone here; the advisor reports it.
/// </summary>
public class EtcdSnapshotSchedule(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosClusterService clusters,
    ISnapshotStore snapshots,
    ILogger<EtcdSnapshotSchedule> logger)
{
    /// <summary>How old the newest snapshot may get before another is taken.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>
    /// Go through every tenant once, and every cluster of that tenant. The schedule acts as
    /// each tenant in turn: the tenant comes from the tenant table and the clusters are looked
    /// up under it, so a cluster row cannot name the tenant whose vault and storage are used.
    /// </summary>
    public async Task RunOnceAsync(DateTime now, CancellationToken ct = default)
    {
        List<Guid> tenantIds;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            tenantIds = await db.Tenants.Select(t => t.Id).ToListAsync(ct);
        }

        foreach (Guid tenantId in tenantIds)
        {
            await RunForTenantAsync(tenantId, now, ct);
        }
    }

    /// <summary>
    /// One tenant's clusters. One cluster's failure is logged and does not stop the others:
    /// an unreachable rack must not cost every other cluster its snapshot.
    /// </summary>
    private async Task RunForTenantAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<BareMetalCluster> due;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            due = await db.BareMetalClusters
                .AsNoTracking()
                .Include(b => b.Snapshots)
                .Where(b => b.TenantId == tenantId && b.SnapshotStorageLinkId != null)
                .ToListAsync(ct);
        }

        foreach (BareMetalCluster cluster in due)
        {
            try
            {
                // Is the newest copy still recent enough? A snapshot taken before a
                // change counts like any other.

                DateTime? newest = cluster.Snapshots.Count == 0 ? null : cluster.Snapshots.Max(s => s.TakenAt);

                if (newest is null || now - newest.Value >= Interval)
                {
                    BareMetalOutcome outcome = await clusters.TakeSnapshotAsync(tenantId, cluster.ClusterId, "scheduled", ct);

                    if (!outcome.Succeeded)
                    {
                        logger.LogWarning("Scheduled snapshot of bare-metal cluster {ClusterId} was not taken: {Reason}", cluster.ClusterId, outcome.Message);
                    }
                }

                await RemoveExpiredAsync(tenantId, cluster, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The snapshot schedule failed for bare-metal cluster {ClusterId}", cluster.ClusterId);
            }
        }
    }

    /// <summary>
    /// Remove the snapshots whose time is up: first the stored file, then our record of it.
    /// In that order, so that a file we could not delete stays on the list where somebody
    /// can see it, instead of lying forgotten in the bucket.
    /// </summary>
    private async Task RemoveExpiredAsync(Guid tenantId, BareMetalCluster cluster, DateTime now, CancellationToken ct)
    {
        foreach (EtcdSnapshot expired in SnapshotRetention.Expired(cluster.Snapshots, now))
        {
            await snapshots.DeleteAsync(tenantId, expired.StorageLinkId, expired.ObjectKey, ct);

            using FleetDbContext db = dbFactory.CreateDbContext();
            await db.EtcdSnapshots.Where(s => s.Id == expired.Id).ExecuteDeleteAsync(ct);
        }
    }
}

/// <summary>Runs the snapshot schedule every few minutes for as long as EntKube is up.</summary>
public class EtcdSnapshotScheduleHost(IServiceScopeFactory scopeFactory, ILogger<EtcdSnapshotScheduleHost> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using IServiceScope scope = scopeFactory.CreateScope();
                    using IDisposable unattended = scope.DeclareUnattended("etcd-snapshot-schedule");
                    await scope.ServiceProvider.GetRequiredService<EtcdSnapshotSchedule>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The etcd snapshot schedule could not run");
                }

                await Task.Delay(Pause, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // EntKube is shutting down.
        }
    }
}
