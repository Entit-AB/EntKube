using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.ClusterChanges;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// How often one cluster's etcd is snapshotted and how long its snapshots are kept. Both are
/// the operator's to choose, cluster by cluster: a cluster that changes all day wants a
/// recent copy, and a site with little storage wants fewer of them.
///
/// A cluster nobody has chosen for gets one snapshot an hour, kept for a week.
/// </summary>
public static class SnapshotPlan
{
    public const int DefaultEveryHours = 1;
    public const int DefaultKeepDays = 7;

    /// <summary>The longest time between two snapshots that can be chosen: a week.</summary>
    public const int MaxEveryHours = 168;

    /// <summary>The longest time a snapshot can be kept: a year.</summary>
    public const int MaxKeepDays = 365;

    /// <summary>How old this cluster's newest snapshot may get before another is taken.</summary>
    public static TimeSpan Every(BareMetalCluster cluster) => TimeSpan.FromHours(cluster.SnapshotEveryHours ?? DefaultEveryHours);

    /// <summary>How long this cluster's snapshots are kept.</summary>
    public static TimeSpan KeepFor(BareMetalCluster cluster) => TimeSpan.FromDays(cluster.SnapshotKeepDays ?? DefaultKeepDays);

    /// <summary>
    /// How old this cluster's newest snapshot may get before the advisor calls it old: two
    /// turns missed, and never less than two days, which is what the advisor allows every
    /// other kind of backup. A cluster that is snapshotted once a week has a six-day-old
    /// snapshot on most days, and that is the plan working.
    /// </summary>
    public static TimeSpan StaleAfter(BareMetalCluster cluster)
    {
        TimeSpan twoTurns = 2 * Every(cluster);
        return twoTurns > TimeSpan.FromDays(2) ? twoTurns : TimeSpan.FromDays(2);
    }

    /// <summary>
    /// Why a choice cannot be taken, in words for the operator, or null when it can.
    ///
    /// The limits are there for the two ways this goes wrong. Too seldom, and the newest
    /// copy is so old that restoring from it loses days of work. Kept for less time than
    /// passes between two snapshots, and each would be due for removal before the next
    /// exists.
    /// </summary>
    public static string? WhatIsWrong(int everyHours, int keepDays)
    {
        if (everyHours < 1 || everyHours > MaxEveryHours)
        {
            return $"The time between two snapshots has to be between 1 and {MaxEveryHours} hours (a week).";
        }

        if (keepDays < 1 || keepDays > MaxKeepDays)
        {
            return $"Snapshots have to be kept between 1 and {MaxKeepDays} days.";
        }

        if (keepDays * 24 <= everyHours)
        {
            return $"Snapshots have to be kept longer than the time between two snapshots. One every {everyHours} hours, kept for {keepDays} {(keepDays == 1 ? "day" : "days")}, would have each snapshot due for removal before the next is taken.";
        }

        return null;
    }

    /// <summary>The plan as a sentence, for the panel and for the answer when it is set.</summary>
    public static string InWords(int everyHours, int keepDays) =>
        $"A snapshot is taken {(everyHours == 1 ? "every hour" : $"every {everyHours} hours")} and kept for {(keepDays == 1 ? "1 day" : $"{keepDays} days")}. The three newest are kept however old they are.";
}

/// <summary>
/// Which stored snapshots have had their time. A snapshot is kept for as long as its
/// cluster's plan says, and the three newest are kept however old they are: a cluster whose
/// schedule stopped a month ago should still have something to restore from.
/// </summary>
public static class SnapshotRetention
{
    public const int KeepAtLeast = 3;

    public static IReadOnlyList<EtcdSnapshot> Expired(IEnumerable<EtcdSnapshot> snapshots, DateTime now, TimeSpan keepFor) =>
        snapshots
            .OrderByDescending(s => s.TakenAt)
            .Skip(KeepAtLeast)
            .Where(s => now - s.TakenAt > keepFor)
            .ToList();
}

/// <summary>
/// Keeps every bare-metal cluster's newest snapshot recent, and clears out the old ones.
///
/// A snapshot before each control-plane change protects against a change going wrong. It
/// does nothing for a cluster nobody touches for a year and which then loses two machines in
/// one night. So every cluster that has somewhere to keep snapshots gets one as often as its
/// plan says (<see cref="SnapshotPlan"/>): one an hour unless an operator chose otherwise.
/// A cluster with nowhere to keep them is left alone here; the advisor reports it.
/// </summary>
public class EtcdSnapshotSchedule(
    IDbContextFactory<FleetDbContext> dbFactory,
    BareMetalClusters clusters,
    ISnapshotStore snapshots,
    ILogger<EtcdSnapshotSchedule> logger)
{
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

                if (newest is null || now - newest.Value >= SnapshotPlan.Every(cluster))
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
        foreach (EtcdSnapshot expired in SnapshotRetention.Expired(cluster.Snapshots, now, SnapshotPlan.KeepFor(cluster)))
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
