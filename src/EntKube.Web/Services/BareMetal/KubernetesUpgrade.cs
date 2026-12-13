using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.ClusterChanges;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Taking a cluster on the customer's own machines to a newer Kubernetes, in the background.
/// It serves both kinds of cluster.
///
/// An operator asks for it on the Machines panel and names the release. Asking only checks
/// that the step is one Kubernetes can take, and writes it down (<see cref="AskAsync"/>).
/// A pass of this class then does the work, every few seconds, for as long as EntKube is up:
/// so the upgrade goes on when the page is closed, and picks up where it was when EntKube
/// itself was restarted.
///
/// What a pass does depends on the kind of cluster. On kubeadm it takes one machine: control
/// planes first, then workers (<see cref="KubeadmClusterService.UpgradeKubernetesOnNextMachineAsync"/>).
/// On Talos it gives one order and Talos takes the whole cluster
/// (<see cref="TalosClusterService.UpgradeKubernetesAsync"/>). Either way the first thing
/// that goes wrong ends the run, with the reason in a note for the operator. Asking again
/// goes on from where it stopped, because what is left is read off the machines.
/// </summary>
public class KubernetesUpgrade(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosClusterService talos,
    KubeadmClusterService kubeadm,
    ILogger<KubernetesUpgrade> logger)
{
    private readonly BareMetalRecords records = new BareMetalRecords(dbFactory);

    // ──────── Asking for it, and stopping it ────────

    /// <summary>
    /// An operator wants the cluster on a newer Kubernetes. Nothing is upgraded here. The
    /// release is checked against the one the cluster runs, Talos is asked whether it can
    /// take the step, and then the request is written down for the passes below.
    /// </summary>
    public async Task<BareMetalOutcome> AskAsync(
        Guid tenantId, Guid clusterId, string to, bool withoutMovingWork, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        string release = to.Trim();
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade(cluster.KubernetesVersion, release);

        if (!decision.Allowed)
        {
            return BareMetalOutcome.Refused(decision.Reason, clusterId);
        }

        if (cluster.KubernetesUpgradeStartedAt is not null)
        {
            return BareMetalOutcome.Refused($"Kubernetes is already being upgraded to {cluster.KubernetesUpgradeTo} on this cluster. Let that finish, or stop it first.", clusterId);
        }

        if (cluster.RestartAllStartedAt is not null)
        {
            return BareMetalOutcome.Refused("This cluster's machines are being restarted or upgraded one at a time. Let that finish, or stop it first.", clusterId);
        }

        if (cluster.Base == BareMetalBase.Talos)
        {
            // Each Talos release can install a certain range of Kubernetes releases, and
            // talosctl knows which. It is asked to look before anything is promised.

            BareMetalOutcome looked = await talos.UpgradeKubernetesAsync(tenantId, clusterId, release, onlyLook: true, ct);

            if (!looked.Succeeded)
            {
                return looked;
            }
        }

        if (!await records.BeginKubernetesUpgradeAsync(cluster.Id, release, withoutMovingWork, now, ct))
        {
            return BareMetalOutcome.Refused("Something else began on this cluster's machines at the same moment. Look at the panel again.", clusterId);
        }

        return BareMetalOutcome.Done(
            cluster.Base == BareMetalBase.Talos
                ? $"This cluster will be upgraded to Kubernetes {release}. Talos takes the control planes one at a time and then every machine's kubelet; no machine is restarted. It goes on in the background; this panel shows how it ended."
                : $"This cluster will be upgraded to Kubernetes {release}, one machine at a time: control planes first, then workers. No machine is restarted. It goes on in the background and stops at the first machine that cannot be upgraded; this panel shows how far it has come.",
            clusterId);
    }

    /// <summary>
    /// An operator stops the upgrade. Machines that are already on the new release stay on
    /// it; Kubernetes is not taken back. What is being done at this moment finishes.
    /// </summary>
    public async Task<BareMetalOutcome> StopAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        string to = cluster.KubernetesUpgradeTo ?? "the new release";

        return await records.EndKubernetesUpgradeAsync(cluster.Id, $"Stopped by an operator. Machines that had been upgraded stay on Kubernetes {to}; ask for the upgrade again to go on with the others.", ct)
            ? BareMetalOutcome.Done($"The upgrade of Kubernetes was stopped. What is being upgraded right now finishes; machines that are on {to} already stay on it. Ask for the upgrade again to go on with the others.", clusterId)
            : BareMetalOutcome.Refused("Kubernetes is not being upgraded on this cluster right now.", clusterId);
    }

    // ──────── Doing it ────────

    /// <summary>
    /// Go through every tenant once, and every cluster of that tenant whose Kubernetes is
    /// being upgraded. This acts as each tenant in turn: the tenant comes from the tenant
    /// table and the clusters are looked up under it, so a cluster row cannot name the
    /// tenant whose vault is used.
    /// </summary>
    public async Task RunOnceAsync(DateTime now, CancellationToken ct = default)
    {
        List<Guid> tenantIds;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            // Almost always nobody is upgrading anything. One cheap question settles that
            // before the tenants are walked.

            if (!await db.BareMetalClusters.AnyAsync(b => b.KubernetesUpgradeStartedAt != null, ct))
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
                .Where(b => b.TenantId == tenantId && b.KubernetesUpgradeStartedAt != null)
                .Select(b => b.ClusterId)
                .ToListAsync(ct);
        }

        foreach (Guid clusterId in clusterIds)
        {
            try
            {
                await TakeTheNextStepAsync(tenantId, clusterId, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The upgrade of Kubernetes failed for bare-metal cluster {ClusterId}", clusterId);
            }
        }
    }

    /// <summary>
    /// One step for one cluster, and what follows from how it went: the run goes on, waits,
    /// or ends with a note.
    /// </summary>
    private async Task TakeTheNextStepAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster?.KubernetesUpgradeStartedAt is null || cluster.KubernetesUpgradeTo is not { Length: > 0 } to)
        {
            // Stopped by an operator, or finished by another copy of EntKube, since we looked.
            return;
        }

        KubernetesStep step = await StepAsync(tenantId, cluster, to, ct);

        if (step.Finished)
        {
            await records.EndKubernetesUpgradeAsync(cluster.Id, $"The cluster runs Kubernetes {to} now. Finished {now:yyyy-MM-dd HH:mm} UTC.", ct);
            logger.LogInformation("Bare-metal cluster {ClusterId} runs Kubernetes {Version} now", clusterId, to);
            return;
        }

        if (step.Outcome.Succeeded)
        {
            // One machine more is on the new release. The next pass takes the next.

            logger.LogInformation("Upgrade of Kubernetes on bare-metal cluster {ClusterId}: {Outcome}", clusterId, step.Outcome.Message);
            return;
        }

        if (step.Outcome.NothingWasTried)
        {
            // Somebody else is changing the cluster's machines. That says nothing about the
            // upgrade. We look again on the next pass.

            return;
        }

        // Something could not be upgraded. The run ends here, and the operator reads why.

        await records.EndKubernetesUpgradeAsync(cluster.Id, $"Stopped: {step.Outcome.Message}", ct);
        logger.LogWarning("Upgrade of Kubernetes on bare-metal cluster {ClusterId} stopped: {Reason}", clusterId, step.Outcome.Message);
    }

    /// <summary>
    /// The step itself, by the service that knows the cluster's kind. On Talos one step is
    /// the whole upgrade. On kubeadm it is one machine.
    ///
    /// A step that fails outright, instead of answering "no", is taken as a "no" with the
    /// failure as its reason. A cluster whose keys are gone from the vault fails the same
    /// way on every pass; left alone, the run would never end.
    /// </summary>
    private async Task<KubernetesStep> StepAsync(Guid tenantId, BareMetalCluster cluster, string to, CancellationToken ct)
    {
        try
        {
            if (cluster.Base == BareMetalBase.Kubeadm)
            {
                return await kubeadm.UpgradeKubernetesOnNextMachineAsync(tenantId, cluster.ClusterId, to, cluster.KubernetesUpgradeWithoutMovingWork, ct);
            }

            BareMetalOutcome whole = await talos.UpgradeKubernetesAsync(tenantId, cluster.ClusterId, to, onlyLook: false, ct);

            return new KubernetesStep(whole, Finished: whole.Succeeded);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "A step of the Kubernetes upgrade of bare-metal cluster {ClusterId} failed", cluster.ClusterId);
            return KubernetesStep.NotDone(BareMetalOutcome.Refused(ex.Message, cluster.ClusterId));
        }
    }
}

/// <summary>
/// Takes the next step of every running Kubernetes upgrade, every few seconds, for as long
/// as EntKube is up. A step takes minutes, and the pass waits for it; the pause is only the
/// gap between one step and the next.
/// </summary>
public class KubernetesUpgradeHost(IServiceScopeFactory scopeFactory, ILogger<KubernetesUpgradeHost> logger) : BackgroundService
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
                    using IDisposable unattended = scope.DeclareUnattended("bare-metal-kubernetes-upgrade");

                    await scope.ServiceProvider.GetRequiredService<KubernetesUpgrade>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The upgrade of Kubernetes could not run");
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
