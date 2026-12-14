using EntKube.Web.Data;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// One door to a cluster on the customer's own machines, whatever those machines run.
///
/// The page that shows a cluster's machines, and the schedule that takes its snapshots, ask
/// for the same things of every such cluster: add a machine, remove one, take a snapshot,
/// rebuild. How that is done differs completely between Talos (its own API, through
/// <c>talosctl</c>) and a general-purpose Linux (kubeadm, over SSH). This class looks at what
/// the cluster runs and hands the request to the service that knows how.
/// </summary>
public class BareMetalClusters(
    TalosClusterService talos, KubeadmClusterService kubeadm, BareMetalEssentialsInstaller essentials, RollingRestart restartOfAll,
    AddressProbe? somethingAnswersAt = null)
{
    // ──────── Creating a cluster, with what makes it usable ────────

    /// <summary>
    /// Build a Talos cluster from its first machine, together with the operator's choice of
    /// addresses for Services and of volumes.
    ///
    /// The choice is checked before the machine is touched. When the volumes are to be copied
    /// across machines, the machines are installed from an image that can carry them: the
    /// operator does not have to know that stock Talos cannot.
    /// </summary>
    public async Task<BareMetalOutcome> CreateAsync(Guid tenantId, NewTalosCluster request, CancellationToken ct = default)
    {
        string? flaw = WhatIsWrongWithThePlan(request.ServiceAddresses, request.Volumes, request.FirstMachineAddress, request.Endpoint);

        if (flaw is not null)
        {
            return BareMetalOutcome.Refused(flaw);
        }

        string? taken = await WhyTheApiAddressIsNotFreeAsync(request.SharedApiAddress, request.Endpoint, ct);

        if (taken is not null)
        {
            return BareMetalOutcome.Refused(taken);
        }

        // Replicated volumes speak iSCSI through the machine. An image the operator named is
        // theirs to have built with it; otherwise EntKube names the one that has it.

        if (request.Volumes == BareMetalStorage.Replicated && string.IsNullOrWhiteSpace(request.InstallImage))
        {
            request = request with { InstallImage = BareMetalPlan.TalosImageForReplicatedVolumes };
        }

        BareMetalOutcome created = await talos.CreateAsync(tenantId, request, ct);

        return await WithEssentialsAsync(tenantId, created, ct);
    }

    /// <summary>
    /// Build a kubeadm cluster from its first machine, together with the operator's choice of
    /// addresses for Services and of volumes. Preparing a machine already installs what
    /// replicated volumes need, so there is no image to choose here.
    /// </summary>
    public async Task<BareMetalOutcome> CreateAsync(Guid tenantId, NewKubeadmCluster request, CancellationToken ct = default)
    {
        string? flaw = WhatIsWrongWithThePlan(request.ServiceAddresses, request.Volumes, request.FirstMachineAddress, request.Endpoint);

        if (flaw is not null)
        {
            return BareMetalOutcome.Refused(flaw);
        }

        string? taken = await WhyTheApiAddressIsNotFreeAsync(request.SharedApiAddress, request.Endpoint, ct);

        if (taken is not null)
        {
            return BareMetalOutcome.Refused(taken);
        }

        BareMetalOutcome created = await kubeadm.CreateAsync(tenantId, request, ct);

        return await WithEssentialsAsync(tenantId, created, ct);
    }

    /// <summary>
    /// The addresses for Services must not include one the cluster itself is about to answer
    /// on: its first machine, or its API address. Found now, it costs the operator nothing.
    /// </summary>
    private static string? WhatIsWrongWithThePlan(string? serviceAddresses, BareMetalStorage volumes, string firstMachine, string endpoint)
    {
        List<string> inUse = [firstMachine.Trim()];

        if (Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? api))
        {
            inUse.Add(api.Host);
        }

        IReadOnlyList<string> problems = BareMetalPlan.Problems(serviceAddresses, volumes, inUse);

        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    /// <summary>
    /// An address the control planes are to share must be free. If something answers there
    /// already (the site's own load balancer, another cluster, a printer), the new cluster's
    /// machines would announce the same address and the two would take turns being reached.
    /// So we knock before the first machine is touched. Null when nobody is home.
    /// </summary>
    private async Task<string?> WhyTheApiAddressIsNotFreeAsync(bool shared, string endpoint, CancellationToken ct)
    {
        if (!shared || somethingAnswersAt is null || !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? api))
        {
            return null;
        }

        if (!await somethingAnswersAt(api.Host, api.Port, ct))
        {
            return null;
        }

        return $"Something already answers at {api.Host}. The control planes can only share an address nobody else uses. "
            + "If that is a load balancer of your own, choose that the API address is answered by something of yours; otherwise give a free address.";
    }

    /// <summary>
    /// After a cluster was created or a machine joined: install the load balancer and the
    /// volumes that were chosen, if a machine that can run them is now there, and tell the
    /// operator what is happening in the same answer.
    ///
    /// Whatever happens here, the cluster or the machine is there: this only adds to the
    /// message, it never turns a success into a failure.
    /// </summary>
    private async Task<BareMetalOutcome> WithEssentialsAsync(Guid tenantId, BareMetalOutcome outcome, CancellationToken ct)
    {
        if (!outcome.Succeeded || outcome.ClusterId is null)
        {
            return outcome;
        }

        Guid clusterId = outcome.ClusterId.Value;
        BareMetalOutcome? started = await essentials.InstallPlannedAsync(tenantId, clusterId, ct);

        // Started just now: say so.

        if (started is { Succeeded: true })
        {
            return outcome with { Message = $"{outcome.Message} The load balancer and the volumes you chose are being installed; follow them on the Bootstrap tab." };
        }

        // It was time, and it could not start. The operator needs the reason, and where to try again.

        if (started is not null)
        {
            return outcome with
            {
                Message = $"{outcome.Message} The load balancer and the volumes you chose could not be installed: {started.Message} "
                    + "Install them from the Machines panel when that is put right."
            };
        }

        // Not time yet, or nothing was chosen, or it was done before. Only the first of those is worth a sentence.

        BareMetalCluster? cluster = await talos.FindAsync(tenantId, clusterId, ct);

        if (cluster is { HasEssentialsPlanned: true, EssentialsStartedAt: null })
        {
            return outcome with { Message = $"{outcome.Message} The load balancer and the volumes you chose are installed when the first worker has joined." };
        }

        return outcome;
    }

    // ──────── Looking at a cluster ────────

    /// <summary>
    /// What EntKube remembers about a cluster it built: its shape and its machines. Null for a
    /// cluster that was registered from a kubeconfig, or that belongs to another tenant.
    /// </summary>
    public Task<BareMetalCluster?> FindAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
        talos.FindAsync(tenantId, clusterId, ct);

    /// <summary>The snapshots EntKube has stored for this cluster, newest first.</summary>
    public Task<IReadOnlyList<EtcdSnapshot>> ListSnapshotsAsync(Guid tenantId, Guid clusterId, int take = 10, CancellationToken ct = default) =>
        talos.ListSnapshotsAsync(tenantId, clusterId, take, ct);

    /// <summary>Choose the storage link this cluster's snapshots are kept on, or none.</summary>
    public Task<BareMetalOutcome> SetSnapshotDestinationAsync(Guid tenantId, Guid clusterId, Guid? storageLinkId, CancellationToken ct = default) =>
        talos.SetSnapshotDestinationAsync(tenantId, clusterId, storageLinkId, ct);

    /// <summary>
    /// Choose how often this cluster's etcd is snapshotted and for how long the snapshots
    /// are kept. The same for both kinds of cluster: the schedule does not care what the
    /// machines run.
    /// </summary>
    public Task<BareMetalOutcome> SetSnapshotScheduleAsync(Guid tenantId, Guid clusterId, int everyHours, int keepDays, CancellationToken ct = default) =>
        talos.SetSnapshotScheduleAsync(tenantId, clusterId, everyHours, keepDays, ct);

    public async Task<BareMetalOutcome> AddMachineAsync(
        Guid tenantId, Guid clusterId, string address, BareMetalMachineRole role, string? fingerprint,
        bool withoutSnapshot = false, CancellationToken ct = default) =>
        await WithEssentialsAsync(
            tenantId,
            await RunsKubeadmAsync(tenantId, clusterId, ct)
                ? await kubeadm.AddMachineAsync(tenantId, clusterId, address, role, fingerprint, withoutSnapshot, ct)
                : await talos.AddMachineAsync(tenantId, clusterId, address, role, fingerprint, withoutSnapshot, ct),
            ct);

    public async Task<BareMetalOutcome> RemoveMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, bool withoutSnapshot = false, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.RemoveMachineAsync(tenantId, clusterId, machineId, withoutSnapshot, ct)
            : await talos.RemoveMachineAsync(tenantId, clusterId, machineId, withoutSnapshot, ct);

    public async Task<BareMetalOutcome> DecommissionAsync(
        Guid tenantId, Guid clusterId, bool withoutSnapshot = false, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.DecommissionAsync(tenantId, clusterId, withoutSnapshot, ct)
            : await talos.DecommissionAsync(tenantId, clusterId, withoutSnapshot, ct);

    public async Task<BareMetalOutcome> TakeSnapshotAsync(
        Guid tenantId, Guid clusterId, string reason = "asked for by an operator", CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.TakeSnapshotAsync(tenantId, clusterId, reason, ct)
            : await talos.TakeSnapshotAsync(tenantId, clusterId, reason, ct);

    public async Task<BareMetalOutcome> RestoreAsync(
        Guid tenantId, Guid clusterId, Guid snapshotId, string address, string? fingerprint, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.RestoreAsync(tenantId, clusterId, snapshotId, address, fingerprint, ct)
            : await talos.RestoreAsync(tenantId, clusterId, snapshotId, address, fingerprint, ct);

    /// <summary>
    /// Renew now what runs out after a year, without waiting for the schedule. On a kubeadm
    /// cluster that is the control planes' certificates, and EntKube's kubeconfig with them.
    /// On a Talos cluster it is EntKube's kubeconfig only: Talos renews its machines'
    /// certificates itself.
    /// </summary>
    public async Task<BareMetalOutcome> RenewCertificatesAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.RenewCertificatesAsync(tenantId, clusterId, everything: true, DateTime.UtcNow, ct)
            : await talos.RenewKubeconfigAsync(tenantId, clusterId, DateTime.UtcNow, ct);

    /// <summary>
    /// Restart one machine of a cluster and stay until it is back. Both kinds of machine
    /// follow the same steps; a Talos machine is told over its API and a kubeadm machine over
    /// SSH. On Talos a restart is also what renews the kubelet's certificate.
    /// </summary>
    public async Task<BareMetalOutcome> RestartMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, bool withoutMovingWork = false, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.RestartMachineAsync(tenantId, clusterId, machineId, withoutMovingWork, ct: ct)
            : await talos.RestartMachineAsync(tenantId, clusterId, machineId, DateTime.UtcNow, withoutMovingWork, ct: ct);

    /// <summary>
    /// Restart every machine of a cluster, one at a time, in the background. This only puts
    /// the machines in line; the same line serves both kinds of cluster, and each machine in
    /// it is restarted the way its own button restarts it.
    /// </summary>
    public Task<BareMetalOutcome> RestartAllMachinesAsync(
        Guid tenantId, Guid clusterId, bool withoutMovingWork, CancellationToken ct = default) =>
        restartOfAll.AskAsync(tenantId, clusterId, withoutMovingWork, DateTime.UtcNow, upgrade: false, ct);

    private const string UpgradesAreForTalos = "Upgrading a machine's operating system from here is only for Talos clusters. A kubeadm cluster's machines run a Linux that is kept up to date by whoever looks after them.";

    /// <summary>
    /// Take one machine to the Talos release this EntKube works with. A kubeadm machine has
    /// no Talos on it, and the answer says so.
    /// </summary>
    public async Task<BareMetalOutcome> UpgradeMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, bool withoutMovingWork = false, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? BareMetalOutcome.Refused(UpgradesAreForTalos, clusterId)
            : await talos.UpgradeMachineAsync(tenantId, clusterId, machineId, DateTime.UtcNow, withoutMovingWork, ct: ct);

    /// <summary>
    /// Upgrade every machine of a Talos cluster, one at a time, in the background: the same
    /// line as a restart of all machines, with an upgrade as each machine's turn.
    /// </summary>
    public Task<BareMetalOutcome> UpgradeAllMachinesAsync(
        Guid tenantId, Guid clusterId, bool withoutMovingWork, CancellationToken ct = default) =>
        restartOfAll.AskAsync(tenantId, clusterId, withoutMovingWork, DateTime.UtcNow, upgrade: true, ct);

    /// <summary>
    /// Which Talos release each machine says it runs, by address. Empty for a kubeadm
    /// cluster, and for a cluster that is not this tenant's.
    /// </summary>
    public Task<IReadOnlyDictionary<string, string?>> TalosVersionsAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
        talos.TalosVersionsAsync(tenantId, clusterId, ct);

    /// <summary>
    /// Ask every machine of a kubeadm cluster, now, which updates of its operating system
    /// wait, and write down what each says. Nothing is installed. A Talos cluster is
    /// refused with the reason: its machines have no packages.
    /// </summary>
    public async Task<BareMetalOutcome> LookAtOsPatchesAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.LookAtOsPatchesNowAsync(tenantId, clusterId, DateTime.UtcNow, ct)
            : BareMetalOutcome.Refused(PatchesAreForKubeadm, clusterId);

    public const string PatchesAreForKubeadm =
        "Only the Linux machines of a kubeadm cluster have operating-system patches to report. A Talos machine has no packages: it is patched by upgrading Talos.";

    /// <summary>Stop a restart of all machines that is under way. What was not yet restarted is left alone.</summary>
    public Task<BareMetalOutcome> StopRestartingAllMachinesAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
        restartOfAll.StopAsync(tenantId, clusterId, ct);

    public async Task<ControlPlaneView> ObserveControlPlaneAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
        await RunsKubeadmAsync(tenantId, clusterId, ct)
            ? await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId, ct)
            : await talos.ObserveControlPlaneAsync(tenantId, clusterId, ct);

    /// <summary>
    /// Does this cluster run kubeadm? A cluster that is not found is sent the Talos way, which
    /// answers "not found" like every other request for a cluster that is not this tenant's.
    /// </summary>
    private async Task<bool> RunsKubeadmAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        BareMetalCluster? cluster = await talos.FindAsync(tenantId, clusterId, ct);
        return cluster?.Base == BareMetalBase.Kubeadm;
    }
}

