using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Puts the essentials on a cluster that runs on its own machines: load-balancer addresses,
/// volumes, and what the operator chose to have on top of them.
///
/// A cluster straight out of Talos or kubeadm is a working control plane and little else. This
/// is the step that makes it somewhere applications can run. The choice is checked against the
/// cluster as it stands, kept as an ordinary blueprint named after the cluster, and handed to
/// the bootstrap runner, which installs the components one after another in the background.
/// </summary>
public class BareMetalEssentialsInstaller(
    IDbContextFactory<FleetDbContext> dbFactory,
    ClusterBlueprintService blueprints)
{
    /// <summary>
    /// Check the choice and, if it holds up, start installing it.
    /// </summary>
    /// <param name="tenantId">Whose cluster. A cluster that belongs to someone else is not found.</param>
    /// <param name="clusterId">The cluster to install on.</param>
    /// <param name="choice">What the operator picked.</param>
    /// <param name="startedBy">Who asked, for the run's record.</param>
    public async Task<BareMetalOutcome> InstallAsync(
        Guid tenantId, Guid clusterId, BareMetalEssentials choice, string? startedBy, CancellationToken ct = default)
    {
        // First, the cluster as EntKube knows it: which machines it has, what they run, and
        // whether anything is already being installed on it.

        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalCluster? cluster = await db.BareMetalClusters
            .Include(b => b.Machines)
            .Include(b => b.Cluster)
            .FirstOrDefaultAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("The cluster was not found.");
        }

        bool runGoing = await db.BootstrapRuns.AnyAsync(
            r => r.ClusterId == clusterId
                && (r.Status == BootstrapRunStatus.Queued || r.Status == BootstrapRunStatus.Running), ct);

        if (runGoing)
        {
            return BareMetalOutcome.Refused(
                "An installation is already in progress on this cluster. Wait for it to finish; it is on the Bootstrap tab.",
                clusterId);
        }

        // Every component here is ordinary pods, and ordinary pods need somewhere to land.
        // Control planes keep them off unless the cluster was built to share them, so a cluster
        // with no worker yet would hold every pod Pending until each install timed out.

        if (!CanRunWorkloads(cluster))
        {
            return BareMetalOutcome.Refused(
                "Nothing in this cluster can run workloads yet: its control planes keep ordinary pods off, "
                + "and it has no worker machine. Add a worker first.",
                clusterId);
        }

        // Replicated volumes talk iSCSI through the machine. On Talos that only exists if the
        // machines were installed from an image built with it, which EntKube cannot check from
        // here; the stock image is known not to have it. A cluster created with replicated
        // volumes got such an image without the operator choosing one.

        if (choice.Storage == BareMetalStorage.Replicated
            && cluster.Base == BareMetalBase.Talos
            && string.IsNullOrWhiteSpace(cluster.InstallImage))
        {
            return BareMetalOutcome.Refused(
                "Replicated volumes need iSCSI on every machine. On Talos that comes from an install image built "
                + "with the iscsi-tools and util-linux-tools extensions, and this cluster uses the stock image. "
                + "Choose local volumes, or rebuild the machines from such an image.",
                clusterId);
        }

        // On a cluster that shares its control planes, they must also answer for load-balancer
        // addresses, or with no workers nothing would.

        // A Talos cluster created for replicated volumes gave every machine one directory the
        // kubelet can see, and that is where the copies must be kept. Any other cluster keeps
        // the driver's own default.

        bool hasVolumeDirectory = cluster.Base == BareMetalBase.Talos && cluster.Volumes == BareMetalStorage.Replicated;

        BareMetalEssentials settled = choice with
        {
            AnnounceFromControlPlanes = cluster.WorkloadsOnControlPlanes,
            VolumeDirectory = hasVolumeDirectory ? TalosCommands.ReplicatedVolumesDirectory : choice.VolumeDirectory
        };

        // The addresses the cluster already answers on. A pool that overlapped one of them
        // would have MetalLB answer for a machine, or for the API itself.

        List<string> addressesInUse = cluster.Machines.Select(m => m.Address).ToList();

        if (Uri.TryCreate(cluster.Endpoint, UriKind.Absolute, out Uri? endpoint))
        {
            addressesInUse.Add(endpoint.Host);
        }

        IReadOnlyList<string> problems = BareMetalBaseline.Problems(settled, addressesInUse);

        if (problems.Count > 0)
        {
            return BareMetalOutcome.Refused(string.Join(" ", problems), clusterId);
        }

        // The choice holds. Write it down as the cluster's own blueprint and start the run.

        IReadOnlyList<BaselineStep> steps = BareMetalBaseline.BuildSteps(settled);

        ClusterBlueprint blueprint = await blueprints.SaveBaselineBlueprintAsync(
            tenantId,
            $"{cluster.Cluster.Name}-essentials",
            $"Load-balancer addresses, volumes and the basics for {cluster.Cluster.Name}, a cluster on its own machines.",
            steps,
            ct);

        try
        {
            await blueprints.StartBootstrapAsync(tenantId, clusterId, blueprint.Id, overrides: null, startedBy, ct);
        }
        catch (InvalidOperationException e)
        {
            // Somebody started another run between our look and our start.
            return BareMetalOutcome.Refused(e.Message, clusterId);
        }

        return BareMetalOutcome.Done(
            $"Installing {steps.Count} components in the background. Follow them on the Bootstrap tab.",
            clusterId);
    }

    /// <summary>
    /// Install what the operator chose when the cluster was created, if it is time. Called
    /// after a cluster is created and after each machine joins.
    ///
    /// It is time when something was chosen, it has not been started before, and a machine
    /// that can run workloads has joined. Until then there is nothing to say, and null says so.
    /// When the install could not start, the reason comes back and nothing is marked: the next
    /// machine to join tries again.
    /// </summary>
    public async Task<BareMetalOutcome?> InstallPlannedAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        // First, what was planned for this cluster, and whether we have already acted on it.

        BareMetalEssentials choice;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            BareMetalCluster? cluster = await db.BareMetalClusters
                .AsNoTracking()
                .Include(b => b.Machines)
                .FirstOrDefaultAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId, ct);

            if (cluster is null || !cluster.HasEssentialsPlanned || cluster.EssentialsStartedAt is not null)
            {
                return null;
            }

            // The load balancer and the volume driver are ordinary pods. Before a machine that
            // takes ordinary pods has joined, installing them would only wait and time out.

            if (!CanRunWorkloads(cluster))
            {
                return null;
            }

            choice = BareMetalPlan.Essentials(cluster.ServiceAddresses, cluster.Volumes, cluster.WorkloadsOnControlPlanes);
        }

        // It is time. The same checks and the same blueprint run as when an operator asks by hand.

        BareMetalOutcome outcome = await InstallAsync(tenantId, clusterId, choice, "when the cluster could run workloads", ct);

        if (!outcome.Succeeded)
        {
            return outcome;
        }

        // Started. Remember that, so the next machine to join does not start it again.

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            BareMetalCluster stored = await db.BareMetalClusters.FirstAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId, ct);
            stored.EssentialsStartedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return outcome;
    }

    /// <summary>
    /// Can anything in this cluster run an ordinary pod? Either a worker has joined, or the
    /// cluster was built so that its control planes take workloads too.
    /// </summary>
    public static bool CanRunWorkloads(BareMetalCluster cluster) =>
        cluster.Machines.Any(m => m.State == BareMetalMachineState.Member
            && (m.Role == BareMetalMachineRole.Worker || cluster.WorkloadsOnControlPlanes));
}
