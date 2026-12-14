using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.ClusterChanges;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// The few rules about what runs out after a year on a cluster EntKube built, in one place:
/// when it is renewed, when somebody is told, and which day to go by.
///
/// kubeadm gives a control plane certificates that last a year. Nothing on the machine renews
/// them. The day they run out the control planes stop trusting each other, and the cluster's
/// API stops with them.
///
/// Talos renews its machines' certificates itself. What runs out there is the kubeconfig
/// EntKube holds: the day it does, the cluster runs on but EntKube can no longer reach it.
/// </summary>
public static partial class CertificateWatch
{
    /// <summary>EntKube renews when this much time is left. Ten months into the year.</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(60);

    /// <summary>
    /// The advisor speaks up when this much time is left. By then EntKube has tried every
    /// hour for a month and not managed, so a person has to look.
    /// </summary>
    public static readonly TimeSpan WarnBefore = TimeSpan.FromDays(30);

    /// <summary>Is it time to renew? A day nobody knows is never "still far off" by itself: the caller decides.</summary>
    public static bool IsDue(DateTime? runsOut, DateTime now) =>
        runsOut is not null && runsOut.Value - now <= RenewBefore;

    /// <summary>
    /// The day to go by for a cluster: the one EntKube last saw. For a cluster it has never
    /// managed to look at, a year after the cluster was made, because that is when the
    /// certificates its first control plane was born with run out, and the kubeconfig that
    /// was fetched from it that day.
    /// </summary>
    public static DateTime RunsOut(BareMetalCluster cluster) =>
        cluster.CertificatesExpireAt ?? cluster.CreatedAt.AddYears(1);

    /// <summary>Should a person be told? Yes when what EntKube should have renewed by itself is this close to running out.</summary>
    public static bool NeedsAPerson(BareMetalCluster cluster, DateTime now) =>
        RunsOut(cluster) - now <= WarnBefore;