/// <summary>
/// Does anything answer at this address and port right now? A function, so that the door
/// above can be tested without a network.
/// </summary>
public delegate Task<bool> AddressProbe(string host, int port, CancellationToken ct);

/// <summary>Knocks on an address the way any program would: by trying to connect to it.</summary>
public static class TcpKnock
{
    /// <summary>
    /// True when a machine is there. One that accepts the connection is, and so is one that
    /// refuses it: something had to be there to say no. Silence, or "no way to that address",
    /// means the address is free as far as EntKube can see.
    /// </summary>
    public static async Task<bool> SomethingAnswersAsync(string host, int port, CancellationToken ct)
    {
        using System.Net.Sockets.Socket socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        using CancellationTokenSource patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            await socket.ConnectAsync(host, port, patience.Token);
            return true;
        }
        catch (System.Net.Sockets.SocketException refused) when (refused.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
        {
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>
/// Gives a new kubeadm cluster its pod network by installing Cilium from the catalog, the same
/// way a blueprint step installs any component. So the network shows up among the cluster's
/// components and is upgraded like the rest.
/// </summary>
public class CatalogPodNetwork(CatalogComponentRegistrar registrar, ComponentInstallOrchestrator orchestrator)
{
    /// <summary>The catalog component that is the pod network.</summary>
    public const string ComponentKey = "cilium";

    /// <summary>Returns null when the network is installed, and otherwise why it is not.</summary>
    public async Task<string?> InstallAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        CatalogEntry? entry = ComponentCatalog.GetByKey(ComponentKey);

        if (entry is null)
        {
            return "the catalog has no Cilium entry";
        }

        ClusterComponent component = await registrar.ApplyAsync(clusterId, tenantId, entry, new Dictionary<string, string>(), ct: ct);
        HelmExecutionResult result = await orchestrator.InstallAsync(tenantId, component.Id, ct);

        return result.Success ? null : result.Output;
    }
}
