using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Looks after the machines that announced themselves at boot, for every cluster that has
/// any: the ones that were handed their configuration are followed until they have joined or
/// failed, and the ones that stopped asking are taken off the list. It runs with the restart
/// of all machines, every fifteen seconds, and most of the time it has nothing to do.
/// </summary>
public class TalosEnrolmentFollowUp(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosEnrolment enrolment,
    ILogger<TalosEnrolmentFollowUp> logger)
{
    /// <summary>
    /// Go through every tenant once, and every Talos cluster of that tenant where a machine
    /// waits. The follow-up acts as each tenant in turn: the tenant comes from the tenant
    /// table and the clusters are looked up under it, so a cluster row cannot name the tenant
    /// whose vault is used.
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

    /// <summary>One tenant's clusters. One cluster's failure is logged and does not stop the others.</summary>
    private async Task RunForTenantAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<Guid> clusterIds;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            clusterIds = await db.BareMetalClusters
                .Where(b => b.TenantId == tenantId && b.Base == BareMetalBase.Talos && b.WaitingMachines.Any())
                .Select(b => b.ClusterId)
                .ToListAsync(ct);
        }

        foreach (Guid clusterId in clusterIds)
        {
            try
            {
                await enrolment.FollowUpAsync(tenantId, clusterId, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Following up the machines that announced themselves failed for bare-metal cluster {ClusterId}", clusterId);
            }
        }
    }
}
