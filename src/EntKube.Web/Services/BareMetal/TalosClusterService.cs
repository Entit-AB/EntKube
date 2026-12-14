using System.Diagnostics;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>What <c>talosctl</c> said: its exit code and what it wrote.</summary>
public sealed record TalosCommandResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>The most useful single line for an operator: the error if there is one, else the output.</summary>
    public string Said => (Error.Trim().Length > 0 ? Error : Output).Trim();
}

/// <summary>
/// Runs <c>talosctl</c> with the given arguments. It is a function rather than a class so
/// that everything the service decides can be tested against pretend machines.
/// </summary>
public delegate Task<TalosCommandResult> TalosCommandRunner(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct);

/// <summary>
/// Takes the Kubernetes node of the machine at an address out of the cluster's list, once
/// the machine itself is gone. Returns null when the node is gone (or was never there), and
/// otherwise why it is still listed. A function so that this service needs no cluster to be tested.
/// </summary>
public delegate Task<string?> NodeForgetter(Guid tenantId, Guid clusterId, string address, CancellationToken ct);

/// <summary>
/// What came of asking Kubernetes to move the work off a machine's node. The node is first
/// closed to new work and then emptied. <c>WasAlreadyClosed</c> says that somebody had closed
/// it before we came, which means it is not ours to open again. <c>Problem</c> is null when
/// the node is empty, and otherwise why it is not.
/// </summary>
public sealed record NodeEmptied(bool WasAlreadyClosed, string? Problem)
{
    /// <summary>
    /// What an operator is told when a machine was not restarted because its work could not
    /// be moved: there is a way on, and this is what it costs. Said the same for every kind
    /// of machine.
    /// </summary>
    public const string RestartAnywayHint = " You can choose to restart it without moving anything first; what runs on it is then ended as the machine goes down and started on other machines afterwards, whatever its disruption budget says.";

    /// <summary>The same, for a machine that was not upgraded.</summary>
    public const string UpgradeAnywayHint = " You can choose to upgrade it without moving anything first; what runs on it is then ended as the machine goes down and started on other machines afterwards, whatever its disruption budget says.";
}

/// <summary>
/// Closes the Kubernetes node of the machine at an address to new work and moves what runs
/// on it to other machines. A function, for the same reason as <see cref="NodeForgetter"/>.
/// </summary>
public delegate Task<NodeEmptied> NodeEmptier(Guid tenantId, Guid clusterId, string address, CancellationToken ct);

/// <summary>
/// Opens the Kubernetes node of the machine at an address to new work again. Returns null
/// when it is open, and otherwise why it is not.
/// </summary>
public delegate Task<string?> NodeReopener(Guid tenantId, Guid clusterId, string address, CancellationToken ct);

/// <summary>How patiently EntKube waits for a machine: how often it looks, and how many times.</summary>
public sealed record TalosPacing(TimeSpan Interval, int Attempts)
{
    /// <summary>A machine that installs to disk and reboots can take several minutes: look every five seconds for ten.</summary>
    public static TalosPacing Patient { get; } = new TalosPacing(TimeSpan.FromSeconds(5), 120);

    /// <summary>For tests: do not wait between looks.</summary>
    public static TalosPacing Immediate { get; } = new TalosPacing(TimeSpan.Zero, 3);
}

/// <summary>What an operator fills in to create a cluster from its first machine.</summary>
public sealed record NewTalosCluster(
    Guid EnvironmentId,
    string Name,
    string Endpoint,
    string KubernetesVersion,
    int ControlPlanes,
    string? InstallDisk,
    string FirstMachineAddress,
    string? FirstMachineFingerprint,
    IReadOnlyList<string> RegistryMirrors,
    string? InstallImage = null,
    bool WorkloadsOnControlPlanes = false,
    string? ServiceAddresses = null,
    BareMetalStorage Volumes = BareMetalStorage.None,
    bool SharedApiAddress = false);

/// <summary>How a request ended, in words for the operator. A refusal changes nothing.</summary>
public sealed record BareMetalOutcome(bool Succeeded, string Message, Guid? ClusterId = null)
{
    public static BareMetalOutcome Refused(string why, Guid? clusterId = null) => new BareMetalOutcome(false, why, clusterId);

    public static BareMetalOutcome Done(string what, Guid? clusterId = null) => new BareMetalOutcome(true, what, clusterId);

    /// <summary>
    /// True when the answer is "not now" and nothing was attempted: somebody else is busy
    /// with the cluster, or the thing asked for has already been done by another. Whoever
    /// works through a list can look again later instead of treating it as a failure.
    /// </summary>
    public bool NothingWasTried { get; init; }

    public static BareMetalOutcome NotNow(string why, Guid? clusterId = null) => new BareMetalOutcome(false, why, clusterId) { NothingWasTried = true };
}

/// <summary>What EntKube can see of a cluster's control plane right now.</summary>
public sealed record ControlPlaneView(IReadOnlyList<EtcdMember> Members, string? Problem);

