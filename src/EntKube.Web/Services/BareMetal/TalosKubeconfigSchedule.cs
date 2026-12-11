using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.ClusterChanges;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Keeps EntKube's way into every Talos cluster from running out.
///
/// Talos looks after its machines' certificates itself. What it does not look after is the
/// kubeconfig it handed EntKube the day the cluster was made: the certificate inside lasts a
/// year. Once a day this reads the day off the kubeconfig in the vault and writes it down.
/// When sixty days are left it fetches a new one. From then on it looks every time it runs,
/// until a look shows a fresh kubeconfig: so a renewal that could not be done at night is
/// tried again within the hour.
///
/// The rules are the same as for a kubeadm cluster's certificates and live in one place,
/// <see cref="CertificateWatch"/>. kubeadm clusters are left alone here: their kubeconfig is
/// renewed together with their certificates, by <see cref="KubeadmCertificateSchedule"/>.
/// </summary>
public class TalosKubeconfigSchedule(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosClusterService talos,
    ILogger<TalosKubeconfigSchedule> logger)
{
    /// <summary>How long a look stays good while the kubeconfig has long to run.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromDays(1);

    /// <summary>
    /// Go through every tenant once, and every Talos cluster of that tenant. The schedule
    /// acts as each tenant in turn: the tenant comes from the tenant table and the clusters
    /// are looked up under it, so a cluster row cannot name the tenant whose vault is used.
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
    /// </summary>
    private async Task RunForTenantAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<BareMetalCluster> clusters;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            clusters = await db.BareMetalClusters
                .AsNoTracking()
                .Where(b => b.TenantId == tenantId && b.Base == BareMetalBase.Talos)
                .ToListAsync(ct);
        }

        foreach (BareMetalCluster cluster in clusters)
        {
            try
            {
                // Is what we know still good? Yesterday's look is, as long as it showed a
                // kubeconfig with long to run.

                bool lookIsFresh = cluster.CertificatesCheckedAt is not null && now - cluster.CertificatesCheckedAt.Value < LookEvery;

                if (lookIsFresh && !CertificateWatch.IsDue(cluster.CertificatesExpireAt, now))
                {
                    continue;
                }

                // The decision to renew is made from the kubeconfig in the vault as it is
                // now, never from what was written down: an operator, or another instance
                // of EntKube, may have replaced it since. A kubeconfig that carries no
                // certificate has no day to go by, and is somebody's own: it is left alone.

                DateTime? runsOut = await talos.LookAtKubeconfigAsync(tenantId, cluster.ClusterId, now, ct);

                if (!CertificateWatch.IsDue(runsOut, now))
                {
                    continue;
                }

                BareMetalOutcome outcome = await talos.RenewKubeconfigAsync(tenantId, cluster.ClusterId, now, ct);

                if (outcome.Succeeded)
                {
                    logger.LogInformation("Renewed EntKube's kubeconfig for Talos cluster {ClusterId}: {Outcome}", cluster.ClusterId, outcome.Message);
                }
                else
                {
                    logger.LogWarning("EntKube's kubeconfig for Talos cluster {ClusterId} was not renewed: {Reason}", cluster.ClusterId, outcome.Message);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The kubeconfig schedule failed for Talos cluster {ClusterId}", cluster.ClusterId);
            }
        }
    }
}

/// <summary>
/// Runs the kubeconfig schedule every hour for as long as EntKube is up, and after it the
/// watch over the machines' kubelet certificates. Each has its own try: one failing does not
/// keep the other from running.
/// </summary>
public class TalosKubeconfigScheduleHost(IServiceScopeFactory scopeFactory, ILogger<TalosKubeconfigScheduleHost> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan Pause = TimeSpan.FromHours(1);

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
                    using IDisposable unattended = scope.DeclareUnattended("talos-kubeconfig-schedule");

                    try
                    {
                        await scope.ServiceProvider.GetRequiredService<TalosKubeconfigSchedule>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "The Talos kubeconfig schedule could not run");
                    }

                    await scope.ServiceProvider.GetRequiredService<TalosKubeletCertificateWatch>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The Talos kubelet certificate watch could not run");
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
