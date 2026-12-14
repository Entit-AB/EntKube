using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// How this EntKube takes calls from the autoscalers that run in its clusters. Read from the
/// "Autoscaling" section of the configuration. Without a port nothing listens, and no
/// cluster can be told to scale by itself.
/// </summary>
public sealed class AutoscalerSettings
{
    /// <summary>The port EntKube listens on for autoscalers, or 0 when it does not.</summary>
    public int Port { get; set; }

    /// <summary>The name and port an autoscaler in a cluster reaches that listener by, such as <c>entkube.example.com:8443</c>.</summary>
    public string? Address { get; set; }

    /// <summary>The file with the certificate EntKube shows an autoscaler, as PEM. Its name must be the one in <see cref="Address"/>.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>The file with that certificate's key, as PEM.</summary>
    public string? KeyPath { get; set; }

    /// <summary>
    /// The file with the certificate of whoever signed EntKube's certificate, as PEM. An
    /// autoscaler is given it to know that it talks to EntKube. Left out when the
    /// certificate signed itself: then the certificate is handed over in its place.
    /// </summary>
    public string? AuthorityPath { get; set; }

    /// <summary>Is everything here that is needed to take a call?</summary>
    public bool IsOn =>
        Port > 0
        && !string.IsNullOrWhiteSpace(Address)
        && !string.IsNullOrWhiteSpace(CertificatePath)
        && !string.IsNullOrWhiteSpace(KeyPath);
}

/// <summary>The one group of machines a cluster's autoscaler is told about.</summary>
public sealed record AutoscalerGroup(string Id, int Smallest, int Largest, string Note);

/// <summary>Where a machine of the group is, in the three words the autoscaler knows.</summary>
public enum AutoscalerMachineState
{
    Running,
    Coming,
    Leaving
}

/// <summary>One machine of the group, by the name its node carries.</summary>
public sealed record AutoscalerMachine(string ProviderId, AutoscalerMachineState State);

/// <summary>How a call from an autoscaler ended.</summary>
public enum AutoscalerReplyKind
{
    /// <summary>It was done, or answered.</summary>
    Done,

    /// <summary>Whoever called showed a certificate no cluster of ours was given.</summary>
    UnknownCaller,

    /// <summary>The caller is one of ours, but named a group it does not have.</summary>
    UnknownGroup,

    /// <summary>The caller asked for something that cannot be done now; the message says why.</summary>
    Refused
}

/// <summary>The answer to a call from an autoscaler, with what it asked for when there was something to give.</summary>
public sealed record AutoscalerReply<T>(AutoscalerReplyKind Kind, T? Value = default, string? Message = null)
{
    public bool Succeeded => Kind == AutoscalerReplyKind.Done;
}

/// <summary>What turning autoscaling on gives back: how it went, and once only, what to install in the cluster.</summary>
public sealed record AutoscalingTurnedOn(BareMetalOutcome Outcome, string? Instructions);

/// <summary>
/// The rules of a cluster that grows and shrinks by itself, with nothing in them that needs
/// a database or a machine.
/// </summary>
public static class AutoscalingRules
{
    /// <summary>The name of the group: the workers that came in by announcing themselves.</summary>
    public const string GroupId = "announced-workers";

    /// <summary>The largest group EntKube agrees to. A typing mistake should not empty a rack's worth of waiting machines into one cluster.</summary>
    public const int MostMachines = 500;

    /// <summary>How long the certificate an autoscaler is given stays valid. Turning autoscaling on again makes a new one.</summary>
    public static readonly TimeSpan CertificateLasts = TimeSpan.FromDays(730);

    /// <summary>
    /// The name a machine's node carries towards the autoscaler. It is made from the row the
    /// machine had on the list of those that announced themselves, so it is known from the
    /// moment the machine is accepted, before there is a node.
    /// </summary>
    public static string ProviderIdOf(Guid waitingMachineId) => $"entkube://{waitingMachineId:D}";