    /// <summary>
    /// When the certificate inside a kubeconfig runs out, or null when it carries none that
    /// can be read. The administrator's kubeconfig from kubeadm carries one, and it lasts a
    /// year like the rest. So does the one Talos hands out.
    /// </summary>
    public static DateTime? KubeconfigRunsOut(string? kubeconfig)
    {
        Match found = ClientCertificate().Match(kubeconfig ?? "");

        if (!found.Success)
        {
            return null;
        }

        try
        {
            string pem = Encoding.ASCII.GetString(Convert.FromBase64String(found.Groups[1].Value));
            using X509Certificate2 certificate = X509Certificate2.CreateFromPem(pem);
            return certificate.NotAfter.ToUniversalTime();
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// When the first of the certificates in a file runs out, or null when the text holds
    /// none that can be read: an error message, or nothing.
    /// </summary>
    public static DateTime? CertificateRunsOut(string? file)
    {
        try
        {
            X509Certificate2Collection certificates = [];
            certificates.ImportFromPem(file ?? "");

            DateTime? first = certificates.Count == 0 ? null : certificates.Min(c => c.NotAfter.ToUniversalTime());

            foreach (X509Certificate2 certificate in certificates)
            {
                certificate.Dispose();
            }

            return first;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    // ──────── The kubelet's own certificate on a Talos machine ────────

    /// <summary>How long a look at a machine's kubelet certificate stays good while it has long to run.</summary>
    public static readonly TimeSpan KubeletLookEvery = TimeSpan.FromDays(1);

    /// <summary>
    /// Is it time to read a machine's kubelet certificate again? Once a day, and every time
    /// for a machine a person has been told about: they restart it, and the advisor should
    /// stop saying so within the hour, not the next day.
    /// </summary>
    public static bool KubeletLookIsDue(BareMetalMachine machine, DateTime now) =>
        machine.KubeletCertificateCheckedAt is null
        || now - machine.KubeletCertificateCheckedAt.Value >= KubeletLookEvery
        || KubeletNeedsARestart(machine, now);

    /// <summary>
    /// The machines of a Talos cluster a person should restart, the most urgent first: those
    /// whose kubelet certificate was seen to run out within <see cref="WarnBefore"/>. A machine
    /// EntKube has never managed to look at has no day to go by and is not named.
    /// </summary>
    public static IReadOnlyList<BareMetalMachine> KubeletsThatNeedARestart(BareMetalCluster cluster, DateTime now) =>
        cluster.Base != BareMetalBase.Talos
            ? []
            : cluster.Machines.Where(m => KubeletNeedsARestart(m, now)).OrderBy(m => m.KubeletCertificateExpiresAt).ToList();

    private static bool KubeletNeedsARestart(BareMetalMachine machine, DateTime now) =>
        machine.State == BareMetalMachineState.Member
        && machine.KubeletCertificateExpiresAt is { } runsOut
        && runsOut - now <= WarnBefore;

    [GeneratedRegex(@"client-certificate-data:\s*([A-Za-z0-9+/=]+)")]
    private static partial Regex ClientCertificate();
}

/// <summary>
/// Keeps the certificates of every kubeadm cluster from running out.
///
/// Once a day it asks each cluster's control planes when their certificates run out and
/// writes that down. When sixty days are left it renews them, one control plane at a time.
/// From then on it looks every time it runs, until a look shows the certificates are fresh:
/// so a renewal that could not be done at night is tried again within the hour.
///
/// Talos clusters are left alone here: Talos renews its machines' certificates itself, and
/// EntKube's kubeconfig for them is renewed by <see cref="TalosKubeconfigSchedule"/>.
/// </summary>
public class KubeadmCertificateSchedule(
    IDbContextFactory<FleetDbContext> dbFactory,
    KubeadmClusterService kubeadm,
    ILogger<KubeadmCertificateSchedule> logger)
{
    /// <summary>How long a look stays good while the certificates have long to run.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromDays(1);

    /// <summary>
    /// Go through every tenant once, and every kubeadm cluster of that tenant. The schedule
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
    /// One tenant's clusters. One cluster's failure is logged and does not stop the others:
    /// a rack nobody can reach must not cost every other cluster its certificates.
    /// </summary>
    private async Task RunForTenantAsync(Guid tenantId, DateTime now, CancellationToken ct)
    {
        List<BareMetalCluster> clusters;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            clusters = await db.BareMetalClusters
                .AsNoTracking()
                .Where(b => b.TenantId == tenantId && b.Base == BareMetalBase.Kubeadm)
                .ToListAsync(ct);
        }

        foreach (BareMetalCluster cluster in clusters)
        {
            try
            {
                // Is what we know still good? Yesterday's look is, as long as it showed
                // certificates with long to run.

                bool lookIsFresh = cluster.CertificatesCheckedAt is not null && now - cluster.CertificatesCheckedAt.Value < LookEvery;

                if (lookIsFresh && !CertificateWatch.IsDue(cluster.CertificatesExpireAt, now))
                {
                    continue;
                }

                // The decision to renew is made from what the machines say now, never from
                // what was written down: another instance of EntKube may have renewed since.

                DateTime? runsOut = await kubeadm.LookAtCertificatesAsync(tenantId, cluster.ClusterId, now, ct);

                if (!CertificateWatch.IsDue(runsOut, now))
                {
                    continue;
                }

                BareMetalOutcome outcome = await kubeadm.RenewCertificatesAsync(tenantId, cluster.ClusterId, everything: false, now, ct);

                if (outcome.Succeeded)
                {
                    logger.LogInformation("Renewed the certificates of kubeadm cluster {ClusterId}: {Outcome}", cluster.ClusterId, outcome.Message);
                }
                else
                {
                    logger.LogWarning("The certificates of kubeadm cluster {ClusterId} were not all renewed: {Reason}", cluster.ClusterId, outcome.Message);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The certificate schedule failed for kubeadm cluster {ClusterId}", cluster.ClusterId);
            }
        }
    }
}

/// <summary>
/// Runs the certificate schedule every hour for as long as EntKube is up, and after it the
/// watch over the machines' operating-system patches (<see cref="KubeadmOsPatchWatch"/>).
/// </summary>
public class KubeadmCertificateScheduleHost(IServiceScopeFactory scopeFactory, ILogger<KubeadmCertificateScheduleHost> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(5);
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
                    using IDisposable unattended = scope.DeclareUnattended("kubeadm-certificate-schedule");

                    try
                    {
                        await scope.ServiceProvider.GetRequiredService<KubeadmCertificateSchedule>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "The kubeadm certificate schedule could not run");
                    }

                    // The same hour, the same machines: ask them which updates of their
                    // operating system wait. A failure above does not keep this from running.

                    await scope.ServiceProvider.GetRequiredService<KubeadmOsPatchWatch>().RunOnceAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The operating-system patch watch could not run");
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