/// <summary>
/// Builds a Kubernetes cluster out of machines that run Talos Linux, and changes which
/// machines it is made of afterwards.
///
/// The operator boots a machine from the Talos image and gives EntKube its address. EntKube
/// keeps the cluster's secrets in the vault, produces each machine's configuration from them
/// when it is needed, and hands it over. This is the work Sidero's Omni service does; here
/// it is done by EntKube itself.
///
/// Every change to the control plane goes through <see cref="ControlPlaneRules"/> first, and
/// only one such change runs at a time per cluster.
/// </summary>
public class TalosClusterService(
    IDbContextFactory<FleetDbContext> dbFactory,
    VaultService vault,
    TalosCommandRunner talosctl,
    ISnapshotStore snapshots,
    NodeForgetter forgetNode,
    NodeEmptier emptyNode,
    NodeReopener reopenNode,
    ILogger<TalosClusterService> logger,
    TalosPacing? pacing = null)
{
    /// <summary>The name the cluster's secrets bundle has in the vault.</summary>
    public const string SecretsBundleName = "talos-secrets";

    /// <summary>The name the key that seals the cluster's etcd snapshots has in the vault.</summary>
    public const string SnapshotKeyName = "talos-snapshot-key";

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Slow = TimeSpan.FromMinutes(5);

    /// <summary>How long talosctl is left to follow one machine through an upgrade. It gives up by itself after twenty minutes.</summary>
    private static readonly TimeSpan UpgradePatience = TimeSpan.FromMinutes(22);

    private readonly TalosPacing pace = pacing ?? TalosPacing.Patient;

    // What EntKube remembers about the cluster, and the keeping of its sealed snapshots. Both
    // are the same whichever operating system the machines run.
    private readonly BareMetalRecords records = new BareMetalRecords(dbFactory);
    private readonly EtcdSnapshotKeeper keeper = new EtcdSnapshotKeeper(dbFactory, vault, snapshots, SnapshotKeyName, logger);

    // ──────── Creating a cluster ────────

    /// <summary>
    /// An operator has one machine waiting and wants a cluster. We check what they asked for,
    /// make the cluster's secrets, configure that machine as the first control plane, start
    /// etcd on it, and register the result like any other cluster.
    /// </summary>
    public async Task<BareMetalOutcome> CreateAsync(Guid tenantId, NewTalosCluster request, CancellationToken ct = default)
    {
        // First, is the request something we can build? Nothing has been touched yet,
        // so a refusal here costs the operator nothing.

        string? flaw = WhatIsWrongWith(request);

        if (flaw is not null)
        {
            return BareMetalOutcome.Refused(flaw);
        }

        string? notWaiting = await WhyNotWaitingAsync(request.FirstMachineAddress, ct);

        if (notWaiting is not null)
        {
            return BareMetalOutcome.Refused(notWaiting);
        }

        // Now we write down what is about to exist: the cluster, what it is meant to look
        // like, and its first machine. The cluster is marked as changing from the first
        // moment, so nobody adds a second machine to a control plane that is not up yet.

        Guid clusterId = Guid.NewGuid();
        Guid machineId = Guid.NewGuid();

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            bool nameTaken = await db.KubernetesClusters.AnyAsync(c => c.TenantId == tenantId && c.Name == request.Name, ct);

            if (nameTaken)
            {
                return BareMetalOutcome.Refused($"This tenant already has a cluster called {request.Name}.");
            }

            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId,
                TenantId = tenantId,
                EnvironmentId = request.EnvironmentId,
                Name = request.Name,
                ApiServerUrl = request.Endpoint,
                ProvisioningStatus = ClusterProvisioningStatus.Provisioning,
            });

            db.BareMetalClusters.Add(new BareMetalCluster
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ClusterId = clusterId,
                Base = BareMetalBase.Talos,
                Endpoint = request.Endpoint,
                KubernetesVersion = request.KubernetesVersion,
                IntendedControlPlanes = request.ControlPlanes,
                InstallDisk = request.InstallDisk,
                InstallImage = string.IsNullOrWhiteSpace(request.InstallImage) ? null : request.InstallImage.Trim(),
                WorkloadsOnControlPlanes = request.WorkloadsOnControlPlanes,
                ServiceAddresses = string.IsNullOrWhiteSpace(request.ServiceAddresses) ? null : request.ServiceAddresses.Trim(),
                Volumes = request.Volumes,
                SharedApiAddress = request.SharedApiAddress,
                RegistryMirrors = request.RegistryMirrors.Count == 0 ? null : string.Join("\n", request.RegistryMirrors),
                ChangeInProgress = "creating the cluster",
                ChangeStartedAt = DateTime.UtcNow,
                Machines =
                [
                    new BareMetalMachine
                    {
                        Id = machineId,
                        Address = request.FirstMachineAddress,
                        Role = BareMetalMachineRole.ControlPlane,
                        Fingerprint = request.FirstMachineFingerprint,
                    },
                ],
            });

            await db.SaveChangesAsync(ct);
        }

        try
        {
            // The secrets bundle is the cluster's identity: its certificate authorities and
            // join tokens. It is made once and kept in the vault. Every configuration this
            // cluster's machines will ever get is produced from it.

            string workDirectory = NewWorkDirectory();

            try
            {
                string secretsFile = Path.Combine(workDirectory, "secrets.yaml");
                await MustAsync(TalosCommands.GenerateSecrets(secretsFile), Quick, "create the cluster's secrets", ct);
                await vault.SetClusterSecretAsync(tenantId, clusterId, SecretsBundleName, await File.ReadAllTextAsync(secretsFile, ct), ct);
            }
            finally
            {
                TryDelete(workDirectory);
            }

            string kubeconfig = await WithConfigurationAsync(tenantId, clusterId, async files =>
            {
                // Hand the first machine its configuration. It installs, restarts and then
                // waits: a first control plane does not start etcd until it is told to. With a
                // shared API address, nobody answers on that address until etcd is up either.

                IReadOnlyList<string> itsOwn = await WhatIsThisMachinesAloneAsync(
                    request.SharedApiAddress, request.Endpoint, request.FirstMachineAddress, isControlPlane: true, ct);

                await MustAsync(
                    TalosCommands.ApplyToWaitingMachine(request.FirstMachineAddress, files.ControlPlane, request.FirstMachineFingerprint, itsOwn),
                    Slow, $"configure {request.FirstMachineAddress}", ct);

                // Tell it. The machine needs a moment before it accepts the cluster's
                // credentials, so we ask until it does. This is the only bootstrap this
                // cluster will ever see; every later control plane joins the etcd it starts.

                await RetryAsync(
                    () => talosctl(TalosCommands.Bootstrap(files.TalosConfig, request.FirstMachineAddress), Quick, ct),
                    $"start etcd on {request.FirstMachineAddress}", ct);

                await WaitUntilRunningAsync(files.TalosConfig, request.FirstMachineAddress, ct);

                // With the control plane up, fetch the administrator's kubeconfig.

                string kubeconfigFile = Path.Combine(files.Directory, "kubeconfig");
                await MustAsync(TalosCommands.FetchKubeconfig(files.TalosConfig, request.FirstMachineAddress, kubeconfigFile), Quick, "fetch the kubeconfig", ct);
                return await File.ReadAllTextAsync(kubeconfigFile, ct);
            }, ct);

            // Register it. From here on this is a cluster like any other in EntKube.

            (bool stored, string? storeError, _) = await vault.SetClusterKubeconfigAsync(
                tenantId, clusterId,
                new KubeconfigBundle
                {
                    ConfigYaml = kubeconfig,
                    ApiServerUrl = request.Endpoint,
                    ContextName = null,

                    // The certificate inside lasts a year. Written down, so that the advisor's
                    // warning about credentials that run out covers this one too.
                    ExpiresAt = CertificateWatch.KubeconfigRunsOut(kubeconfig),
                },
                updatedBy: "bare-metal", ct);

            if (!stored)
            {
                throw new InvalidOperationException(storeError ?? "The kubeconfig could not be stored in the vault.");
            }

            await FinishAsync(clusterId, machineId, ClusterProvisioningStatus.Provisioned, error: null, ct);
            return BareMetalOutcome.Done($"Cluster {request.Name} is up on {request.FirstMachineAddress}.", clusterId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Something on the way did not work. We keep the records, marked as failed and
            // with the reason, so the operator can see what happened; and we take the
            // "changing" mark off, or a failed creation would lock the cluster for good.

            logger.LogError(ex, "Creating bare-metal cluster {ClusterId} failed", clusterId);
            await FinishAsync(clusterId, machineId, ClusterProvisioningStatus.Failed, ex.Message, ct);
            return BareMetalOutcome.Refused(ex.Message, clusterId);
        }
    }

    // ──────── Adding a machine ────────

    /// <summary>
    /// An operator has another machine waiting and wants it in the cluster, as a control
    /// plane or as a worker. A worker simply joins. A control plane takes a seat in etcd,
    /// so the rules are asked first and the cluster is marked as changing while it joins.
    /// </summary>
    public async Task<BareMetalOutcome> AddMachineAsync(
        Guid tenantId, Guid clusterId, string address, BareMetalMachineRole role, string? fingerprint,
        bool withoutSnapshot = false, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        address = address.Trim();

        if (cluster.Machines.Any(m => m.Address == address))
        {
            return BareMetalOutcome.Refused($"{address} is already part of this cluster.");
        }

        // The shared API address belongs to whichever control plane holds it at the moment.
        // A machine that had it as its own would fight the others for it.

        if (cluster.SharedApiAddress && HostOf(cluster.Endpoint) == address)
        {
            return BareMetalOutcome.Refused($"{address} is the address the control planes share for the cluster's API. A machine needs an address of its own.");
        }

        string? notWaiting = await WhyNotWaitingAsync(address, ct);

        if (notWaiting is not null)
        {
            return BareMetalOutcome.Refused(notWaiting);
        }

        bool isControlPlane = role == BareMetalMachineRole.ControlPlane;

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            if (isControlPlane)
            {
                // Look at etcd as it is now and ask the rules. Only if they agree do we
                // take the "changing" mark, and taking it can still fail if somebody else
                // got there in the same instant.

                ControlPlaneView view = await ObserveAsync(cluster, files.TalosConfig, ct);

                if (view.Problem is not null)
                {
                    return BareMetalOutcome.Refused(view.Problem);
                }

                ControlPlaneDecision decision = ControlPlaneRules.MayAdd(view.Members, cluster.IntendedControlPlanes, cluster.HasChangeRunning(DateTime.UtcNow));

                if (!decision.Allowed)
                {
                    return BareMetalOutcome.Refused(decision.Reason);
                }

                if (!await TryClaimChangeAsync(cluster.Id, $"adding control plane {address}", ct))
                {
                    return BareMetalOutcome.Refused(ControlPlaneRules.MayAdd(view.Members, cluster.IntendedControlPlanes, anotherChangeIsRunning: true).Reason);
                }

                // The last rule: a copy of etcd is stored outside the cluster before its
                // membership changes. If that cannot be done the change does not begin,
                // unless the operator has said in so many words to go on without one.

                string? noSnapshot = withoutSnapshot ? null : await SnapshotAsync(tenantId, cluster, files.TalosConfig, view, $"before adding control plane {address}", ct);

                if (noSnapshot is not null)
                {
                    await ReleaseChangeAsync(cluster.Id, ct);
                    return BareMetalOutcome.Refused(noSnapshot + WithoutSnapshotHint);
                }
            }

            Guid machineId = await RememberMachineAsync(cluster.Id, address, role, fingerprint, ct);

            try
            {
                // Hand over the configuration for its role. A joiner needs nothing else:
                // it finds the cluster through the API address in its configuration. A control
                // plane of a cluster with a shared API address is also told to help answer on it.

                IReadOnlyList<string> itsOwn = await WhatIsThisMachinesAloneAsync(cluster.SharedApiAddress, cluster.Endpoint, address, isControlPlane, ct);

                await MustAsync(
                    TalosCommands.ApplyToWaitingMachine(address, isControlPlane ? files.ControlPlane : files.Worker, fingerprint, itsOwn),
                    Slow, $"configure {address}", ct);

                await WaitUntilRunningAsync(files.TalosConfig, address, ct);

                if (isControlPlane)
                {
                    // Up is not the same as joined. A new control plane first copies etcd's
                    // data as a learner; the change is over when it votes.

                    await WaitUntilVotingAsync(cluster, files.TalosConfig, address, ct);
                }

                await SetMachineAsync(machineId, BareMetalMachineState.Member, error: null, ct);
                return BareMetalOutcome.Done($"{address} joined as a {(isControlPlane ? "control plane" : "worker")}.", clusterId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Adding {Address} to bare-metal cluster {ClusterId} failed", address, clusterId);
                await SetMachineAsync(machineId, BareMetalMachineState.Failed, ex.Message, ct);
                return BareMetalOutcome.Refused(ex.Message, clusterId);
            }
            finally
            {
                if (isControlPlane)
                {
                    await ReleaseChangeAsync(cluster.Id, ct);
                }
            }
        }, ct);
    }

    // ──────── A machine that fetches its configuration itself ────────

    /// <summary>
    /// The configuration a worker of this cluster starts from, as text. A machine that
    /// announced itself at boot cannot be handed its configuration the way a waiting machine
    /// is: it takes one only from the address it asks. So the text is produced here and given
    /// to whoever answers that machine. It holds the cluster's keys; the caller hands it to the
    /// machine and keeps it nowhere.
    /// </summary>
    /// <param name="providerId">
    /// The name the machine's node is to carry towards the cluster's autoscaler. The kubelet
    /// writes it on the node when it registers, and it cannot be changed afterwards, so it
    /// is part of the configuration and not something done to the node later.
    /// </param>
    public async Task<string> WorkerConfigurationAsync(Guid tenantId, Guid clusterId, string? providerId = null, CancellationToken ct = default) =>
        await WithConfigurationAsync(
            tenantId, clusterId,
            async files => await File.ReadAllTextAsync(files.Worker, ct),
            ct,
            workerPatch: providerId is null ? null : TalosCommands.ProviderIdPatch(providerId));

    /// <summary>
    /// Does the machine at this address answer as one of the cluster's, and say that
    /// everything on it runs? Asked once; "no" covers a machine that is still installing as
    /// well as one that will never come.
    /// </summary>
    public async Task<bool> HasComeUpAsync(Guid tenantId, Guid clusterId, string address, CancellationToken ct = default) =>
        await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            TalosCommandResult answer = await talosctl(TalosCommands.StageOfMachine(files.TalosConfig, address, address), Quick, ct);
            return answer.Succeeded && TalosCommands.ParseMachineStage(answer.Output) == TalosMachineStage.Running;
        }, ct);

    // ──────── Removing a machine ────────

    /// <summary>
    /// An operator wants a machine out of the cluster. A worker is drained, wiped and
    /// forgotten. A control plane holds a seat in etcd, so the rules are asked first; a dead
    /// one has its seat taken away through a living one, a healthy one gives it up itself.
    /// </summary>
    public async Task<BareMetalOutcome> RemoveMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, bool withoutSnapshot = false, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);
        BareMetalMachine? machine = cluster?.Machines.FirstOrDefault(m => m.Id == machineId);

        if (cluster is null || machine is null)
        {
            return BareMetalOutcome.Refused("Machine not found in this cluster.");
        }

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            if (machine.Role == BareMetalMachineRole.Worker)
            {
                // A graceful reset cordons and drains the node, then wipes the machine and
                // sends it back to waiting for a configuration.

                TalosCommandResult reset = await talosctl(TalosCommands.Reset(files.TalosConfig, machine.Address, machine.Address, graceful: true), Slow, ct);
                await ForgetMachineAsync(machine.Id, ct);

                string leftover = await NodeLeftoverAsync(tenantId, clusterId, machine.Address, ct);

                return reset.Succeeded
                    ? BareMetalOutcome.Done($"{machine.Address} was drained and wiped.{leftover}", clusterId)
                    : BareMetalOutcome.Done($"{machine.Address} did not answer, so it was not wiped. It is no longer listed here.{leftover}", clusterId);
            }

            ControlPlaneView view = await ObserveAsync(cluster, files.TalosConfig, ct);

            if (view.Problem is not null)
            {
                return BareMetalOutcome.Refused(view.Problem);
            }

            EtcdMember? seat = view.Members.FirstOrDefault(m => m.Address == machine.Address);

            if (seat is null)
            {
                // The machine holds no seat: it never finished joining, or its seat is
                // already gone. There is nothing in etcd to protect, so we only forget it.

                await ForgetMachineAsync(machine.Id, ct);
                return BareMetalOutcome.Done($"{machine.Address} held no seat in etcd and is no longer listed.", clusterId);
            }

            ControlPlaneDecision decision = ControlPlaneRules.MayRemove(view.Members, seat.Id, cluster.HasChangeRunning(DateTime.UtcNow));

            if (!decision.Allowed)
            {
                return BareMetalOutcome.Refused(decision.Reason);
            }

            if (!await TryClaimChangeAsync(cluster.Id, $"removing control plane {machine.Address}", ct))
            {
                return BareMetalOutcome.Refused(ControlPlaneRules.MayRemove(view.Members, seat.Id, anotherChangeIsRunning: true).Reason);
            }

            // As when adding: a copy of etcd is stored first, or the change does not begin.

            string? noSnapshot = withoutSnapshot ? null : await SnapshotAsync(tenantId, cluster, files.TalosConfig, view, $"before removing control plane {machine.Address}", ct);

            if (noSnapshot is not null)
            {
                await ReleaseChangeAsync(cluster.Id, ct);
                return BareMetalOutcome.Refused(noSnapshot + WithoutSnapshotHint);
            }

            try
            {
                if (!seat.IsHealthy)
                {
                    // The machine is gone, so nothing can be asked of it. A living control
                    // plane is told to take its seat away.

                    string living = view.Members.First(m => m.IsHealthy).Address;
                    await MustAsync(TalosCommands.EtcdRemoveMember(files.TalosConfig, living, seat.Id), Quick, $"remove {machine.Address} from etcd", ct);
                }
                else
                {
                    // The machine is well, so it is asked to give up its own seat. We do
                    // not leave this to the reset: on a real machine a reset was seen to stop
                    // etcd and shut down with the seat still held, which turns a healthy
                    // member into a dead one.

                    await MustAsync(TalosCommands.EtcdLeave(files.TalosConfig, machine.Address), Slow, $"have {machine.Address} leave etcd", ct);
                }

                // Either way, the change is over when etcd no longer lists the seat. Until
                // then the machine stays in our list and keeps its disks: forgetting or
                // wiping it early would hide a member that etcd still counts.

                await WaitUntilSeatIsGoneAsync(cluster, files.TalosConfig, machine.Address, ct);

                if (seat.IsHealthy)
                {
                    // Now it is only a machine. Wipe it and send it back to waiting. It has
                    // already left etcd, so the reset is told not to try that again. A wipe
                    // that fails does not undo the removal; the operator is told.

                    TalosCommandResult wiped = await talosctl(TalosCommands.Reset(files.TalosConfig, machine.Address, machine.Address, graceful: false), Slow, ct);

                    if (!wiped.Succeeded)
                    {
                        await ForgetMachineAsync(machine.Id, ct);
                        return BareMetalOutcome.Done($"{machine.Address} left the control plane, but could not be wiped: {wiped.Said}", clusterId);
                    }
                }

                await ForgetMachineAsync(machine.Id, ct);

                string leftover = await NodeLeftoverAsync(tenantId, clusterId, machine.Address, ct);

                return BareMetalOutcome.Done((decision.Caution ?? $"{machine.Address} is no longer a control plane of this cluster.") + leftover, clusterId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Removing {Address} from bare-metal cluster {ClusterId} failed", machine.Address, clusterId);
                await SetMachineAsync(machine.Id, BareMetalMachineState.Failed, ex.Message, ct);
                return BareMetalOutcome.Refused(ex.Message, clusterId);
            }
            finally
            {
                await ReleaseChangeAsync(cluster.Id, ct);
            }
        }, ct);
    }

    // ──────── Restarting a machine, and upgrading Talos on one ────────

    /// <summary>
    /// An operator wants a machine restarted: because its kubelet's certificate is about to
    /// run out, or because it is misbehaving. The machine keeps its disks, its configuration
    /// and its place in the cluster.
    ///
    /// Left to itself, a Talos machine ends what runs on it as it goes down, and Kubernetes
    /// starts replacements on other machines afterwards, whether or not the workload had
    /// said it may be interrupted. So EntKube asks Kubernetes to move the work first, unless
    /// the operator says not to: the machine's node is closed to new work and what runs on
    /// it is moved while the machine is still up, as far as each workload allows. When
    /// something may not be moved the machine is not restarted, and the operator reads why.
    ///
    /// EntKube's other part is to say no when the restart would stop the cluster, to make
    /// sure nothing else is changing meanwhile, and to stay until it has seen the machine back.
    /// </summary>
    public Task<BareMetalOutcome> RestartMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, DateTime now, bool withoutMovingWork = false, bool onlyInItsTurn = false,
        CancellationToken ct = default) =>
        TakeDownAndBringBackAsync(tenantId, clusterId, machineId, now, withoutMovingWork, onlyInItsTurn, upgrade: false, ct);

    /// <summary>
    /// An operator wants a machine taken to the Talos release this EntKube works with
    /// (<see cref="BareMetalPlan.TalosVersion"/>), because the machine was installed by an
    /// earlier EntKube and runs an older one.
    ///
    /// An upgrade is a restart with one more thing in it: before the machine goes down it
    /// fetches the new release and writes it beside the one it runs, and it comes up in the
    /// new one. So everything a restart is careful about holds here too, and the same steps
    /// are taken: the rules for a control plane, one change at a time, the work moved first.
    /// What is added is asked before anything is touched: which release the machine runs,
    /// whether the new one may follow it (<see cref="TalosUpgradeRules"/>), and which image
    /// holds it for this cluster. And afterwards EntKube asks the machine which release it
    /// runs now, because Talos goes back to the old one when the new one does not start.
    /// </summary>
    public Task<BareMetalOutcome> UpgradeMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, DateTime now, bool withoutMovingWork = false, bool onlyInItsTurn = false,
        CancellationToken ct = default) =>
        TakeDownAndBringBackAsync(tenantId, clusterId, machineId, now, withoutMovingWork, onlyInItsTurn, upgrade: true, ct);

    /// <summary>
    /// The steps a restart and an upgrade share, from "may this machine go down at all" to
    /// "its node takes work again". <paramref name="upgrade"/> says which of the two orders
    /// the machine is given in the middle.
    /// </summary>
    private async Task<BareMetalOutcome> TakeDownAndBringBackAsync(
        Guid tenantId, Guid clusterId, Guid machineId, DateTime now, bool withoutMovingWork, bool onlyInItsTurn, bool upgrade,
        CancellationToken ct)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);
        BareMetalMachine? machine = cluster?.Machines.FirstOrDefault(m => m.Id == machineId);

        if (cluster is null || machine is null || cluster.Base != BareMetalBase.Talos)
        {
            return BareMetalOutcome.Refused("Machine not found in this cluster.");
        }

        // The words for what is being done, used in what the operator reads.

        string toDo = upgrade ? "upgrade" : "restart";
        string done = upgrade ? "upgraded" : "restarted";
        string doing = upgrade ? "upgrading" : "restarting";

        if (machine.State != BareMetalMachineState.Member)
        {
            // A machine that is still joining, or on its way out, is in the middle of
            // something else. Taking it down now would break that off halfway.

            return BareMetalOutcome.Refused($"{machine.Address} is not a settled member of this cluster, so it is not {done} from here. Let what is happening to it finish, or remove it and add it again.");
        }

        bool holdsASeat = machine.Role == BareMetalMachineRole.ControlPlane;

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            if (holdsASeat)
            {
                // A control plane is one of the machines etcd needs in order to agree. The
                // rules look at who is answering right now and decide whether it can be spared.

                ControlPlaneView view = await ObserveAsync(cluster, files.TalosConfig, ct);
                EtcdMember? seat = view.Members.FirstOrDefault(m => m.Address == machine.Address);

                if (seat is not null)
                {
                    ControlPlaneDecision decision = ControlPlaneRules.MayRestart(view.Members, seat.Id, cluster.HasChangeRunning(DateTime.UtcNow));

                    if (!decision.Allowed)
                    {
                        // "Somebody else is busy with this cluster" is no verdict on the
                        // restart itself, and is said in a way a list-worker can tell apart.

                        return cluster.HasChangeRunning(DateTime.UtcNow)
                            ? BareMetalOutcome.NotNow(decision.Reason, clusterId)
                            : BareMetalOutcome.Refused(decision.Reason);
                    }
                }

                // When no control plane answered at all, or this one holds no seat, there is
                // no agreement left to protect, and a restart may be the repair. We go on.
            }

            // One thing at a time happens to a cluster's machines, workers included: a
            // restart in the middle of an add or a restore is how a change goes wrong.

            if (cluster.HasChangeRunning(DateTime.UtcNow) || !await TryClaimChangeAsync(cluster.Id, $"{doing} {machine.Address}", ct))
            {
                return BareMetalOutcome.NotNow(OneAtATime, clusterId);
            }

            try
            {
                // A restart of all machines works through a line, and more than one copy of
                // EntKube may be working through it. Now that the cluster is ours, we look
                // once more: if another copy has taken this machine since, it is not taken
                // a second time.

                if (onlyInItsTurn && !await records.IsQueuedForRestartAsync(machine.Id, ct))
                {
                    return BareMetalOutcome.NotNow($"{machine.Address} is no longer waiting for its turn.", clusterId);
                }

                // Before the order is given we note which start this is. That is how we
                // later tell "it is back" from "it has not gone down yet": a machine told
                // to restart keeps answering for some seconds while it winds down.

                TalosCommandResult before = await talosctl(TalosCommands.ReadBootId(files.TalosConfig, machine.Address), Quick, ct);

                if (!before.Succeeded || before.Output.Trim().Length == 0)
                {
                    return BareMetalOutcome.Refused(
                        upgrade
                            ? $"{machine.Address} does not answer, so it cannot be asked to upgrade. Bring it back first; it is upgraded like the others once it answers."
                            : $"{machine.Address} does not answer, so it cannot be asked to restart. Restart it by its power switch or from its management console; it rejoins the cluster by itself.",
                        clusterId);
                }

                // For an upgrade, three questions are settled while the machine is still
                // untouched: which release it runs, whether the new one may follow it, and
                // which image holds the new one.

                TalosUpgrade? plan = null;

                if (upgrade)
                {
                    (TalosUpgrade? planned, BareMetalOutcome? instead) = await PlanUpgradeAsync(cluster, machine, files.TalosConfig, onlyInItsTurn, ct);

                    if (instead is not null)
                    {
                        return instead;
                    }

                    plan = planned;
                }

                // Now the work on the machine. With only one machine there is nowhere to
                // move it to, so nothing is asked of Kubernetes then.

                bool hasSomewhereToGo = cluster.Machines.Count(m => m.State == BareMetalMachineState.Member) > 1;
                bool openItAfterwards = false;
                string moved = "";

                if (!withoutMovingWork && hasSomewhereToGo)
                {
                    NodeEmptied emptied = await emptyNode(tenantId, clusterId, machine.Address, ct);

                    if (emptied.Problem is not null)
                    {
                        // Something on the machine could not be moved: it may not be
                        // interrupted, or nothing else has room for it. The machine stays up.
                        // The node was closed on the way, so we open it again, unless it
                        // was somebody else who had closed it.

                        string stillClosed = emptied.WasAlreadyClosed ? "" : await OpenNodeAgainAsync(tenantId, clusterId, machine.Address, ct);

                        return BareMetalOutcome.Refused(
                            $"What runs on {machine.Address} could not be moved to other machines, so it was not {done}: {emptied.Problem.TrimEnd('.')}.{stillClosed}{(upgrade ? NodeEmptied.UpgradeAnywayHint : NodeEmptied.RestartAnywayHint)}", clusterId);
                    }

                    openItAfterwards = !emptied.WasAlreadyClosed;

                    moved = emptied.WasAlreadyClosed
                        ? $" What ran on it was moved to other machines first. Its node was closed to new work before the {toDo} and was left closed."
                        : " What ran on it was moved to other machines first.";
                }

                BareMetalOutcome outcome = await GiveTheOrderAndStayAsync(cluster, machine, files.TalosConfig, before.Output.Trim(), now, plan, ct);

                if (outcome.Succeeded)
                {
                    // If the machine stood in line for a restart of all machines, it has had
                    // its turn, whoever gave it. This is written down while the cluster is
                    // still ours, so that nobody can take the same machine in between.

                    await records.UnqueueRestartAsync(machine.Id, ct);
                }

                // However it went, a node we closed is opened again: a machine that comes
                // back later, by itself or by hand, should take work without anybody
                // having to remember that it was closed.

                string leftClosed = openItAfterwards ? await OpenNodeAgainAsync(tenantId, clusterId, machine.Address, ct) : "";

                return outcome with { Message = outcome.Message + (outcome.Succeeded ? moved : "") + leftClosed };
            }
            finally
            {
                await ReleaseChangeAsync(cluster.Id, ct);
            }
        }, ct);
    }

    /// <summary>What an upgrade of one machine comes to: the release it runs, the one it is taken to, and the image that holds it.</summary>
    private sealed record TalosUpgrade(string From, string To, string Image);

    /// <summary>
    /// Settle what an upgrade of this machine would be, without touching the machine.
    /// Returns the plan, or the answer to give instead when there is nothing to upgrade or
    /// the upgrade may not be given.
    /// </summary>
    private async Task<(TalosUpgrade? Plan, BareMetalOutcome? Instead)> PlanUpgradeAsync(
        BareMetalCluster cluster, BareMetalMachine machine, string talosConfig, bool onlyInItsTurn, CancellationToken ct)
    {
        TalosCommandResult asked = await talosctl(TalosCommands.ReadVersion(talosConfig, machine.Address), Quick, ct);
        string? runs = asked.Succeeded ? TalosCommands.ParseVersion(asked.Output) : null;

        if (runs is null)
        {
            return (null, BareMetalOutcome.Refused(
                $"{machine.Address} did not say which Talos release it runs, so it is not upgraded. Try again; if it stays silent, look at the machine.", cluster.ClusterId));
        }

        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade(runs, BareMetalPlan.TalosVersion);

        if (decision.NothingToDo)
        {
            if (!onlyInItsTurn)
            {
                // Asked anyway, Talos would install the same release again and restart the
                // machine. Nobody who asks for an upgrade means that.

                return (null, BareMetalOutcome.Refused($"{machine.Address} already runs Talos {BareMetalPlan.TalosVersion}, so there is nothing to upgrade. To restart it, use its restart button.", cluster.ClusterId));
            }

            // In an upgrade of all machines, a machine that is already there has had its
            // turn. That is no failure, and the run goes on with the next one.

            await records.UnqueueRestartAsync(machine.Id, ct);
            return (null, BareMetalOutcome.Done($"{machine.Address} already runs Talos {BareMetalPlan.TalosVersion}; nothing was done to it.", cluster.ClusterId));
        }

        if (!decision.Allowed)
        {
            return (null, BareMetalOutcome.Refused($"{machine.Address} was not upgraded. {decision.Reason}", cluster.ClusterId));
        }

        TalosUpgradeImage image = TalosUpgradeRules.ImageFor(cluster.InstallImage, BareMetalPlan.TalosVersion);

        if (image.Image is null)
        {
            return (null, BareMetalOutcome.Refused($"{machine.Address} was not upgraded. {image.Problem}", cluster.ClusterId));
        }

        return (new TalosUpgrade(runs, BareMetalPlan.TalosVersion, image.Image), null);
    }

    /// <summary>
    /// Give the order, and stay until the machine has been seen back: started anew, running,
    /// and for a control plane with its etcd answering. After an upgrade, also on the new
    /// release. Then read its kubelet's new certificate.
    /// </summary>
    private async Task<BareMetalOutcome> GiveTheOrderAndStayAsync(
        BareMetalCluster cluster, BareMetalMachine machine, string talosConfig, string startBefore, DateTime now, TalosUpgrade? upgrade,
        CancellationToken ct)
    {
        try
        {
            if (upgrade is null)
            {
                TalosCommandResult told = await talosctl(TalosCommands.Reboot(talosConfig, machine.Address), Quick, ct);

                if (!told.Succeeded)
                {
                    return BareMetalOutcome.Refused($"{machine.Address} did not take the order to restart: {told.Said}", cluster.ClusterId);
                }
            }
            else
            {
                // talosctl stays with the machine until it is back, and gives up by itself
                // after twenty minutes. When the image cannot be fetched it says so within
                // a second, and the machine is as it was.

                TalosCommandResult told = await talosctl(TalosCommands.Upgrade(talosConfig, machine.Address, upgrade.Image), UpgradePatience, ct);

                if (!told.Succeeded)
                {
                    return BareMetalOutcome.Refused(
                        $"{machine.Address} was not upgraded: {LastLine(told.Said)} Look at the machine list again before trying once more: if the machine is away, it may still be in the middle of the upgrade.", cluster.ClusterId);
                }
            }

            await WaitUntilStartedAnewAsync(talosConfig, machine.Address, startBefore, ct);

            if (machine.Role == BareMetalMachineRole.ControlPlane)
            {
                // The machine is up, but a control plane is not back until its etcd
                // serves again. Coming back sooner would invite the next restart too early.

                await WaitUntilSeatAnswersAsync(cluster, talosConfig, machine.Address, ct);
            }

            if (upgrade is not null)
            {
                // Talos keeps the release it had beside the new one, and starts the old one
                // again when the new one does not come up. So "it is back" is not yet "it is
                // upgraded": the machine is asked.

                TalosCommandResult asked = await talosctl(TalosCommands.ReadVersion(talosConfig, machine.Address), Quick, ct);
                string? runsNow = asked.Succeeded ? TalosCommands.ParseVersion(asked.Output) : null;

                if (runsNow != upgrade.To)
                {
                    return BareMetalOutcome.Refused(
                        $"{machine.Address} is running again, but on Talos {runsNow ?? "a release it did not name"}, not {upgrade.To}. Talos goes back to the release it had when the new one does not start. Look at the machine's console for why.", cluster.ClusterId);
                }

                if (cluster.InstallImage is not null)
                {
                    // The cluster remembers which image its machines are installed from, for
                    // the machines added later. From now on that is the new release.

                    await records.SetInstallImageAsync(cluster.Id, upgrade.Image, ct);
                }
            }

            // A restart is what gives the kubelet a new certificate. We read it now, so
            // that the advisor stops asking for a restart that has just been done.

            TalosCommandResult read = await talosctl(TalosCommands.ReadKubeletCertificate(talosConfig, machine.Address), Quick, ct);
            DateTime? runsOut = read.Succeeded ? CertificateWatch.CertificateRunsOut(read.Output) : null;

            if (runsOut is not null)
            {
                await records.SetKubeletCertificateAsync(machine.Id, runsOut.Value, now, ct);
            }

            string certificate = runsOut is null ? "" : $" Its kubelet's certificate now runs until {runsOut.Value:yyyy-MM-dd}.";

            return BareMetalOutcome.Done(
                upgrade is null
                    ? $"{machine.Address} was restarted and is running again.{certificate}"
                    : $"{machine.Address} was upgraded from Talos {upgrade.From} to {upgrade.To} and is running again.{certificate}",
                cluster.ClusterId);
        }
        catch (TimeoutException ex)
        {
            // The machine keeps its state as a member: it was told to restart, not
            // taken out, and it is still counted when the control plane is looked at.

            logger.LogWarning(ex, "Taking {Address} of bare-metal cluster {ClusterId} down and back was not seen to finish", machine.Address, cluster.ClusterId);
            return BareMetalOutcome.Refused(ex.Message, cluster.ClusterId);
        }
    }

    /// <summary>
    /// The last thing a command said, as one sentence. talosctl writes a line for every step
    /// of an upgrade; the reason it gave up is the last of them.
    /// </summary>
    private static string LastLine(string said)
    {
        string last = said.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "it gave no reason";
        string brief = last.Length <= 600 ? last : last[..600] + "…";

        return brief.EndsWith('.') ? brief : brief + ".";
    }

    // ──────── Upgrading Kubernetes ────────

    /// <summary>How long talosctl is left to take a whole cluster to a newer Kubernetes: it fetches images onto every machine and then takes them one at a time.</summary>
    private static readonly TimeSpan KubernetesUpgradePatience = TimeSpan.FromMinutes(45);

    /// <summary>
    /// Take the whole cluster to a newer Kubernetes. On Talos this is one order to one
    /// control plane: talosctl fetches the new images onto every machine, then replaces the
    /// API server, the controller manager and the scheduler on one control plane at a time,
    /// then the kubelet on every machine. No machine is restarted, and the work on the
    /// machines is not moved.
    ///
    /// EntKube's part is small: to refuse a step Kubernetes cannot take
    /// (<see cref="KubernetesUpgradeRules"/>), to make sure nothing else is changing the
    /// machines meanwhile, and to write the new release down afterwards, so that machines
    /// added later are configured with it. With <paramref name="onlyLook"/> talosctl checks
    /// that it can take the step and changes nothing; that is asked before an upgrade is
    /// accepted at all.
    ///
    /// When talosctl gives up halfway, the cluster is partly upgraded and keeps working.
    /// Asking again goes on: talosctl looks at what each machine runs and does what is left.
    /// </summary>
    public async Task<BareMetalOutcome> UpgradeKubernetesAsync(
        Guid tenantId, Guid clusterId, string to, bool onlyLook, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null || cluster.Base != BareMetalBase.Talos)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade(cluster.KubernetesVersion, to);

        if (!decision.Allowed)
        {
            return BareMetalOutcome.Refused(decision.Reason, clusterId);
        }

        // Any control plane can be asked; the first by address is as good as another.

        BareMetalMachine? asked = cluster.Machines
            .Where(m => m.Role == BareMetalMachineRole.ControlPlane && m.State == BareMetalMachineState.Member)
            .OrderBy(m => m.Address, StringComparer.Ordinal)
            .FirstOrDefault();

        if (asked is null)
        {
            return BareMetalOutcome.Refused("This cluster has no settled control plane to ask.", clusterId);
        }

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            if (onlyLook)
            {
                TalosCommandResult looked = await talosctl(TalosCommands.UpgradeKubernetes(files.TalosConfig, asked.Address, to, onlyLook: true), Slow, ct);

                return looked.Succeeded
                    ? BareMetalOutcome.Done($"Talos can take this cluster from Kubernetes {cluster.KubernetesVersion} to {to}.", clusterId)
                    : BareMetalOutcome.Refused($"Talos cannot take this cluster from Kubernetes {cluster.KubernetesVersion} to {to}: {LastLine(looked.Said)}", clusterId);
            }

            if (cluster.HasChangeRunning(DateTime.UtcNow) || !await TryClaimChangeAsync(cluster.Id, $"upgrading Kubernetes to {to}", ct))
            {
                return BareMetalOutcome.NotNow(OneAtATime, clusterId);
            }

            try
            {
                TalosCommandResult told = await talosctl(TalosCommands.UpgradeKubernetes(files.TalosConfig, asked.Address, to, onlyLook: false), KubernetesUpgradePatience, ct);

                if (!told.Succeeded)
                {
                    return BareMetalOutcome.Refused(
                        $"Kubernetes was not upgraded on every machine: {LastLine(told.Said)} The cluster keeps working, with some machines on the new release and some on the old. Ask for the upgrade again to go on from there.", clusterId);
                }

                await records.SetKubernetesVersionAsync(cluster.Id, to, ct);

                return BareMetalOutcome.Done($"This cluster runs Kubernetes {to} now. No machine was restarted.", clusterId);
            }
            finally
            {
                await ReleaseChangeAsync(cluster.Id, ct);
            }
        }, ct);
    }

    /// <summary>
    /// Which Talos release each machine of a cluster says it runs, by address. A machine
    /// that does not answer has none. Asked of the machines themselves, all at once; nothing
    /// is changed and nothing is kept.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string?>> TalosVersionsAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null || cluster.Base != BareMetalBase.Talos || cluster.Machines.Count == 0)
        {
            return new Dictionary<string, string?>();
        }

        return await WithConfigurationAsync<IReadOnlyDictionary<string, string?>>(tenantId, clusterId, async files =>
        {
            async Task<(string Address, string? Runs)> AskAsync(BareMetalMachine machine)
            {
                TalosCommandResult asked = await talosctl(TalosCommands.ReadVersion(files.TalosConfig, machine.Address), Quick, ct);
                return (machine.Address, asked.Succeeded ? TalosCommands.ParseVersion(asked.Output) : null);
            }

            (string Address, string? Runs)[] answers = await Task.WhenAll(cluster.Machines.Select(AskAsync));

            return answers.ToDictionary(a => a.Address, a => a.Runs);
        }, ct);
    }

    /// <summary>
    /// Open a machine's node to new work again. The cluster's API can be away for a moment
    /// right after a control plane restarted, so it is asked for up to a minute. Returns a
    /// sentence for the operator when the node is still closed, and nothing when it is open.
    /// </summary>
    private async Task<string> OpenNodeAgainAsync(Guid tenantId, Guid clusterId, string address, CancellationToken ct)
    {
        string? why = null;

        for (int attempt = 0; attempt < Math.Min(pace.Attempts, 12); attempt++)
        {
            why = await reopenNode(tenantId, clusterId, address, ct);

            if (why is null)
            {
                return "";
            }

            await Task.Delay(pace.Interval, ct);
        }

        return $" Its node is still closed to new work ({why}). Open it on the cluster's Nodes tab with Uncordon.";
    }

    /// <summary>
    /// The machine is out; now its node in Kubernetes. If that cannot be removed the machine
    /// is still gone, so this never fails the removal: it returns a sentence to add to the
    /// outcome, or nothing.
    /// </summary>
    private async Task<string> NodeLeftoverAsync(Guid tenantId, Guid clusterId, string address, CancellationToken ct)
    {
        string? why;

        try
        {
            why = await forgetNode(tenantId, clusterId, address, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            why = ex.Message;
        }

        return why is null ? "" : $" Its node is still listed in Kubernetes ({why}); delete it there.";
    }

    // ──────── Taking a whole cluster down ────────

    /// <summary>
    /// The cluster is to be given up. A last snapshot is stored, so the decision can still
    /// be undone by a restore; then every machine is wiped and sent back to waiting, the
    /// workers first so that nothing is running when the control plane goes. The cluster's
    /// record stays in EntKube until an operator unregisters it.
    /// </summary>
    public async Task<BareMetalOutcome> DecommissionAsync(
        Guid tenantId, Guid clusterId, bool withoutSnapshot = false, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            if (!await TryClaimChangeAsync(cluster.Id, "taking the cluster down", ct))
            {
                return BareMetalOutcome.Refused(OneAtATime);
            }

            try
            {
                if (!withoutSnapshot)
                {
                    ControlPlaneView view = await ObserveAsync(cluster, files.TalosConfig, ct);
                    string? noSnapshot = view.Problem ?? await SnapshotAsync(tenantId, cluster, files.TalosConfig, view, "before taking the cluster down", ct);

                    if (noSnapshot is not null)
                    {
                        return BareMetalOutcome.Refused(noSnapshot + WithoutSnapshotHint);
                    }
                }

                // Nothing is asked to leave etcd politely: all of it is going. A machine
                // that does not answer is named, because it still holds the cluster's keys.

                List<string> silent = [];

                foreach (BareMetalMachine machine in cluster.Machines.OrderByDescending(m => m.Role).ThenBy(m => m.Address))
                {
                    TalosCommandResult wiped = await talosctl(TalosCommands.Reset(files.TalosConfig, machine.Address, machine.Address, graceful: false), Quick, ct);

                    if (!wiped.Succeeded)
                    {
                        silent.Add(machine.Address);
                    }

                    await ForgetMachineAsync(machine.Id, ct);
                }

                string unreachable = silent.Count == 0 ? "" : $" Not wiped, because they did not answer: {string.Join(", ", silent)}. They still hold this cluster's keys; reinstall them before using them for anything else.";

                return BareMetalOutcome.Done(
                    $"{cluster.Machines.Count - silent.Count} of {cluster.Machines.Count} machines were wiped and wait for a new configuration.{unreachable} Unregister the cluster to remove it from EntKube; its snapshots stay on their storage.",
                    clusterId);
            }
            finally
            {
                await ReleaseChangeAsync(cluster.Id, ct);
            }
        }, ct);
    }

    // ──────── Snapshots of etcd ────────

    private static readonly string OneAtATime = ControlPlaneRules.MayAdd([], 1, anotherChangeIsRunning: true).Reason;

    private const string WithoutSnapshotHint = " Nothing was changed. You can choose to go on without a snapshot.";

    /// <summary>
    /// Choose the storage link this cluster's snapshots are kept on, or none. The link has
    /// to be one of the tenant's own and usable, or the choice is refused.
    /// </summary>
    public async Task<BareMetalOutcome> SetSnapshotDestinationAsync(Guid tenantId, Guid clusterId, Guid? storageLinkId, CancellationToken ct = default)
    {
        if (storageLinkId is not null)
        {
            string? unusable = await snapshots.WhyUnavailableAsync(tenantId, storageLinkId.Value, ct);

            if (unusable is not null)
            {
                return BareMetalOutcome.Refused(unusable);
            }
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalCluster? cluster = await db.BareMetalClusters.FirstOrDefaultAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        cluster.SnapshotStorageLinkId = storageLinkId;
        await db.SaveChangesAsync(ct);

        return BareMetalOutcome.Done(storageLinkId is null ? "This cluster no longer has a place for snapshots." : "Snapshots of this cluster will be kept on the chosen storage.", clusterId);
    }

    /// <summary>
    /// Choose how often this cluster's etcd is snapshotted and how long the snapshots are
    /// kept. Nothing is taken or removed here: the schedule reads the choice the next time
    /// it runs, within a few minutes. A shorter keeping time removes what is then too old,
    /// and the answer says so, because that cannot be taken back.
    /// </summary>
    public async Task<BareMetalOutcome> SetSnapshotScheduleAsync(Guid tenantId, Guid clusterId, int everyHours, int keepDays, CancellationToken ct = default)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalCluster? cluster = await db.BareMetalClusters.FirstOrDefaultAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        string? wrong = SnapshotPlan.WhatIsWrong(everyHours, keepDays);

        if (wrong is not null)
        {
            return BareMetalOutcome.Refused(wrong, clusterId);
        }

        bool keptShorter = TimeSpan.FromDays(keepDays) < SnapshotPlan.KeepFor(cluster);

        cluster.SnapshotEveryHours = everyHours;
        cluster.SnapshotKeepDays = keepDays;
        await db.SaveChangesAsync(ct);

        return BareMetalOutcome.Done(
            SnapshotPlan.InWords(everyHours, keepDays).Replace("A snapshot is taken", "From now on a snapshot is taken")
            + (keptShorter ? " Snapshots older than that are removed the next time the schedule runs, within a few minutes." : ""),
            clusterId);
    }

    /// <summary>
    /// A snapshot outside any change: asked for by an operator, or taken by the schedule.
    /// It holds the cluster's "changing" mark while it runs, so that no control plane is
    /// added or removed underneath it, and so that two snapshots are never taken at once.
    /// </summary>
    public async Task<BareMetalOutcome> TakeSnapshotAsync(
        Guid tenantId, Guid clusterId, string reason = "asked for by an operator", CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            ControlPlaneView view = await ObserveAsync(cluster, files.TalosConfig, ct);

            if (view.Problem is not null)
            {
                return BareMetalOutcome.Refused(view.Problem);
            }

            if (!await TryClaimChangeAsync(cluster.Id, "taking a snapshot of etcd", ct))
            {
                return BareMetalOutcome.Refused(OneAtATime);
            }

            try
            {
                string? why = await SnapshotAsync(tenantId, cluster, files.TalosConfig, view, reason, ct);

                return why is null
                    ? BareMetalOutcome.Done("A snapshot of etcd was taken and stored.", clusterId)
                    : BareMetalOutcome.Refused(why, clusterId);
            }
            finally
            {
                await ReleaseChangeAsync(cluster.Id, ct);
            }
        }, ct);
    }

    /// <summary>The snapshots EntKube has stored for this cluster, newest first.</summary>
    public async Task<IReadOnlyList<EtcdSnapshot>> ListSnapshotsAsync(Guid tenantId, Guid clusterId, int take = 10, CancellationToken ct = default)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        return await db.EtcdSnapshots
            .AsNoTracking()
            .Where(s => s.BareMetalCluster.ClusterId == clusterId && s.BareMetalCluster.TenantId == tenantId)
            .OrderByDescending(s => s.TakenAt)
            .Take(take)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Take a copy of etcd from a healthy control plane, seal it with the cluster's snapshot
    /// key and store it on the cluster's storage link. Returns null when the copy is safely
    /// stored, and otherwise why it is not, in words for the operator. It never throws for
    /// a snapshot that could not be taken: the caller decides what that means.
    /// </summary>
    private async Task<string?> SnapshotAsync(
        Guid tenantId, BareMetalCluster cluster, string talosConfig, ControlPlaneView view, string reason, CancellationToken ct)
    {
        if (cluster.SnapshotStorageLinkId is null)
        {
            return "This cluster has nowhere to keep snapshots of etcd. Choose a storage link for them first; it must be storage this cluster does not serve itself.";
        }

        EtcdMember? healthy = view.Members.FirstOrDefault(m => m.IsHealthy && !m.IsLearner);

        if (healthy is null)
        {
            return "No control plane is healthy enough to take a snapshot from.";
        }

        string directory = NewWorkDirectory();

        try
        {
            // Ask the machine for the copy. It arrives as a plain file, in a folder only
            // EntKube can read, and exists only until it has been sealed.

            string plainFile = Path.Combine(directory, "etcd.snapshot");
            TalosCommandResult taken = await talosctl(TalosCommands.EtcdSnapshot(talosConfig, healthy.Address, plainFile), Slow, ct);

            if (!taken.Succeeded || !File.Exists(plainFile))
            {
                return $"The snapshot could not be taken from {healthy.Address}: {taken.Said}";
            }

            // Seal it with the cluster's own key, store it outside the cluster, and only
            // then write down that it exists.

            return await keeper.StoreAsync(tenantId, cluster, plainFile, directory, reason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Taking a snapshot of bare-metal cluster {ClusterId} failed", cluster.ClusterId);
            return $"The snapshot could not be stored: {ex.Message}";
        }
        finally
        {
            TryDelete(directory);
        }
    }

    // ──────── Restoring from a snapshot ────────

    /// <summary>
    /// The control plane is lost: too few of its machines are left for etcd to agree on
    /// anything, or none at all. The operator picks a snapshot and a machine, and we rebuild
    /// the control plane on that machine from the snapshot.
    ///
    /// Everything written to the cluster after the snapshot is gone afterwards, so a restore
    /// is refused while etcd still works. And everything that can be checked is checked
    /// before any machine is wiped: once the survivors are wiped there is nothing to go back to.
    /// </summary>
    public async Task<BareMetalOutcome> RestoreAsync(
        Guid tenantId, Guid clusterId, Guid snapshotId, string address, string? fingerprint, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        EtcdSnapshot? snapshot;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            snapshot = await db.EtcdSnapshots.AsNoTracking().FirstOrDefaultAsync(s => s.Id == snapshotId && s.BareMetalClusterId == cluster.Id, ct);
        }

        if (snapshot is null)
        {
            return BareMetalOutcome.Refused("That is not a snapshot of this cluster.");
        }

        address = address.Trim();

        List<BareMetalMachine> controlPlanes = cluster.Machines.Where(m => m.Role == BareMetalMachineRole.ControlPlane).ToList();
        bool ontoOneOfItsOwn = controlPlanes.Any(m => m.Address == address);

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            // Is the control plane really lost? If a majority still answers, etcd works,
            // and the right repair is to remove the dead member and add a new one.

            ControlPlaneView view = await ObserveAsync(cluster, files.TalosConfig, ct);
            List<EtcdMember> voters = view.Members.Where(m => !m.IsLearner).ToList();
            bool etcdWorks = view.Problem is null && voters.Count(m => m.IsHealthy) >= ControlPlaneRules.Majority(voters.Count);

            if (etcdWorks)
            {
                return BareMetalOutcome.Refused(
                    "This cluster's etcd is still working, so there is nothing to restore. A restore would throw away everything written since the snapshot. Remove the control plane that is not answering and add a new one instead.");
            }

            // The machine the control plane is rebuilt on must be waiting for a configuration,
            // unless it is one of the cluster's own, which we wipe ourselves in a moment.

            if (!ontoOneOfItsOwn)
            {
                string? notWaiting = await WhyNotWaitingAsync(address, ct);

                if (notWaiting is not null)
                {
                    return BareMetalOutcome.Refused(notWaiting);
                }
            }

            if (!await TryClaimChangeAsync(cluster.Id, $"restoring from the snapshot of {snapshot.TakenAt:yyyy-MM-dd HH:mm} UTC", ct))
            {
                return BareMetalOutcome.Refused(OneAtATime);
            }

            string directory = NewWorkDirectory();
            Guid? rebuiltMachineId = null;

            try
            {
                // Fetch the snapshot and open it with the cluster's key. A file that is
                // missing, damaged or sealed with another key stops the restore here,
                // while every machine is still as it was.

                string plainFile = Path.Combine(directory, "etcd.snapshot");
                string? unusable = await OpenStoredSnapshotAsync(tenantId, cluster, snapshot, directory, plainFile, ct);

                if (unusable is not null)
                {
                    return BareMetalOutcome.Refused(unusable);
                }

                // From here on machines are changed. Every control plane we know of is
                // wiped: one that survived still remembers the old membership, and a
                // restored etcd must not meet it. A machine that does not answer is noted.

                List<string> silent = [];

                foreach (BareMetalMachine machine in controlPlanes)
                {
                    TalosCommandResult wiped = await talosctl(TalosCommands.Reset(files.TalosConfig, machine.Address, machine.Address, graceful: false), Quick, ct);

                    if (!wiped.Succeeded)
                    {
                        silent.Add(machine.Address);
                    }

                    await ForgetMachineAsync(machine.Id, ct);
                }

                if (ontoOneOfItsOwn)
                {
                    await WaitUntilWaitingAsync(address, ct);
                }

                // Rebuild: the machine gets the control-plane configuration, and etcd is
                // started on it from the snapshot instead of from nothing.

                rebuiltMachineId = await RememberMachineAsync(cluster.Id, address, BareMetalMachineRole.ControlPlane, fingerprint, ct);

                IReadOnlyList<string> itsOwn = await WhatIsThisMachinesAloneAsync(cluster.SharedApiAddress, cluster.Endpoint, address, isControlPlane: true, ct);

                await MustAsync(TalosCommands.ApplyToWaitingMachine(address, files.ControlPlane, fingerprint, itsOwn), Slow, $"configure {address}", ct);

                await RetryAsync(
                    () => talosctl(TalosCommands.BootstrapFromSnapshot(files.TalosConfig, address, plainFile), Slow, ct),
                    $"start etcd on {address} from the snapshot", ct);

                await WaitUntilRunningAsync(files.TalosConfig, address, ct);
                await SetMachineAsync(rebuiltMachineId.Value, BareMetalMachineState.Member, error: null, ct);

                // Say plainly what the cluster is now, and what is left for the operator.

                string lost = controlPlanes.Count == 0 ? "" : $" The former control planes ({string.Join(", ", controlPlanes.Select(m => m.Address))}) are no longer part of it; their nodes are still listed in Kubernetes until they are deleted there.";
                string unreachable = silent.Count == 0 ? "" : $" Not wiped, because they did not answer: {string.Join(", ", silent)}. Do not start them again without reinstalling them.";

                return BareMetalOutcome.Done(
                    $"The control plane was rebuilt on {address} from the snapshot of {snapshot.TakenAt:yyyy-MM-dd HH:mm} UTC. Everything written after that moment is gone.{lost}{unreachable} The cluster now has one control plane; add the others.",
                    clusterId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Restoring bare-metal cluster {ClusterId} failed", clusterId);

                if (rebuiltMachineId is not null)
                {
                    await SetMachineAsync(rebuiltMachineId.Value, BareMetalMachineState.Failed, ex.Message, ct);
                }

                return BareMetalOutcome.Refused($"The restore did not finish: {ex.Message} The snapshot is unchanged and the restore can be started again.", clusterId);
            }
            finally
            {
                TryDelete(directory);
                await ReleaseChangeAsync(cluster.Id, ct);
            }
        }, ct);
    }

    /// <summary>
    /// Fetch a stored snapshot and open it into a plain file. Returns null when the file is
    /// ready, and otherwise why it is not.
    /// </summary>
    private Task<string?> OpenStoredSnapshotAsync(
        Guid tenantId, BareMetalCluster cluster, EtcdSnapshot snapshot, string directory, string plainFile, CancellationToken ct) =>
        keeper.OpenAsync(tenantId, cluster, snapshot, directory, plainFile, ct);

    // ──────── Looking at the control plane ────────

    /// <summary>
    /// What EntKube remembers about a cluster it built: its shape and its machines.
    /// Null for a cluster that was registered from a kubeconfig, or that belongs to another tenant.
    /// </summary>
    public Task<BareMetalCluster?> FindAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
        LoadAsync(tenantId, clusterId, ct);

    /// <summary>What the control plane looks like right now, for the page that shows it.</summary>
    public async Task<ControlPlaneView> ObserveControlPlaneAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return new ControlPlaneView([], "Bare-metal cluster not found.");
        }

        return await WithConfigurationAsync(tenantId, clusterId, files => ObserveAsync(cluster, files.TalosConfig, ct), ct);
    }

    /// <summary>
    /// Ask etcd who holds a seat, then ask each of those machines whether its own etcd is
    /// serving. The first question goes to whichever control plane answers; a member whose
    /// machine stays silent on the second is the one that is dead.
    /// </summary>
    private async Task<ControlPlaneView> ObserveAsync(BareMetalCluster cluster, string talosConfig, CancellationToken ct)
    {
        List<string> controlPlanes = cluster.Machines
            .Where(m => m.Role == BareMetalMachineRole.ControlPlane && m.State == BareMetalMachineState.Member)
            .Select(m => m.Address)
            .ToList();

        foreach (string asked in controlPlanes)
        {
            TalosCommandResult members = await talosctl(TalosCommands.EtcdMembers(talosConfig, asked), Quick, ct);

            if (!members.Succeeded)
            {
                continue;
            }

            IReadOnlyList<TalosEtcdSeat> seats = TalosCommands.ParseEtcdMembers(members.Output);

            if (seats.Count == 0)
            {
                continue;
            }

            // talosctl prints a row for every machine that answers and an error for each
            // that does not, so a failed exit here still carries the rows we need.

            TalosCommandResult status = await talosctl(TalosCommands.EtcdStatus(talosConfig, asked, seats.Select(s => s.Address).ToList()), Quick, ct);

            return new ControlPlaneView(TalosCommands.Observe(seats, TalosCommands.ParseHealthyAddresses(status.Output)), null);
        }

        return new ControlPlaneView([],
            "None of this cluster's control planes answered, so EntKube cannot see its etcd. If the machines are down for good, the cluster has to be restored from a snapshot.");
    }

    // ──────── EntKube's own kubeconfig ────────

    /// <summary>
    /// Read when the kubeconfig EntKube holds for this cluster runs out, and write that day
    /// down on the cluster. No machine is asked: the day is inside the kubeconfig itself.
    ///
    /// Returns that day. Null when there is no day to go by: the cluster is not ours, it has
    /// no kubeconfig yet, or somebody replaced the kubeconfig with one that carries no
    /// certificate. Then nothing is written down either.
    /// </summary>
    public async Task<DateTime?> LookAtKubeconfigAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null || cluster.Base != BareMetalBase.Talos)
        {
            return null;
        }

        DateTime? runsOut = await OurKubeconfigRunsOutAsync(tenantId, cluster, ct);

        if (runsOut is not null)
        {
            await records.SetCertificatesAsync(cluster.Id, runsOut.Value, now, ct);
        }

        return runsOut;
    }

    /// <summary>
    /// Fetch a new kubeconfig for EntKube itself and put it in the vault in place of the old one.
    ///
    /// Talos hands out a kubeconfig with a certificate that lasts a year, and makes a new
    /// certificate every time it is asked. EntKube asked once, the day the cluster was made.
    /// A year later that kubeconfig stops working and EntKube can no longer see or change
    /// anything in the cluster, although the cluster itself runs on. So it is fetched again
    /// long before, by the schedule, or whenever an operator asks.
    ///
    /// Nothing changes on any machine and nothing is restarted. EntKube's way to the machines
    /// themselves does not run out: it is made anew from the cluster's secrets each time.
    ///
    /// The kubeconfig EntKube holds is replaced only by one that runs out later. A control
    /// plane that does not answer, or hands out something else, is named and the next is asked.
    /// </summary>
    public async Task<BareMetalOutcome> RenewKubeconfigAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null || cluster.Base != BareMetalBase.Talos)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        List<string> controlPlanes = cluster.Machines
            .Where(m => m.Role == BareMetalMachineRole.ControlPlane && m.State == BareMetalMachineState.Member)
            .Select(m => m.Address)
            .ToList();

        try
        {
            DateTime? ours = await OurKubeconfigRunsOutAsync(tenantId, cluster, ct);

            return await WithConfigurationAsync(tenantId, clusterId, async files =>
            {
                List<string> notFrom = [];

                foreach (string address in controlPlanes)
                {
                    // Any control plane can make the certificate. A machine that does not
                    // answer is named and passed by.

                    string kubeconfigFile = Path.Combine(files.Directory, "kubeconfig");
                    TalosCommandResult fetched = await talosctl(TalosCommands.FetchKubeconfig(files.TalosConfig, address, kubeconfigFile), Quick, ct);

                    if (!fetched.Succeeded)
                    {
                        notFrom.Add($"{address} ({fetched.Said})");
                        continue;
                    }

                    string kubeconfig = await File.ReadAllTextAsync(kubeconfigFile, ct);
                    DateTime? runsOut = CertificateWatch.KubeconfigRunsOut(kubeconfig);

                    // A working kubeconfig is not given up for one that is no better. A
                    // machine whose clock is wrong makes certificates with the wrong dates.

                    if (runsOut is null)
                    {
                        notFrom.Add($"{address} (what it handed out carries no certificate EntKube can read)");
                        continue;
                    }

                    if (ours is not null && runsOut.Value <= ours.Value)
                    {
                        notFrom.Add($"{address} (what it handed out runs out on {runsOut.Value:yyyy-MM-dd}, no later than the one EntKube holds; check the machine's clock)");
                        continue;
                    }

                    (bool stored, string? storeError, _) = await vault.SetClusterKubeconfigAsync(
                        tenantId, clusterId,
                        new KubeconfigBundle { ConfigYaml = kubeconfig, ApiServerUrl = cluster.Endpoint, ContextName = null, ExpiresAt = runsOut },
                        updatedBy: "bare-metal", ct);

                    if (!stored)
                    {
                        throw new InvalidOperationException(storeError ?? "The kubeconfig could not be stored in the vault.");
                    }

                    await records.SetCertificatesAsync(cluster.Id, runsOut.Value, now, ct);

                    return BareMetalOutcome.Done(
                        $"EntKube fetched a new kubeconfig for itself from {address}. It runs out on {runsOut.Value:yyyy-MM-dd}. A copy you downloaded earlier stops working when its own year is up.",
                        clusterId);
                }

                string asked = notFrom.Count == 0 ? "This cluster has no control plane to ask." : $"Asked: {string.Join("; ", notFrom)}.";

                return BareMetalOutcome.Refused($"EntKube's kubeconfig was not renewed, and the one it holds is kept. {asked}", clusterId);
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Renewing EntKube's kubeconfig for Talos cluster {ClusterId} failed", clusterId);
            return BareMetalOutcome.Refused($"EntKube's kubeconfig was not renewed, and the one it holds is kept: {ex.Message}", clusterId);
        }
    }

    // ──────── The kubelet's own certificate ────────

    /// <summary>
    /// Read off each machine when the certificate its kubelet answers with runs out, and
    /// write that day down on the machine. Nothing is changed on any machine.
    ///
    /// Only the machines that are due for a look are asked: once a day, and every time for a
    /// machine a person has been told to restart. A machine that does not answer, or answers
    /// with something that is no certificate, keeps what was known about it and stays due.
    ///
    /// Returns how many machines' days were written down.
    /// </summary>
    public async Task<int> LookAtKubeletCertificatesAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null || cluster.Base != BareMetalBase.Talos)
        {
            return 0;
        }

        List<BareMetalMachine> due = cluster.Machines
            .Where(m => m.State == BareMetalMachineState.Member && CertificateWatch.KubeletLookIsDue(m, now))
            .ToList();

        if (due.Count == 0)
        {
            return 0;
        }

        return await WithConfigurationAsync(tenantId, clusterId, async files =>
        {
            int seen = 0;

            foreach (BareMetalMachine machine in due)
            {
                TalosCommandResult read = await talosctl(TalosCommands.ReadKubeletCertificate(files.TalosConfig, machine.Address), Quick, ct);
                DateTime? runsOut = read.Succeeded ? CertificateWatch.CertificateRunsOut(read.Output) : null;

                if (runsOut is null)
                {
                    continue;
                }

                await records.SetKubeletCertificateAsync(machine.Id, runsOut.Value, now, ct);
                seen++;
            }

            return seen;
        }, ct);
    }

    /// <summary>When the certificate in the kubeconfig EntKube holds for this cluster runs out, if it carries one.</summary>
    private async Task<DateTime?> OurKubeconfigRunsOutAsync(Guid tenantId, BareMetalCluster cluster, CancellationToken ct)
    {
        Guid? secretId;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            secretId = await db.BareMetalClusters
                .Where(b => b.Id == cluster.Id && b.TenantId == tenantId)
                .Select(b => b.Cluster.KubeconfigSecretId)
                .FirstOrDefaultAsync(ct);
        }

        if (secretId is null)
        {
            return null;
        }

        KubeconfigBundle? ours = await vault.GetKubeconfigBundleByIdAsync(tenantId, secretId.Value, ct);

        return CertificateWatch.KubeconfigRunsOut(ours?.ConfigYaml);
    }

    // ──────── Waiting ────────

    private async Task WaitUntilRunningAsync(string talosConfig, string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            TalosCommandResult answer = await talosctl(TalosCommands.StageOfMachine(talosConfig, address, address), Quick, ct);

            if (answer.Succeeded && TalosCommands.ParseMachineStage(answer.Output) == TalosMachineStage.Running)
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} took its configuration but did not come up. Look at the machine's console for the reason.");
    }

    /// <summary>
    /// Wait for a machine that was told to restart: until it answers with another start than
    /// the one it had, and says that everything on it is running.
    /// </summary>
    private async Task WaitUntilStartedAnewAsync(string talosConfig, string address, string startBefore, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            TalosCommandResult start = await talosctl(TalosCommands.ReadBootId(talosConfig, address), Quick, ct);
            bool startedAnew = start.Succeeded && start.Output.Trim().Length > 0 && start.Output.Trim() != startBefore;

            if (startedAnew)
            {
                TalosCommandResult stage = await talosctl(TalosCommands.StageOfMachine(talosConfig, address, address), Quick, ct);

                if (stage.Succeeded && TalosCommands.ParseMachineStage(stage.Output) == TalosMachineStage.Running)
                {
                    return;
                }
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} was told to restart and has not come back yet. Give it a few minutes and look at the machine list again; if it stays away, look at the machine's console.");
    }

    private async Task WaitUntilSeatAnswersAsync(BareMetalCluster cluster, string talosConfig, string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ControlPlaneView view = await ObserveAsync(cluster, talosConfig, ct);

            if (view.Members.Any(m => m.Address == address && m.IsHealthy && !m.IsLearner))
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} is running again, but its etcd has not answered yet. It keeps trying; check the control plane again before restarting another machine.");
    }

    private async Task WaitUntilWaitingAsync(string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            if (await WhyNotWaitingAsync(address, ct) is null)
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} was wiped but did not come back waiting for a configuration. Restart it from the Talos image and start the restore again.");
    }

    private async Task WaitUntilVotingAsync(BareMetalCluster cluster, string talosConfig, string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ControlPlaneView view = await ObserveAsync(cluster, talosConfig, ct);

            if (view.Members.Any(m => m.Address == address && !m.IsLearner))
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} is up but has not taken its seat in etcd. It keeps trying; look again in a few minutes before changing anything else.");
    }

    private async Task WaitUntilSeatIsGoneAsync(BareMetalCluster cluster, string talosConfig, string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ControlPlaneView view = await ObserveAsync(cluster, talosConfig, ct);

            if (view.Problem is null && view.Members.All(m => m.Address != address))
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} was asked to leave but still holds its seat in etcd. It has not been wiped. Check the control plane again before changing anything else.");
    }

    private async Task RetryAsync(Func<Task<TalosCommandResult>> ask, string what, CancellationToken ct)
    {
        TalosCommandResult last = new TalosCommandResult(1, "", "not attempted");

        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            last = await ask();

            if (last.Succeeded)
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new InvalidOperationException($"Could not {what}: {last.Said}");
    }

    private async Task MustAsync(IReadOnlyList<string> arguments, TimeSpan timeout, string what, CancellationToken ct)
    {
        TalosCommandResult result = await talosctl(arguments, timeout, ct);

        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"Could not {what}: {result.Said}");
        }
    }

    // ──────── A machine that is waiting ────────

    /// <summary>
    /// Is the machine at this address waiting for a configuration? Returns null when it is,
    /// and otherwise the reason to give the operator. A machine that already has a
    /// configuration no longer answers the open question, which is how we tell.
    /// </summary>
    private async Task<string?> WhyNotWaitingAsync(string address, CancellationToken ct)
    {
        TalosCommandResult answer = await talosctl(TalosCommands.StageOfWaitingMachine(address), Quick, ct);

        if (answer.Succeeded && TalosCommands.ParseMachineStage(answer.Output) == TalosMachineStage.WaitingForConfiguration)
        {
            return null;
        }

        return $"The machine at {address} is not waiting for a configuration. Boot it from the Talos image, check that EntKube can reach port 50000 on it, and that it does not already belong to a cluster.";
    }

    /// <summary>
    /// What one machine's configuration has that no other machine's has. Today that is one
    /// thing: a control plane of a cluster with a shared API address is told which of its
    /// network cards to put that address on, and for that we ask the machine which card holds
    /// the address we reach it at. The shared address is then on the same network as the
    /// machine's own, which is the only place the others can take it over.
    /// </summary>
    private async Task<IReadOnlyList<string>> WhatIsThisMachinesAloneAsync(
        bool sharedApiAddress, string endpoint, string address, bool isControlPlane, CancellationToken ct)
    {
        if (!sharedApiAddress || !isControlPlane)
        {
            return [];
        }

        TalosCommandResult answer = await talosctl(TalosCommands.AddressesOfWaitingMachine(address), Quick, ct);
        string? networkCard = answer.Succeeded ? TalosCommands.ParseNetworkCardHolding(answer.Output, address) : null;

        if (networkCard is null)
        {
            throw new InvalidOperationException(
                $"The machine at {address} did not say which of its network cards holds that address, so it cannot be told where to answer on the shared API address {HostOf(endpoint)}. "
                + "This happens when the machine is reached through an address that is not its own, for example behind address translation.");
        }

        return [TalosCommands.SharedApiAddressPatch(HostOf(endpoint)!, networkCard)];
    }

    private static string? HostOf(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? api) ? api.Host : null;

    private static string? WhatIsWrongWith(NewTalosCluster request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "The cluster needs a name.";
        }

        if (!ControlPlaneRules.IsSupportedSize(request.ControlPlanes))
        {
            return "A control plane is one, three or five machines. An even number adds a machine that can fail without adding a failure the cluster can survive.";
        }

        bool endpointIsUsable = Uri.TryCreate(request.Endpoint, UriKind.Absolute, out Uri? endpoint) && endpoint.Scheme == Uri.UriSchemeHttps;

        if (!endpointIsUsable)
        {
            return "The API address must look like https://10.0.0.10:6443. It should be an address that outlives any single machine.";
        }

        if (string.IsNullOrWhiteSpace(request.FirstMachineAddress))
        {
            return "Give the address of the first machine.";
        }

        string? notShareable = request.SharedApiAddress ? BareMetalPlan.WhyNotShareable(request.Endpoint, request.FirstMachineAddress) : null;

        if (notShareable is not null)
        {
            return notShareable;
        }

        // A mirror is "registry=address". A line without the registry would only fail later,
        // inside talosctl, after the cluster had been written down.

        string? badMirror = request.RegistryMirrors.FirstOrDefault(m => m.IndexOf('=') <= 0 || m.IndexOf('=') == m.Length - 1);

        if (badMirror is not null)
        {
            return $"The registry mirror “{badMirror}” must be written as registry=address, for example docker.io=https://cache.example.com/docker.io.";
        }

        return null;
    }

    // ──────── The cluster's configuration, on disk only while it is needed ────────

    private sealed record ConfigurationFiles(string Directory, string ControlPlane, string Worker, string TalosConfig);

    /// <summary>
    /// Produce the cluster's configuration from its secrets, do one piece of work with it,
    /// and remove it again. The rendered configuration holds the cluster's keys, so it is
    /// never stored: it lives in an owner-only folder for the length of the work.
    /// </summary>
    private async Task<T> WithConfigurationAsync<T>(
        Guid tenantId, Guid clusterId, Func<ConfigurationFiles, Task<T>> work, CancellationToken ct, string? workerPatch = null)
    {
        string? secrets = await vault.GetClusterSecretValueAsync(tenantId, clusterId, SecretsBundleName, ct)
            ?? throw new InvalidOperationException("This cluster's Talos secrets are not in the vault, so no configuration can be produced for it.");

        BareMetalCluster cluster;
        string name;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            cluster = await db.BareMetalClusters.Include(b => b.Cluster).FirstAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId, ct);
            name = cluster.Cluster.Name;
        }

        string directory = NewWorkDirectory();

        try
        {
            string secretsFile = Path.Combine(directory, "secrets.yaml");
            await SecretFile.WriteAsync(secretsFile, secrets, ct);

            // The same mirrors for every machine, read from the cluster and not from the request.

            string[] mirrors = (cluster.RegistryMirrors ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            await MustAsync(
                TalosCommands.GenerateConfig(
                    name, cluster.Endpoint, secretsFile, directory, cluster.KubernetesVersion, cluster.InstallDisk, mirrors,
                    cluster.InstallImage, cluster.WorkloadsOnControlPlanes,
                    replicatedVolumes: cluster.Volumes == BareMetalStorage.Replicated,
                    workerPatch: workerPatch),
                Quick, "produce the cluster's configuration", ct);

            ConfigurationFiles files = new ConfigurationFiles(
                directory,
                Path.Combine(directory, "controlplane.yaml"),
                Path.Combine(directory, "worker.yaml"),
                Path.Combine(directory, "talosconfig"));

            return await work(files);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    private static string NewWorkDirectory() =>
        SecretFile.CreateDirectory(Path.Combine(Path.GetTempPath(), $"entkube-talos-{Guid.NewGuid():N}"));

    private void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove the Talos work folder {Directory}", directory);
        }
    }

    // ──────── What EntKube remembers ────────

    // Kept by BareMetalRecords, which the kubeadm side shares. These names stay so that the
    // stories above read as they did.

    private Task<BareMetalCluster?> LoadAsync(Guid tenantId, Guid clusterId, CancellationToken ct) =>
        records.LoadAsync(tenantId, clusterId, ct);

    private Task<bool> TryClaimChangeAsync(Guid bareMetalClusterId, string what, CancellationToken ct) =>
        records.TryClaimChangeAsync(bareMetalClusterId, what, ct);

    private Task ReleaseChangeAsync(Guid bareMetalClusterId, CancellationToken ct) =>
        records.ReleaseChangeAsync(bareMetalClusterId, ct);

    private Task<Guid> RememberMachineAsync(Guid bareMetalClusterId, string address, BareMetalMachineRole role, string? fingerprint, CancellationToken ct) =>
        records.RememberMachineAsync(bareMetalClusterId, address, role, fingerprint, ct);

    private Task SetMachineAsync(Guid machineId, BareMetalMachineState state, string? error, CancellationToken ct) =>
        records.SetMachineAsync(machineId, state, error, ct);

    private Task ForgetMachineAsync(Guid machineId, CancellationToken ct) =>
        records.ForgetMachineAsync(machineId, ct);

    private Task FinishAsync(Guid clusterId, Guid machineId, ClusterProvisioningStatus status, string? error, CancellationToken ct) =>
        records.FinishAsync(clusterId, machineId, status, error, ct);
}

/// <summary>
/// The real <see cref="TalosCommandRunner"/>: starts the <c>talosctl</c> binary that ships in
/// EntKube's image. Arguments are passed as a list, never as one string, so nothing in an
/// address or a name can be read as a second command.
/// </summary>
public static class TalosProcess
{
    /// <summary>The binary to start; <c>ENTKUBE_TALOSCTL</c> names another one, for a development machine.</summary>
    public static string Binary => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOSCTL") is { Length: > 0 } named ? named : "talosctl";

    public static async Task<TalosCommandResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        ProcessStartInfo start = new ProcessStartInfo
        {
            FileName = Binary,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = new Process { StartInfo = start };
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);

        try
        {
            process.Start();
            Task<string> output = process.StandardOutput.ReadToEndAsync(limit.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);

            return new TalosCommandResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // talosctl can wait on a machine that will never answer. We stop it and say
            // so, rather than leave the operator watching a spinner.

            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It ended by itself between the timeout and the kill.
            }

            return new TalosCommandResult(124, "", $"talosctl did not finish within {timeout.TotalSeconds:0} seconds.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new TalosCommandResult(127, "", $"talosctl could not be started: {ex.Message}");
        }
    }
}