    /// <summary>Are these two numbers a range a cluster can be kept within? Returns the reason when they are not.</summary>
    public static string? WhyNot(int smallest, int largest)
    {
        if (smallest < 0)
        {
            return "The smallest number of machines cannot be less than none.";
        }

        if (largest < 1)
        {
            return "The largest number of machines must be at least one, or the cluster could never grow.";
        }

        if (largest < smallest)
        {
            return $"The largest number of machines ({largest}) is below the smallest ({smallest}).";
        }

        if (largest > MostMachines)
        {
            return $"The largest number of machines cannot be above {MostMachines}.";
        }

        return null;
    }

    /// <summary>The fingerprint a certificate is recognised by: the SHA-256 of the whole certificate, as small hex letters.</summary>
    public static string FingerprintOf(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    /// <summary>
    /// Make the certificate a cluster's autoscaler shows when it calls. It signs itself:
    /// nobody has to trust who issued it, because EntKube knows it by its fingerprint and by
    /// nothing else.
    /// </summary>
    public static (string CertificatePem, string KeyPem, string Fingerprint) NewCertificate(string clusterName, DateTime now)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        CertificateRequest request = new CertificateRequest($"CN=autoscaler of {Plain(clusterName)}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));

        // "For proving who a caller is", and for nothing else.
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], critical: false));

        using X509Certificate2 certificate = request.CreateSelfSigned(now.AddMinutes(-5), now + CertificateLasts);

        return (certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem(), FingerprintOf(certificate));
    }

    /// <summary>A cluster's name with only what is safe inside a certificate's subject.</summary>
    private static string Plain(string name) =>
        new string([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or ' ')]);

    /// <summary>
    /// What a person installs in the cluster: a Secret with the address and the three
    /// certificates' worth of files, and the upstream autoscaler told to use them. It holds
    /// the key, so it is produced once and kept nowhere.
    /// </summary>
    public static string Instructions(string address, string authorityPem, string certificatePem, string keyPem)
    {
        static string Indented(string pem) =>
            string.Join("\n", pem.ReplaceLineEndings("\n").Trim().Split('\n').Select(line => "    " + line));

        return $"""
            # 1. Save the part between the two rows of dashes as entkube-autoscaler.yaml, then:
            #      kubectl apply -f entkube-autoscaler.yaml
            # ---------------------------------------------------------------
            apiVersion: v1
            kind: Secret
            metadata:
              name: {SecretName}
              namespace: kube-system
            stringData:
              cloud-config: |
                address: "{address}"
                key: {MountPath}/tls.key
                cert: {MountPath}/tls.crt
                cacert: {MountPath}/ca.crt
              ca.crt: |
            {Indented(authorityPem)}
              tls.crt: |
            {Indented(certificatePem)}
              tls.key: |
            {Indented(keyPem)}
            # ---------------------------------------------------------------
            # 2. Install the Kubernetes cluster autoscaler and point it at that Secret.
            #    (The chart installs nothing at all unless it is given a cluster name, and
            #    says "deployed" all the same. The name itself is not used for anything here.)
            #      helm repo add autoscaler https://kubernetes.github.io/autoscaler
            #      helm upgrade --install cluster-autoscaler autoscaler/cluster-autoscaler \
            #        --namespace kube-system \
            #        --set cloudProvider=externalgrpc \
            #        --set autoDiscovery.clusterName=entkube \
            #        --set extraArgs.cloud-config={MountPath}/cloud-config \
            #        --set extraVolumeSecrets.{SecretName}.name={SecretName} \
            #        --set extraVolumeSecrets.{SecretName}.mountPath={MountPath}
            """.ReplaceLineEndings("\n") + "\n";
    }

    /// <summary>The name of the Secret the instructions make.</summary>
    public const string SecretName = "entkube-autoscaler";

    /// <summary>Where the autoscaler finds that Secret's files.</summary>
    public const string MountPath = "/etc/entkube-autoscaler";
}

