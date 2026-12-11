using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Keeps an eye on the one certificate on a Talos machine that nothing renews while the
/// machine runs: the one its kubelet answers with on port 10250.
///
/// The kubelet makes that certificate for itself when it starts, and it lasts a year. Talos
/// has it made anew only when the machine starts again. A machine that runs for more than a
/// year without a restart is left with one that is past its date.
///
/// This only looks and writes the day down, machine by machine. It restarts nothing: the
/// advisor tells a person when thirty days are left, and the person restarts the machine.
/// On the clusters EntKube builds, nothing that goes through the API server was seen to stop
/// when the certificate had run out, because the API server does not check it; what checks a
/// kubelet's certificate itself would be refused. The design document has what was measured.
/// </summary>
public class TalosKubeletCertificateWatch(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosClusterService talos,
    ILogger<TalosKubeletCertificateWatch> logger)
{
    /// <summary>
    /// Go through every tenant once, and every Talos cluster of that tenant. The watch acts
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
    /// Which machines are due for a look is decided where the look is done, so a cluster
    /// whose machines were all seen today costs nothing here.
    /// </summary>
    private async Task RunForTenantAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<Guid> clusterIds;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            clusterIds = await db.BareMetalClusters
                .Where(b => b.TenantId == tenantId && b.Base == BareMetalBase.Talos)
                .Select(b => b.ClusterId)
                .ToListAsync(ct);
        }

        foreach (Guid clusterId in clusterIds)
        {
            try
            {
                await talos.LookAtKubeletCertificatesAsync(tenantId, clusterId, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The kubelet certificate watch failed for Talos cluster {ClusterId}", clusterId);
            }
        }
    }
}
