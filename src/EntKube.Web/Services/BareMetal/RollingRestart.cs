using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.ClusterChanges;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// A restart of all machines of a cluster on the customer's own machines, one machine at a
/// time. It serves both kinds of cluster: Talos and kubeadm.
///
/// An operator asks for it on the Machines panel: on Talos usually because the advisor named
/// every machine for its yearly restart, on a general-purpose Linux usually because a new
/// kernel is waiting on all of them. Asking only puts the machines in line
/// (<see cref="AskAsync"/>). A pass of this class takes the next machine out of the line,
/// every few seconds, for as long as EntKube is up: so the restart goes on when the page is
/// closed, and picks up where it was when EntKube itself was restarted.
///
/// Each machine is restarted exactly the way the button for one machine does it
/// (<see cref="TalosClusterService.RestartMachineAsync"/> or
/// <see cref="KubeadmClusterService.RestartMachineAsync"/>): the same rules for a control
/// plane, the same moving of work, the same waiting until the machine is back. What this
/// adds is the line, the order, and one decision: the first machine that cannot be restarted
/// ends the whole run. Going on with a machine in an unknown state is how a bad day gets worse.
/// </summary>
public class RollingRestart(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosClusterService talos,
    KubeadmClusterService kubeadm,
    ILogger<RollingRestart> logger)
{
    private readonly BareMetalRecords records = new BareMetalRecords(dbFactory);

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

        string what = cluster.RestartAllUpgrades ? "upgraded" : "restarted";

        return waiting.Count == 0 ? "" : $" Not {what}: {string.Join(", ", waiting.Select(m => m.Address))}.";
    }

    // ──────── Asking for it, and stopping it ────────

    /// <summary>
    /// An operator wants every machine of the cluster restarted, or, with
    /// <paramref name="upgrade"/>, taken to the Talos release this EntKube works with.
    /// Nothing is done to a machine here: every settled machine is put in line, and the
    /// passes below work through the line in the background, one machine at a time, so that
    /// it goes on when the page is closed.
    ///
    /// An upgrade restarts each machine as part of itself, so it is the same line and the
    /// same order. What differs is the order each machine is given in its turn.
    /// </summary>
    public async Task<BareMetalOutcome> AskAsync(
        Guid tenantId, Guid clusterId, bool withoutMovingWork, DateTime now, bool upgrade = false, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        if (upgrade && cluster.Base != BareMetalBase.Talos)
        {
            // A kubeadm machine runs a Linux somebody else installed and keeps up to date.
            // There is no Talos on it to upgrade.

            return BareMetalOutcome.Refused("Upgrading the machines' operating system from here is only for Talos clusters. A kubeadm cluster's machines run a Linux that is kept up to date by whoever looks after them.", clusterId);
        }

        if (!cluster.Machines.Any(m => m.State == BareMetalMachineState.Member))
        {
            // A run with nobody in line would be over at once, and would say that every
            // machine was restarted.

            return BareMetalOutcome.Refused($"This cluster has no settled machines to {(upgrade ? "upgrade" : "restart")}.", clusterId);
        }

        if (cluster.KubernetesUpgradeStartedAt is not null)
        {
            // Both take one machine at a time, and taking turns between them would work.
            // But nobody means to restart the machines in the middle of an upgrade.

            return BareMetalOutcome.Refused("Kubernetes is being upgraded on this cluster. Let that finish, or stop it first.", clusterId);
        }

        int? inLine = await records.QueueRestartOfAllAsync(cluster.Id, withoutMovingWork, upgrade, now, ct);

        if (inLine is null)
        {
            return BareMetalOutcome.Refused("This cluster's machines are already being restarted or upgraded one at a time. Let that finish, or stop it first.", clusterId);
        }

        string machines = $"{inLine} machine{(inLine == 1 ? "" : "s")}";

        return BareMetalOutcome.Done(
            upgrade
                ? $"{machines} will be upgraded to Talos {BareMetalPlan.TalosVersion} one at a time, workers first and control planes last. A machine that already runs it is left alone. It goes on in the background and stops at the first machine that cannot be upgraded; this panel shows how far it has come."
                : $"{machines} will be restarted one at a time, workers first and control planes last. It goes on in the background and stops at the first machine that cannot be restarted; this panel shows how far it has come.",
            clusterId);
    }

    /// <summary>
    /// An operator stops the restart, or the upgrade, of all machines. The machines that
    /// still waited are left alone. A machine that is being taken at this moment finishes.
    /// </summary>
    public async Task<BareMetalOutcome> StopAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        string left = NotRestarted(cluster);

        if (!await records.EndRestartOfAllAsync(cluster.Id, $"Stopped by an operator.{left}", ct))
        {
            return BareMetalOutcome.Refused("This cluster's machines are not being restarted or upgraded one at a time right now.", clusterId);
        }

        return BareMetalOutcome.Done(
            cluster.RestartAllUpgrades
                ? $"The upgrade of all machines was stopped.{left} A machine that is upgrading right now finishes its upgrade."
                : $"The restart of all machines was stopped.{left} A machine that is restarting right now finishes its restart.",
            clusterId);
    }

    // ──────── Working through the line ────────

    /// <summary>
    /// Go through every tenant once, and every cluster of that tenant whose machines are
    /// being restarted. This acts as each tenant in turn: the tenant comes from the tenant
    /// table and the clusters are looked up under it, so a cluster row cannot name the
    /// tenant whose vault is used.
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
                .Where(b => b.TenantId == tenantId && b.RestartAllStartedAt != null)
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
                logger.LogError(ex, "The restart of all machines failed for bare-metal cluster {ClusterId}", clusterId);
            }
        }
    }

    /// <summary>
    /// One step for one cluster: restart the machine that is first in line, and decide from
    /// how that went whether the run goes on, waits, or ends.
    /// </summary>
    private async Task TakeTheNextMachineAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster?.RestartAllStartedAt is null)
        {
            // Stopped by an operator, or finished by another copy of EntKube, since we looked.
            return;
        }

        BareMetalMachine? next = InOrder(cluster).FirstOrDefault();

        if (next is null)
        {
            // Nobody waits any more: every machine has had its turn.

            string finished = cluster.RestartAllUpgrades
                ? $"Every machine runs Talos {BareMetalPlan.TalosVersion} now. Finished {now:yyyy-MM-dd HH:mm} UTC."
                : $"Every machine was restarted, one at a time. Finished {now:yyyy-MM-dd HH:mm} UTC.";

            await records.EndRestartOfAllAsync(cluster.Id, finished, ct);
            logger.LogInformation("Every machine of bare-metal cluster {ClusterId} has been restarted", clusterId);
            return;
        }

        BareMetalOutcome outcome = await RestartInItsTurnAsync(tenantId, cluster, next, now, ct);

        if (outcome.Succeeded)
        {
            logger.LogInformation("Restart of all machines of bare-metal cluster {ClusterId}: {Outcome}", clusterId, outcome.Message);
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

        BareMetalCluster? asItIsNow = await records.LoadAsync(tenantId, clusterId, ct);
        string left = asItIsNow is null ? "" : NotRestarted(asItIsNow);

        await records.EndRestartOfAllAsync(cluster.Id, $"Stopped at {next.Address}: {outcome.Message}{left}", ct);
        logger.LogWarning("Restart of all machines of bare-metal cluster {ClusterId} stopped at {Address}: {Reason}", clusterId, next.Address, outcome.Message);
    }

    /// <summary>
    /// Restart one machine out of the line, by the service that knows its kind: a Talos
    /// machine over the Talos API, a kubeadm machine over SSH.
    ///
    /// A restart that fails outright, instead of answering "no", is taken as a "no" with
    /// the failure as its reason. A cluster whose keys are gone from the vault fails the
    /// same way on every pass; left alone, the run would never end and the panel would say
    /// "restarting" until somebody thought to stop it.
    /// </summary>
    private async Task<BareMetalOutcome> RestartInItsTurnAsync(
        Guid tenantId, BareMetalCluster cluster, BareMetalMachine machine, DateTime now, CancellationToken ct)
    {
        try
        {
            if (cluster.Base == BareMetalBase.Kubeadm)
            {
                return await kubeadm.RestartMachineAsync(
                    tenantId, cluster.ClusterId, machine.Id, cluster.RestartAllWithoutMovingWork, onlyInItsTurn: true, ct);
            }

            return cluster.RestartAllUpgrades
                ? await talos.UpgradeMachineAsync(
                    tenantId, cluster.ClusterId, machine.Id, now, cluster.RestartAllWithoutMovingWork, onlyInItsTurn: true, ct)
                : await talos.RestartMachineAsync(
                    tenantId, cluster.ClusterId, machine.Id, now, cluster.RestartAllWithoutMovingWork, onlyInItsTurn: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Restarting {Address} of bare-metal cluster {ClusterId} in its turn failed", machine.Address, cluster.ClusterId);
            return BareMetalOutcome.Refused(ex.Message, cluster.ClusterId);
        }
    }
}

/// <summary>
/// Takes the next machine of every running restart of all machines, every few seconds, for
/// as long as EntKube is up. A machine's own restart takes from seconds to minutes, and the
/// pass waits for it; the pause is only the gap between one machine and the next.
/// </summary>
public class RollingRestartHost(IServiceScopeFactory scopeFactory, ILogger<RollingRestartHost> logger) : BackgroundService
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
                    using IDisposable unattended = scope.DeclareUnattended("bare-metal-rolling-restart");

                    try
                    {
                        await scope.ServiceProvider.GetRequiredService<RollingRestart>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "The restart of all machines could not run");
                    }

                    // The same fifteen seconds: the machines that announced themselves at boot
                    // and were handed their configuration are followed until they have joined.
                    // A failure above does not keep this from running.

                    await scope.ServiceProvider.GetRequiredService<TalosEnrolmentFollowUp>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The follow-up of machines that announced themselves could not run");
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
