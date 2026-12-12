using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.ClusterChanges;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Works through a restart of all machines of a Talos cluster, one machine at a time.
///
/// An operator asks for it on the Machines panel, usually because the advisor named every
/// machine for its yearly restart. Asking only puts the machines in line
/// (<see cref="TalosClusterService.RestartAllAsync"/>). This is what takes the next machine
/// out of the line, every few seconds, for as long as EntKube is up: so the restart goes on
/// when the page is closed, and picks up where it was when EntKube itself was restarted.
///
/// Each machine is restarted exactly the way the button for one machine does it
/// (<see cref="TalosClusterService.RestartMachineAsync"/>): the same rules for a control
/// plane, the same moving of work, the same waiting until the machine is back. What this
/// adds is the order, and one decision: the first machine that cannot be restarted ends the
/// whole run. Going on with a machine in an unknown state is how a bad day gets worse.
/// </summary>
public class TalosRollingRestart(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosClusterService talos,
    ILogger<TalosRollingRestart> logger)
{
    /// <summary>
    /// The machines that still wait, in the order they are taken: workers first, then
    /// control planes, each by address. A restart that goes wrong costs least on a worker,
    /// so whatever is wrong with this cluster shows there before a control plane is touched.
    /// </summary>
    public static IReadOnlyList<BareMetalMachine> InOrder(BareMetalCluster cluster) =>
        cluster.Machines
            .Where(m => m.RestartQueuedAt is not null)
            .OrderBy(m => m.Role == BareMetalMachineRole.Worker ? 0 : 1)
            .ThenBy(m => m.Address, StringComparer.Ordinal)
            .ToList();

    /// <summary>A sentence naming the machines that still wait, or nothing when none does.</summary>
    public static string NotRestarted(BareMetalCluster cluster)
    {
        IReadOnlyList<BareMetalMachine> waiting = InOrder(cluster);

        return waiting.Count == 0 ? "" : $" Not restarted: {string.Join(", ", waiting.Select(m => m.Address))}.";
    }

    /// <summary>
    /// Go through every tenant once, and every Talos cluster of that tenant whose machines
    /// are being restarted. This acts as each tenant in turn: the tenant comes from the
    /// tenant table and the clusters are looked up under it, so a cluster row cannot name
    /// the tenant whose vault is used.
    /// </summary>
    public async Task RunOnceAsync(DateTime now, CancellationToken ct = default)
    {
        List<Guid> tenantIds;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            // Almost always nobody is restarting anything. One cheap question settles that
            // before the tenants are walked.

            if (!await db.BareMetalClusters.AnyAsync(b => b.RestartAllStartedAt != null, ct))
            {
                return;
            }

            tenantIds = await db.Tenants.Select(t => t.Id).ToListAsync(ct);
        }

        foreach (Guid tenantId in tenantIds)
        {
            await RunForTenantAsync(tenantId, now, ct);
        }
    }

    /// <summary>One tenant's clusters. One cluster's failure is logged and does not stop the others.</summary>
    private async Task RunForTenantAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<Guid> clusterIds;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            clusterIds = await db.BareMetalClusters
                .Where(b => b.TenantId == tenantId && b.Base == BareMetalBase.Talos && b.RestartAllStartedAt != null)
                .Select(b => b.ClusterId)
                .ToListAsync(ct);
        }

        foreach (Guid clusterId in clusterIds)
        {
            try
            {
                await TakeTheNextMachineAsync(tenantId, clusterId, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The restart of all machines failed for Talos cluster {ClusterId}", clusterId);
            }
        }
    }

    /// <summary>
    /// One step for one cluster: restart the machine that is first in line, and decide from
    /// how that went whether the run goes on, waits, or ends.
    /// </summary>
    private async Task TakeTheNextMachineAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct)
    {
        BareMetalCluster? cluster = await talos.FindAsync(tenantId, clusterId, ct);

        if (cluster?.RestartAllStartedAt is null)
        {
            // Stopped by an operator, or finished by another copy of EntKube, since we looked.
            return;
        }

        BareMetalMachine? next = InOrder(cluster).FirstOrDefault();

        if (next is null)
        {
            // Nobody waits any more: every machine has had its turn.

            await talos.EndRestartOfAllAsync(tenantId, clusterId, $"Every machine was restarted, one at a time. Finished {now:yyyy-MM-dd HH:mm} UTC.", ct);
            logger.LogInformation("Every machine of Talos cluster {ClusterId} has been restarted", clusterId);
            return;
        }

        BareMetalOutcome outcome = await talos.RestartMachineAsync(
            tenantId, clusterId, next.Id, now, cluster.RestartAllWithoutMovingWork, onlyInItsTurn: true, ct);

        if (outcome.Succeeded)
        {
            logger.LogInformation("Restart of all machines of Talos cluster {ClusterId}: {Outcome}", clusterId, outcome.Message);
            return;
        }

        if (outcome.NothingWasTried)
        {
            // Somebody else is changing the cluster, or another copy of EntKube has just
            // taken this machine. Neither says anything about the restart. We look again
            // on the next pass.

            return;
        }

        // The machine could not be restarted, or was not seen to come back. The run ends
        // here, with the machines after it untouched, and the operator reads where and why.
        // The line is read again first: it is what the note names as left.

        BareMetalCluster? asItIsNow = await talos.FindAsync(tenantId, clusterId, ct);
        string left = asItIsNow is null ? "" : NotRestarted(asItIsNow);

        await talos.EndRestartOfAllAsync(tenantId, clusterId, $"Stopped at {next.Address}: {outcome.Message}{left}", ct);
        logger.LogWarning("Restart of all machines of Talos cluster {ClusterId} stopped at {Address}: {Reason}", clusterId, next.Address, outcome.Message);
    }
}

/// <summary>
/// Takes the next machine of every running restart of all machines, every few seconds, for
/// as long as EntKube is up. A machine's own restart takes from seconds to minutes, and the
/// pass waits for it; the pause is only the gap between one machine and the next.
/// </summary>
public class TalosRollingRestartHost(IServiceScopeFactory scopeFactory, ILogger<TalosRollingRestartHost> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(15);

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
                    using IDisposable unattended = scope.DeclareUnattended("talos-rolling-restart");

                    await scope.ServiceProvider.GetRequiredService<TalosRollingRestart>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The restart of all machines could not run");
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