/// <summary>
/// A cluster that grows and shrinks by itself. The decision when to do so is the upstream
/// Kubernetes cluster autoscaler's, which runs in the cluster and calls EntKube for three
/// things: which group of machines there is, "make it larger by this many", and "take these
/// machines out". EntKube answers from what it has:
///
/// The group is the workers that came in by announcing themselves when they started. It
/// grows by accepting machines that wait on that list, and when none waits by switching on
/// a machine that is off and whose management controller a person added. So it can grow by
/// as many as wait or can be switched on, and no further. It shrinks by wiping a machine,
/// which then starts anew, announces itself and waits again; one that has a controller is
/// switched off after that. Machines added by their address are never mentioned to the autoscaler,
/// so it cannot take them away.
///
/// Who calls is known by the certificate they show, which was made for one cluster. So a
/// call can only ever be about the caller's own cluster.
/// </summary>
public class BareMetalAutoscaling(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosEnrolment enrolment,
    TalosClusterService talos,
    BareMetalPower power,
    AutoscalerSettings settings,
    ILogger<BareMetalAutoscaling> logger)
{
    private readonly BareMetalRecords records = new BareMetalRecords(dbFactory);

    // ──────── A person decides ────────

    /// <summary>
    /// Let a cluster grow and shrink by itself, between two numbers of machines. This makes
    /// the certificate the cluster's autoscaler calls with and returns what to install in the
    /// cluster, once. Turning it on again makes a new certificate and the old one stops working.
    ///
    /// From here on a machine that announces itself with the cluster's key can be accepted
    /// without a person looking at it, whenever the autoscaler asks for one more.
    /// </summary>
    public async Task<AutoscalingTurnedOn> TurnOnAsync(
        Guid tenantId, Guid clusterId, int smallest, int largest, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return new AutoscalingTurnedOn(BareMetalOutcome.Refused("Bare-metal cluster not found."), null);
        }

        if (cluster.Base != BareMetalBase.Talos)
        {
            return Refused("Only a Talos cluster can scale by itself: the machines it grows by are the ones that announce themselves when they start, and only Talos machines do that.");
        }

        if (!settings.IsOn)
        {
            return Refused("This EntKube does not take calls from autoscalers. Whoever runs it sets the port, the address and the certificate under \"Autoscaling\" in its configuration first.");
        }

        if (cluster.EnrolmentKeyFingerprint is null)
        {
            return Refused("This cluster takes no machines that announce themselves, so there would be nothing to grow by. Open that first.");
        }

        string? wrongRange = AutoscalingRules.WhyNot(smallest, largest);

        if (wrongRange is not null)
        {
            return Refused(wrongRange);
        }

        // What the autoscaler is to know EntKube by. Read before anything is stored, so a
        // file that is missing leaves the cluster as it was.

        string authority;

        try
        {
            authority = await File.ReadAllTextAsync(settings.AuthorityPath ?? settings.CertificatePath!, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The certificate autoscalers are to know this EntKube by could not be read");
            return Refused("The certificate that autoscalers are to know this EntKube by could not be read. Whoever runs EntKube looks at the \"Autoscaling\" section of its configuration.");
        }

        // The certificate carries the cluster's name, so that whoever finds it in a cluster
        // can tell what it is for.

        string clusterName;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            clusterName = await db.BareMetalClusters
                .Where(b => b.Id == cluster.Id)
                .Select(b => b.Cluster.Name)
                .FirstAsync(ct);
        }

        (string certificate, string key, string fingerprint) = AutoscalingRules.NewCertificate(clusterName, now);

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            await db.BareMetalClusters
                .Where(b => b.Id == cluster.Id)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(b => b.AutoscalerCertificateFingerprint, fingerprint)
                    .SetProperty(b => b.AutoscaleSmallest, smallest)
                    .SetProperty(b => b.AutoscaleLargest, largest), ct);
        }

        logger.LogInformation(
            "Bare-metal cluster {ClusterId} may now scale by itself between {Smallest} and {Largest} machines that announced themselves",
            clusterId, smallest, largest);

        return new AutoscalingTurnedOn(
            BareMetalOutcome.Done(
                $"The cluster may now grow and shrink by itself, between {smallest} and {largest} workers that announced themselves. Install what is shown below in the cluster; it is shown this once.",
                clusterId),
            AutoscalingRules.Instructions(settings.Address!, authority, certificate, key));

        AutoscalingTurnedOn Refused(string why) => new AutoscalingTurnedOn(BareMetalOutcome.Refused(why, clusterId), null);
    }

    /// <summary>Change the two numbers a cluster is kept between. The autoscaler's certificate stays.</summary>
    public async Task<BareMetalOutcome> SetRangeAsync(Guid tenantId, Guid clusterId, int smallest, int largest, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        if (cluster.AutoscalerCertificateFingerprint is null)
        {
            return BareMetalOutcome.Refused("This cluster does not scale by itself.", clusterId);
        }

        string? wrongRange = AutoscalingRules.WhyNot(smallest, largest);

        if (wrongRange is not null)
        {
            return BareMetalOutcome.Refused(wrongRange, clusterId);
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalClusters
            .Where(b => b.Id == cluster.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(b => b.AutoscaleSmallest, smallest)
                .SetProperty(b => b.AutoscaleLargest, largest), ct);

        return BareMetalOutcome.Done(
            $"The cluster is now kept between {smallest} and {largest} workers that announced themselves. The autoscaler learns of it within a minute.",
            clusterId);
    }

    /// <summary>
    /// Stop a cluster from growing and shrinking by itself. The certificate stops working at
    /// once, and machines the autoscaler had asked to be taken out but that are still here
    /// stay. The autoscaler in the cluster is not uninstalled by this: it calls, is turned
    /// away, and does nothing.
    /// </summary>
    public async Task<BareMetalOutcome> TurnOffAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalClusters
            .Where(b => b.Id == cluster.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.AutoscalerCertificateFingerprint, (string?)null), ct);

        await db.BareMetalMachines
            .Where(m => m.BareMetalClusterId == cluster.Id && m.RemovalQueuedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.RemovalQueuedAt, (DateTime?)null), ct);

        return BareMetalOutcome.Done(
            "The cluster no longer grows or shrinks by itself. The autoscaler in the cluster is turned away from now on; uninstall it there with \"helm uninstall cluster-autoscaler -n kube-system\" and delete the Secret entkube-autoscaler.",
            clusterId);
    }

    // ──────── The autoscaler asks ────────

    /// <summary>Which groups of machines does the caller's cluster have? One, always.</summary>
    public async Task<AutoscalerReply<IReadOnlyList<AutoscalerGroup>>> GroupsAsync(string? caller, DateTime now, CancellationToken ct = default)
    {
        Pool? pool = await PoolOfAsync(caller, now, ct);

        if (pool is null)
        {
            return new AutoscalerReply<IReadOnlyList<AutoscalerGroup>>(AutoscalerReplyKind.UnknownCaller);
        }

        // The autoscaler never asks for more than the largest size it is told. So it is told
        // how far the cluster can really grow right now: by the machines that wait and the
        // machines that can be switched on, and no further than the person allowed. It is
        // never told less than what is already there.

        int reachable = Math.Min(pool.Cluster.AutoscaleLargest, pool.Size + pool.CanBeAccepted.Count + pool.CanBeSwitchedOn.Count);
        int largest = Math.Max(reachable, pool.Size);
        int smallest = Math.Min(pool.Cluster.AutoscaleSmallest, largest);

        AutoscalerGroup group = new AutoscalerGroup(
            AutoscalingRules.GroupId, smallest, largest,
            $"{pool.Size} workers that announced themselves, {pool.CanBeAccepted.Count} more waiting, {pool.CanBeSwitchedOn.Count} switched off; kept between {pool.Cluster.AutoscaleSmallest} and {pool.Cluster.AutoscaleLargest}");

        return new AutoscalerReply<IReadOnlyList<AutoscalerGroup>>(AutoscalerReplyKind.Done, [group]);
    }

    /// <summary>
    /// Which group does this node belong to? The group's name for a worker that announced
    /// itself, and an empty name for every other node: that is how the autoscaler is told to
    /// leave a node alone.
    /// </summary>
    public async Task<AutoscalerReply<string>> GroupOfAsync(string? caller, string? providerId, DateTime now, CancellationToken ct = default)
    {
        Pool? pool = await PoolOfAsync(caller, now, ct);

        if (pool is null)
        {
            return new AutoscalerReply<string>(AutoscalerReplyKind.UnknownCaller);
        }

        bool ours = !string.IsNullOrEmpty(providerId) && pool.Machines.Any(m => m.ProviderId == providerId);

        return new AutoscalerReply<string>(AutoscalerReplyKind.Done, ours ? AutoscalingRules.GroupId : "");
    }

    /// <summary>How many machines is the group meant to have: the ones that are in or on their way in.</summary>
    public async Task<AutoscalerReply<int>> TargetSizeAsync(string? caller, string? groupId, DateTime now, CancellationToken ct = default)
    {
        (Pool? pool, AutoscalerReplyKind kind) = await PoolForGroupAsync(caller, groupId, now, ct);

        return pool is null ? new AutoscalerReply<int>(kind) : new AutoscalerReply<int>(AutoscalerReplyKind.Done, pool.Size);
    }

    /// <summary>The machines of the group, each with where it is on its way.</summary>
    public async Task<AutoscalerReply<IReadOnlyList<AutoscalerMachine>>> MachinesAsync(string? caller, string? groupId, DateTime now, CancellationToken ct = default)
    {
        (Pool? pool, AutoscalerReplyKind kind) = await PoolForGroupAsync(caller, groupId, now, ct);

        return pool is null
            ? new AutoscalerReply<IReadOnlyList<AutoscalerMachine>>(kind)
            : new AutoscalerReply<IReadOnlyList<AutoscalerMachine>>(AutoscalerReplyKind.Done, pool.Machines);
    }

    /// <summary>
    /// Make the group larger by this many machines. The ones that have waited longest are
    /// accepted first. Each is handed its configuration the next time it asks, exactly as
    /// when a person accepts it, and only from the address it was seen at. When fewer wait
    /// than were asked for, machines that are off are switched on for the rest: each is
    /// accepted when it has started and announced itself.
    /// </summary>
    public async Task<AutoscalerReply<int>> GrowAsync(string? caller, string? groupId, int by, DateTime now, CancellationToken ct = default)
    {
        (Pool? pool, AutoscalerReplyKind kind) = await PoolForGroupAsync(caller, groupId, now, ct);

        if (pool is null)
        {
            return new AutoscalerReply<int>(kind);
        }

        if (by < 1)
        {
            return Refused("A group grows by one machine or more.");
        }

        if (pool.Size + by > pool.Cluster.AutoscaleLargest)
        {
            return Refused($"{pool.Size} machines and {by} more would be above the {pool.Cluster.AutoscaleLargest} this cluster may have.");
        }

        if (pool.CanBeAccepted.Count == 0 && pool.CanBeSwitchedOn.Count == 0)
        {
            return Refused("No machine is waiting to be taken in, and none is switched off that could be switched on. The cluster grows when a machine that starts announces itself.");
        }

        int accepted = 0;

        foreach (BareMetalWaitingMachine waiting in pool.CanBeAccepted.Take(by))
        {
            BareMetalOutcome outcome = await enrolment.AcceptAsync(pool.Cluster.TenantId, pool.Cluster.ClusterId, waiting.Id, now, ct);

            if (outcome.Succeeded)
            {
                accepted++;
                continue;
            }

            logger.LogWarning(
                "The autoscaler of bare-metal cluster {ClusterId} asked for a machine, and the one at {Address} could not be accepted: {Reason}",
                pool.Cluster.ClusterId, waiting.Address, outcome.Message);
        }

        // Not enough waited. The rest are switched on, and are on their way from now on.

        int switchedOn = accepted < by
            ? await power.SwitchOnForGrowthAsync(pool.Cluster.TenantId, pool.Cluster.ClusterId, by - accepted, now, ct)
            : 0;

        if (accepted + switchedOn == 0)
        {
            return Refused("None of the machines that wait could be accepted, and none could be switched on. The log says why for each.");
        }

        logger.LogInformation(
            "The autoscaler of bare-metal cluster {ClusterId} asked for {Asked} more machines; {Accepted} that waited were accepted and {SwitchedOn} were switched on",
            pool.Cluster.ClusterId, by, accepted, switchedOn);

        return new AutoscalerReply<int>(AutoscalerReplyKind.Done, accepted + switchedOn);

        static AutoscalerReply<int> Refused(string why) => new AutoscalerReply<int>(AutoscalerReplyKind.Refused, 0, why);
    }

    /// <summary>
    /// Take these machines out of the cluster. Wiping a machine takes minutes and the
    /// autoscaler waits seconds, so the machines are marked here and taken out by the
    /// background task, one at a time. Nothing is marked unless every machine named is one
    /// of the group and the group stays at or above its smallest size.
    /// </summary>
    public async Task<AutoscalerReply<int>> TakeOutAsync(
        string? caller, string? groupId, IReadOnlyList<string> providerIds, DateTime now, CancellationToken ct = default)
    {
        (Pool? pool, AutoscalerReplyKind kind) = await PoolForGroupAsync(caller, groupId, now, ct);

        if (pool is null)
        {
            return new AutoscalerReply<int>(kind);
        }

        List<string> named = [.. providerIds.Where(id => !string.IsNullOrEmpty(id)).Distinct()];
        List<string> strangers = [.. named.Where(id => pool.Machines.All(m => m.ProviderId != id))];

        if (named.Count == 0 || strangers.Count > 0)
        {
            return Refused(named.Count == 0
                ? "No machine was named."
                : $"{string.Join(", ", strangers)} is not a machine of this group, so nothing was taken out.");
        }

        List<string> stillCounted = [.. named.Where(id => pool.Machines.Any(m => m.ProviderId == id && m.State != AutoscalerMachineState.Leaving))];

        if (pool.Size - stillCounted.Count < pool.Cluster.AutoscaleSmallest)
        {
            return Refused($"Taking out {stillCounted.Count} of {pool.Size} machines would leave fewer than the {pool.Cluster.AutoscaleSmallest} this cluster must keep.");
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        // A machine that has joined, or is on its way after it took its configuration.

        int marked = await db.BareMetalMachines
            .Where(m => m.BareMetalClusterId == pool.Cluster.Id && m.ProviderId != null && named.Contains(m.ProviderId) && m.RemovalQueuedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.RemovalQueuedAt, now), ct);

        // A machine that was accepted and has not come for its configuration yet: the
        // acceptance is taken back, and it waits on the list like before.

        List<Guid> notYetHere = [.. pool.Accepted.Where(w => named.Contains(AutoscalingRules.ProviderIdOf(w.Id))).Select(w => w.Id)];

        int takenBack = await db.BareMetalWaitingMachines
            .Where(w => notYetHere.Contains(w.Id) && w.HandedOutAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(w => w.AcceptedAt, (DateTime?)null)
                .SetProperty(w => w.AcceptedFromAddress, (string?)null), ct);

        // A machine that was switched on and has not announced itself yet: it is switched
        // off again.

        List<Guid> comingOn = [.. pool.ComingOn.Where(p => named.Contains(PowerRules.ProviderIdOf(p))).Select(p => p.Id)];

        int switchedOff = comingOn.Count == 0
            ? 0
            : await power.GiveUpOnAsync(pool.Cluster.TenantId, pool.Cluster.ClusterId, comingOn, now, ct);

        logger.LogInformation(
            "The autoscaler of bare-metal cluster {ClusterId} asked for {Named} machines to be taken out; {Marked} wait their turn, {TakenBack} had not come yet and {SwitchedOff} were switched off again",
            pool.Cluster.ClusterId, named.Count, marked, takenBack, switchedOff);

        return new AutoscalerReply<int>(AutoscalerReplyKind.Done, marked + takenBack + switchedOff);

        static AutoscalerReply<int> Refused(string why) => new AutoscalerReply<int>(AutoscalerReplyKind.Refused, 0, why);
    }

    /// <summary>
    /// The autoscaler asked for machines that did not come, and gives up on this many. Only
    /// machines that were accepted and have not taken their configuration, and machines that
    /// were switched on and have not announced themselves, can be given up on this way; the
    /// one that was asked for last goes first. A machine that is here is never touched.
    /// </summary>
    public async Task<AutoscalerReply<int>> GiveUpOnAsync(string? caller, string? groupId, int howMany, DateTime now, CancellationToken ct = default)
    {
        (Pool? pool, AutoscalerReplyKind kind) = await PoolForGroupAsync(caller, groupId, now, ct);

        if (pool is null)
        {
            return new AutoscalerReply<int>(kind);
        }

        int notHereYet = pool.Accepted.Count + pool.ComingOn.Count;

        if (howMany < 1 || howMany > notHereYet)
        {
            return new AutoscalerReply<int>(
                AutoscalerReplyKind.Refused, 0,
                $"{notHereYet} machines are on their way and have not come yet; that is how many can be given up on, and {howMany} was asked.");
        }

        // Both kinds in one line, the one that was asked for last at the front.

        List<(DateTime Since, Guid? Waiting, Guid? PowerSwitch)> line =
        [
            .. pool.Accepted.Select(w => (w.AcceptedAt!.Value, (Guid?)w.Id, (Guid?)null)),
            .. pool.ComingOn.Select(p => (p.SwitchedOnForGrowthAt!.Value, (Guid?)null, (Guid?)p.Id)),
        ];

        List<(DateTime Since, Guid? Waiting, Guid? PowerSwitch)> chosen = [.. line.OrderByDescending(l => l.Since).Take(howMany)];
        List<Guid> givenUp = [.. chosen.Where(l => l.Waiting is not null).Select(l => l.Waiting!.Value)];
        List<Guid> switchedOnInVain = [.. chosen.Where(l => l.PowerSwitch is not null).Select(l => l.PowerSwitch!.Value)];

        int takenBack;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            takenBack = await db.BareMetalWaitingMachines
                .Where(w => givenUp.Contains(w.Id) && w.HandedOutAt == null)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(w => w.AcceptedAt, (DateTime?)null)
                    .SetProperty(w => w.AcceptedFromAddress, (string?)null), ct);
        }

        int switchedOff = switchedOnInVain.Count == 0
            ? 0
            : await power.GiveUpOnAsync(pool.Cluster.TenantId, pool.Cluster.ClusterId, switchedOnInVain, now, ct);

        return new AutoscalerReply<int>(AutoscalerReplyKind.Done, takenBack + switchedOff);
    }

    // ──────── Afterwards ────────

    /// <summary>
    /// Take out one machine the autoscaler asked to be rid of: the one that has waited
    /// longest. Its work is moved to other machines, it is wiped, and it starts anew and
    /// announces itself again. Nothing is done while the cluster is being changed in another
    /// way; the machine keeps its place in the line and its turn comes on a later pass. A
    /// machine whose management controller a person added is switched off after it has
    /// started anew: that is noted here and done by a later pass.
    /// </summary>
    public async Task TakeOutNextAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null || cluster.HasChangeRunning(now))
        {
            return;
        }

        BareMetalMachine? next = cluster.Machines
            .Where(m => m.RemovalQueuedAt is not null && m.Role == BareMetalMachineRole.Worker)
            .OrderBy(m => m.RemovalQueuedAt)
            .FirstOrDefault();

        if (next is null)
        {
            return;
        }

        // Taking a worker out always ends with the machine off the list: wiped when it
        // answered, only forgotten when it did not. So there is no "it did not work" to handle.

        System.Diagnostics.Stopwatch took = System.Diagnostics.Stopwatch.StartNew();
        BareMetalOutcome outcome = await talos.RemoveMachineAsync(tenantId, clusterId, next.Id, withoutSnapshot: false, ct);

        // The time a wipe is given runs from when it was asked for, which is now, and not
        // from when the machine's work began to be moved.

        await power.MachineWasTakenOutAsync(cluster.Id, next.Id, now + took.Elapsed, ct);

        logger.LogInformation(
            "Took the machine at {Address} out of bare-metal cluster {ClusterId} because its autoscaler asked: {Outcome}",
            next.Address, clusterId, outcome.Message);
    }

    // ──────── What the answers are made from ────────

    /// <summary>
    /// One cluster's group as it stands: the machines the autoscaler is told about, the
    /// machines that were accepted and have not come, the machines that could be accepted
    /// now, the machines that were switched on and have not announced themselves, and the
    /// machines that could be switched on.
    /// </summary>
    private sealed record Pool(
        BareMetalCluster Cluster,
        IReadOnlyList<AutoscalerMachine> Machines,
        IReadOnlyList<BareMetalWaitingMachine> Accepted,
        IReadOnlyList<BareMetalWaitingMachine> CanBeAccepted,
        IReadOnlyList<BareMetalPowerSwitch> ComingOn,
        IReadOnlyList<BareMetalPowerSwitch> CanBeSwitchedOn)
    {
        /// <summary>How many machines the group is meant to have: all but the ones on their way out.</summary>
        public int Size => Machines.Count(m => m.State != AutoscalerMachineState.Leaving);
    }

    private async Task<(Pool? Pool, AutoscalerReplyKind Kind)> PoolForGroupAsync(string? caller, string? groupId, DateTime now, CancellationToken ct)
    {
        Pool? pool = await PoolOfAsync(caller, now, ct);

        if (pool is null)
        {
            return (null, AutoscalerReplyKind.UnknownCaller);
        }

        return groupId == AutoscalingRules.GroupId ? (pool, AutoscalerReplyKind.Done) : (null, AutoscalerReplyKind.UnknownGroup);
    }

    /// <summary>
    /// Find the cluster the caller's certificate was made for, and read its group. A caller
    /// without a certificate, or with one no cluster was given, gets nothing.
    /// </summary>
    private async Task<Pool?> PoolOfAsync(string? caller, DateTime now, CancellationToken ct)
    {
        // A cluster that does not scale by itself has no fingerprint, and "no fingerprint"
        // must never be found by a caller who shows none.

        if (string.IsNullOrWhiteSpace(caller))
        {
            return null;
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalCluster? cluster = await db.BareMetalClusters
            .AsNoTracking()
            .Include(b => b.Machines)
            .Include(b => b.WaitingMachines)
            .Include(b => b.PowerSwitches)
            .FirstOrDefaultAsync(b => b.AutoscalerCertificateFingerprint == caller && b.Base == BareMetalBase.Talos, ct);

        if (cluster is null)
        {
            return null;
        }

        List<AutoscalerMachine> machines = [];

        // The workers that announced themselves and are in, on their way in, or on their way
        // out. One whose joining failed is left out: there is no node, and nothing to count on.

        foreach (BareMetalMachine machine in cluster.Machines.Where(m => m.ProviderId is not null && m.Role == BareMetalMachineRole.Worker).OrderBy(m => m.AddedAt))
        {
            if (machine.RemovalQueuedAt is not null || machine.State == BareMetalMachineState.Leaving)
            {
                machines.Add(new AutoscalerMachine(machine.ProviderId!, AutoscalerMachineState.Leaving));
            }
            else if (machine.State == BareMetalMachineState.Member)
            {
                machines.Add(new AutoscalerMachine(machine.ProviderId!, AutoscalerMachineState.Running));
            }
            else if (machine.State == BareMetalMachineState.Joining)
            {
                machines.Add(new AutoscalerMachine(machine.ProviderId!, AutoscalerMachineState.Coming));
            }
        }

        // The machines that were accepted and have not taken their configuration: they have
        // no machine row yet, and they are on their way all the same.

        List<BareMetalWaitingMachine> accepted = [.. cluster.WaitingMachines
            .Where(w => w.HandedOutAt is null && w.AcceptedAt is not null && now - w.AcceptedAt.Value <= EnrolmentRules.AcceptanceLasts)];

        machines.AddRange(accepted.Select(w => new AutoscalerMachine(AutoscalingRules.ProviderIdOf(w.Id), AutoscalerMachineState.Coming)));

        // The machines that were switched on for the autoscaler and have not announced
        // themselves: on their way too, under a name of their own until they have one.

        IReadOnlyList<BareMetalPowerSwitch> comingOn = PowerRules.ComingOn(cluster);

        machines.AddRange(comingOn.Select(p => new AutoscalerMachine(PowerRules.ProviderIdOf(p), AutoscalerMachineState.Coming)));

        // The machines that could be accepted this minute: nobody has accepted them, they
        // asked a moment ago, and their address is not a machine of the cluster already.
        // One that EntKube is switching on or off just now is not among them: it is counted
        // above, or it is about to be off.

        List<BareMetalWaitingMachine> canBeAccepted = [.. cluster.WaitingMachines
            .Where(w => w.HandedOutAt is null
                && !accepted.Contains(w)
                && now - w.LastAskedAt <= EnrolmentRules.StillThereWithin
                && cluster.Machines.All(m => m.Address != w.Address)
                && !PowerRules.IsBeingSwitched(cluster, w))
            .OrderBy(w => w.FirstAskedAt)];

        return new Pool(cluster, machines, accepted, canBeAccepted, comingOn, PowerRules.CanBeSwitchedOn(cluster));
    }
}
