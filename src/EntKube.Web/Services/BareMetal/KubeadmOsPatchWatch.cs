using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Asks the machines of every kubeadm cluster which updates of their operating system wait.
/// It runs with the kubeadm certificate schedule, every hour, and most hours it has nothing
/// to do: a machine is asked once a day, unless a person has been told about it.
/// </summary>
public class KubeadmOsPatchWatch(
    IDbContextFactory<FleetDbContext> dbFactory,
    KubeadmClusterService kubeadm,
    ILogger<KubeadmOsPatchWatch> logger)
{
    /// <summary>
    /// Go through every tenant once, and every kubeadm cluster of that tenant. The watch acts
    /// as each tenant in turn: the tenant comes from the tenant table and the clusters are
    /// looked up under it, so a cluster row cannot name the tenant whose vault is used.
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
    /// One tenant's clusters. One cluster's failure is logged and does not stop the others.
    /// Which machines are due is decided where they are asked, so a cluster whose machines
    /// were all seen today is not connected to at all.
    /// </summary>
    private async Task RunForTenantAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<Guid> clusterIds;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            clusterIds = await db.BareMetalClusters
                .Where(b => b.TenantId == tenantId && b.Base == BareMetalBase.Kubeadm)
                .Select(b => b.ClusterId)
                .ToListAsync(ct);
        }

        foreach (Guid clusterId in clusterIds)
        {
            try
            {
                await kubeadm.LookAtOsPatchesAsync(tenantId, clusterId, now, onlyWhatIsDue: true, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The operating-system patch watch failed for kubeadm cluster {ClusterId}", clusterId);
            }
        }
    }
}
