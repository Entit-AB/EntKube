using System.Security.Cryptography;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>What an operator fills in to create a kubeadm cluster from its first machine.</summary>
public sealed record NewKubeadmCluster(
    Guid EnvironmentId,
    string Name,
    string Endpoint,
    string KubernetesVersion,
    int ControlPlanes,
    string FirstMachineAddress,
    string? FirstMachineFingerprint,
    IReadOnlyList<string> RegistryMirrors,
    string SshUser,
    int SshPort,
    string SshPrivateKey,
    bool WorkloadsOnControlPlanes = false,
    string? ServiceAddresses = null,
    BareMetalStorage Volumes = BareMetalStorage.None,
    bool SharedApiAddress = false);

/// <summary>
/// Gives a new cluster its pod network, once its first control plane is up and its kubeconfig
/// is in the vault. Returns null when the network is installed, and otherwise why it is not.
/// A function so that the kubeadm service needs no cluster to be tested.
/// </summary>
public delegate Task<string?> PodNetworkInstaller(Guid tenantId, Guid clusterId, CancellationToken ct);

/// <summary>
/// Builds a Kubernetes cluster out of machines that run a general-purpose Linux the customer
/// keeps, and changes which machines it is made of afterwards.
///
/// The operator gives EntKube a machine's address and an SSH key. EntKube signs in, prepares
/// the machine and runs kubeadm on it. The SSH key, the cluster's certificate authorities and
/// the key its Secrets are encrypted with are kept in the vault, under the cluster.
///
/// The rules are the ones a Talos cluster follows: every change to the control plane goes
/// through <see cref="ControlPlaneRules"/> first, a copy of etcd is stored before the
/// membership changes, and only one such change runs at a time per cluster.
/// </summary>
public class KubeadmClusterService(
    IDbContextFactory<FleetDbContext> dbFactory,
    VaultService vault,
    IMachineShell shell,
    ISnapshotStore snapshots,
    PodNetworkInstaller installPodNetwork,
    NodeEmptier emptyNode,
    NodeReopener reopenNode,
    ILogger<KubeadmClusterService> logger,
    TalosPacing? pacing = null)
{
    /// <summary>The name the SSH key EntKube signs in to the machines with has in the vault.</summary>
    public const string SshKeyName = "kubeadm-ssh-key";

    /// <summary>The name the cluster's certificate authorities have in the vault.</summary>
    public const string IdentityName = "kubeadm-identity";

    /// <summary>The name the key the cluster's Secrets are encrypted with has in the vault.</summary>
    public const string EncryptionKeyName = "kubeadm-encryption-key";

    /// <summary>The name the key that seals the cluster's etcd snapshots has in the vault.</summary>
    public const string SnapshotKeyName = "kubeadm-snapshot-key";

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(60);

    // apt works out a whole upgrade to say what waits. That took a few seconds on the test
    // machines; a machine with slow disks and many packages gets three minutes.
    private static readonly TimeSpan PatchLook = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Slow = TimeSpan.FromMinutes(10);

    // Preparing a machine downloads packages; on a slow line that alone can take a while.
    private static readonly TimeSpan VerySlow = TimeSpan.FromMinutes(20);

    private readonly TalosPacing pace = pacing ?? TalosPacing.Patient;
    private readonly BareMetalRecords records = new BareMetalRecords(dbFactory);
    private readonly EtcdSnapshotKeeper keeper = new EtcdSnapshotKeeper(dbFactory, vault, snapshots, SnapshotKeyName, logger);

    // ──────── Creating a cluster ────────

    /// <summary>
    /// An operator has one Linux machine and wants a cluster. We check what they asked for and
    /// look at the machine, and only then write anything down. Then the machine is prepared,
    /// kubeadm starts the control plane on it, and the result is registered like any other cluster.
    /// </summary>
    public async Task<BareMetalOutcome> CreateAsync(Guid tenantId, NewKubeadmCluster request, CancellationToken ct = default)
    {
        string? flaw = WhatIsWrongWith(request);

        if (flaw is not null)
        {
            return BareMetalOutcome.Refused(flaw);
        }

        // Look at the machine before promising anything. This is also the first time EntKube
        // signs in to it, so a wrong key or a wrong address is found out here.

        SshMachine first = new SshMachine(request.FirstMachineAddress, request.SshPort, request.SshUser, request.SshPrivateKey, request.FirstMachineFingerprint);
        (KubeadmMachineFacts? facts, string? fingerprint, string? unusable) = await LookAtAsync(first, controlPlane: true, ct);

        if (unusable is not null)
        {
            return BareMetalOutcome.Refused(unusable);
        }

        // Now we write down what is about to exist. The cluster is marked as changing from the
        // first moment, so nobody adds a second machine to a control plane that is not up yet.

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
                Base = BareMetalBase.Kubeadm,
                Endpoint = request.Endpoint,
                KubernetesVersion = request.KubernetesVersion,
                IntendedControlPlanes = request.ControlPlanes,
                WorkloadsOnControlPlanes = request.WorkloadsOnControlPlanes,
                ServiceAddresses = string.IsNullOrWhiteSpace(request.ServiceAddresses) ? null : request.ServiceAddresses.Trim(),
                Volumes = request.Volumes,
                SharedApiAddress = request.SharedApiAddress,
                SshUser = request.SshUser,
                SshPort = request.SshPort,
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
                        Fingerprint = fingerprint,
                        NodeName = facts!.Hostname,
                    },
                ],
            });

            await db.SaveChangesAsync(ct);
        }

        try
        {
            // The SSH key and the key the cluster's Secrets will be encrypted with go into the
            // vault before the machine is touched. Whatever happens next, they are not lost.

            string encryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await vault.SetClusterSecretAsync(tenantId, clusterId, SshKeyName, request.SshPrivateKey, ct);
            await vault.SetClusterSecretAsync(tenantId, clusterId, EncryptionKeyName, encryptionKey, ct);

            // From here on the machine must show the host key it showed when we looked at it.

            SshMachine machine = first with { Fingerprint = fingerprint };
            KubeadmShape shape = ShapeOf(request.Name, request.Endpoint, request.KubernetesVersion, request.WorkloadsOnControlPlanes, request.SharedApiAddress);

            await MustAsync(machine, KubeadmScripts.Prepare(request.KubernetesVersion, request.RegistryMirrors), VerySlow, "be prepared for Kubernetes", ct);
            await MustAsync(machine, KubeadmScripts.Init(shape, machine.Address, encryptionKey), Slow, "start the control plane", ct);

            // The cluster exists. Its certificate authorities go into the vault at once: they
            // are what lets the control plane be rebuilt as this cluster and not a new one.

            ShellAnswer identity = await MustAsync(machine, KubeadmScripts.ReadIdentity(), Quick, "hand over the cluster's certificate authorities", ct);
            await vault.SetClusterSecretAsync(tenantId, clusterId, IdentityName, identity.Output.Trim(), ct);

            await StoreKubeconfigAsync(tenantId, clusterId, machine, request.Endpoint, ct);

            await records.FinishAsync(clusterId, machineId, ClusterProvisioningStatus.Provisioned, error: null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Something on the way did not work. We keep the records, marked as failed and with
            // the reason, and take the "changing" mark off so the cluster is not locked for good.

            logger.LogError(ex, "Creating kubeadm cluster {ClusterId} failed", clusterId);
            await records.FinishAsync(clusterId, machineId, ClusterProvisioningStatus.Failed, ex.Message, ct);
            return BareMetalOutcome.Refused(ex.Message, clusterId);
        }

        // A kubeadm cluster comes without a pod network, and its nodes are not ready until it
        // has one. The cluster is up either way, so a network that could not be installed does
        // not undo the creation: the operator is told, and can install it from the catalog.

        string network = await PodNetworkAsync(tenantId, clusterId, ct);

        return BareMetalOutcome.Done($"Cluster {request.Name} is up on {request.FirstMachineAddress}.{network}", clusterId);
    }

    private async Task<string> PodNetworkAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        string? why;

        try
        {
            why = await installPodNetwork(tenantId, clusterId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Installing the pod network on kubeadm cluster {ClusterId} failed", clusterId);
            why = ex.Message;
        }

        return why is null ? "" : $" Its pod network could not be installed ({why}); the nodes stay not ready until Cilium is installed from the catalog.";
    }

    // ──────── Adding a machine ────────

    /// <summary>
    /// An operator has another Linux machine and wants it in the cluster, as a control plane
    /// or as a worker. A worker simply joins. A control plane takes a seat in etcd, so the
    /// rules are asked first and the cluster is marked as changing while it joins.
    /// </summary>
    public async Task<BareMetalOutcome> AddMachineAsync(
        Guid tenantId, Guid clusterId, string address, BareMetalMachineRole role, string? fingerprint,
        bool withoutSnapshot = false, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return BareMetalOutcome.Refused(NotFound);
        }

        BareMetalCluster cluster = access.Cluster;
        address = address.Trim();

        if (!KubeadmScripts.IsAddress(address))
        {
            return BareMetalOutcome.Refused(AddressMustBeAnAddress);
        }

        if (cluster.Machines.Any(m => m.Address == address))
        {
            return BareMetalOutcome.Refused($"{address} is already part of this cluster.");
        }

        // The shared API address belongs to whichever control plane holds it at the moment.
        // Signing in there would reach one of the cluster's own machines, not a new one.

        if (access.Shape.SharedAddress == address)
        {
            return BareMetalOutcome.Refused($"{address} is the address the control planes share for the cluster's API. A machine needs an address of its own.");
        }

        bool isControlPlane = role == BareMetalMachineRole.ControlPlane;

        SshMachine newcomer = access.To(address, fingerprint);
        (KubeadmMachineFacts? facts, string? shown, string? unusable) = await LookAtAsync(newcomer, isControlPlane, ct);

        if (unusable is not null)
        {
            return BareMetalOutcome.Refused(unusable);
        }

        newcomer = newcomer with { Fingerprint = shown };

        if (isControlPlane)
        {
            // Look at etcd as it is now and ask the rules. Only if they agree do we take the
            // "changing" mark, and taking it can still fail if somebody else got there first.

            ControlPlaneView view = await ObserveAsync(access, ct);

            if (view.Problem is not null)
            {
                return BareMetalOutcome.Refused(view.Problem);
            }

            ControlPlaneDecision decision = ControlPlaneRules.MayAdd(view.Members, cluster.IntendedControlPlanes, cluster.HasChangeRunning(DateTime.UtcNow));

            if (!decision.Allowed)
            {
                return BareMetalOutcome.Refused(decision.Reason);
            }

            if (!await records.TryClaimChangeAsync(cluster.Id, $"adding control plane {address}", ct))
            {
                return BareMetalOutcome.Refused(OneAtATime);
            }

            // The last rule: a copy of etcd is stored outside the cluster before its membership
            // changes, unless the operator has said in so many words to go on without one.

            string? noSnapshot = withoutSnapshot ? null : await SnapshotAsync(tenantId, access, view, $"before adding control plane {address}", ct);

            if (noSnapshot is not null)
            {
                await records.ReleaseChangeAsync(cluster.Id, ct);
                return BareMetalOutcome.Refused(noSnapshot + WithoutSnapshotHint);
            }
        }

        Guid machineId = await records.RememberMachineAsync(cluster.Id, address, role, shown, ct);
        await records.PinMachineAsync(machineId, shown ?? "", facts!.Hostname, ct);

        try
        {
            await MustAsync(newcomer, KubeadmScripts.Prepare(cluster.KubernetesVersion, MirrorsOf(cluster)), VerySlow, "be prepared for Kubernetes", ct);

            // A control plane that is up makes the token, and for a new control plane the key
            // to the shared certificates. Both are made for this one machine and expire.

            KubeadmJoinMaterial material = await JoinMaterialAsync(access, isControlPlane, ct);

            await MustAsync(newcomer, KubeadmScripts.Join(access.Shape, address, material, isControlPlane ? access.EncryptionKey : null), Slow, "join the cluster", ct);

            if (isControlPlane)
            {
                // Joined is not the same as voting. A new control plane first copies etcd's
                // data as a learner; the change is over when it votes.

                await WaitUntilVotingAsync(access, address, ct);
            }

            await records.SetMachineAsync(machineId, BareMetalMachineState.Member, error: null, ct);
            return BareMetalOutcome.Done($"{address} joined as a {(isControlPlane ? "control plane" : "worker")}.", clusterId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Adding {Address} to kubeadm cluster {ClusterId} failed", address, clusterId);
            await records.SetMachineAsync(machineId, BareMetalMachineState.Failed, ex.Message, ct);
            return BareMetalOutcome.Refused(ex.Message, clusterId);
        }
        finally
        {
            if (isControlPlane)
            {
                await records.ReleaseChangeAsync(cluster.Id, ct);
            }
        }
    }

    /// <summary>Ask the control planes, one after the other, until one makes what a joiner needs.</summary>
    private async Task<KubeadmJoinMaterial> JoinMaterialAsync(Access access, bool forControlPlane, CancellationToken ct)
    {
        string last = "this cluster has no control plane that is up";

        foreach (SshMachine controlPlane in access.ControlPlanes())
        {
            ShellAnswer answer = await shell.RunAsync(controlPlane, KubeadmScripts.JoinMaterial(forControlPlane), Quick, ct);
            KubeadmJoinMaterial? material = answer.Succeeded ? KubeadmScripts.ReadJoinMaterial(answer.Output) : null;

            if (material is not null && (material.CertificateKey is not null || !forControlPlane))
            {
                return material;
            }

            last = Brief(answer.Said);
        }

        throw new InvalidOperationException($"No control plane could make a join token: {last}");
    }

    // ──────── Removing a machine ────────

    /// <summary>
    /// An operator wants a machine out of the cluster. A worker is drained, wiped and
    /// forgotten. A control plane holds a seat in etcd, so the rules are asked first; its seat
    /// is taken away through another control plane, and only when etcd no longer lists it is
    /// the machine wiped.
    /// </summary>
    public async Task<BareMetalOutcome> RemoveMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, bool withoutSnapshot = false, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);
        BareMetalMachine? machine = access?.Cluster.Machines.FirstOrDefault(m => m.Id == machineId);

        if (access is null || machine is null)
        {
            return BareMetalOutcome.Refused("Machine not found in this cluster.");
        }

        BareMetalCluster cluster = access.Cluster;

        if (machine.Role == BareMetalMachineRole.Worker)
        {
            // Move its workloads elsewhere, take the cluster off it, and take it off the list
            // of nodes. A worker that no longer answers cannot be wiped, and the operator is told.

            await OnAControlPlaneAsync(access, except: null, NodeScript(machine, KubeadmScripts.Drain), Slow, ct);
            ShellAnswer reset = await shell.RunAsync(access.To(machine), KubeadmScripts.Reset(access.Shape), Slow, ct);
            string leftover = await NodeLeftoverAsync(access, machine, except: null, ct);
            await records.ForgetMachineAsync(machine.Id, ct);

            return reset.Succeeded
                ? BareMetalOutcome.Done($"{machine.Address} was drained and wiped.{leftover}", clusterId)
                : BareMetalOutcome.Done($"{machine.Address} did not answer, so it was not wiped. It is no longer listed here.{leftover}", clusterId);
        }

        // Every machine finds the cluster through its API address. If that address is this
        // machine's own, taking the machine away takes the cluster's front door with it.

        if (HostOf(cluster.Endpoint) == machine.Address && cluster.Machines.Count > 1)
        {
            return BareMetalOutcome.Refused(
                $"The cluster's API address {cluster.Endpoint} is this machine's own address. Every other machine reaches the cluster through it, so this control plane cannot be removed. A cluster that should survive losing any control plane needs an API address that is not one machine's: a shared address or a load balancer.");
        }

        ControlPlaneView view = await ObserveAsync(access, ct);

        if (view.Problem is not null)
        {
            return BareMetalOutcome.Refused(view.Problem);
        }

        EtcdMember? seat = view.Members.FirstOrDefault(m => m.Address == machine.Address);

        if (seat is null)
        {
            // The machine holds no seat: it never finished joining, or its seat is already
            // gone. There is nothing in etcd to protect, so it is wiped and forgotten.

            await shell.RunAsync(access.To(machine), KubeadmScripts.Reset(access.Shape), Slow, ct);
            await records.ForgetMachineAsync(machine.Id, ct);
            return BareMetalOutcome.Done($"{machine.Address} held no seat in etcd and is no longer listed.", clusterId);
        }

        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(view.Members, seat.Id, cluster.HasChangeRunning(DateTime.UtcNow));

        if (!decision.Allowed)
        {
            return BareMetalOutcome.Refused(decision.Reason);
        }

        if (!await records.TryClaimChangeAsync(cluster.Id, $"removing control plane {machine.Address}", ct))
        {
            return BareMetalOutcome.Refused(OneAtATime);
        }

        // As when adding: a copy of etcd is stored first, or the change does not begin.

        string? noSnapshot = withoutSnapshot ? null : await SnapshotAsync(tenantId, access, view, $"before removing control plane {machine.Address}", ct);

        if (noSnapshot is not null)
        {
            await records.ReleaseChangeAsync(cluster.Id, ct);
            return BareMetalOutcome.Refused(noSnapshot + WithoutSnapshotHint);
        }

        try
        {
            if (seat.IsHealthy)
            {
                await OnAControlPlaneAsync(access, except: machine.Address, NodeScript(machine, KubeadmScripts.Drain), Slow, ct);
            }

            // The seat is taken away by another control plane, whether this machine is well or
            // gone. A machine is never left to give up its own seat while it is shutting down.

            ShellAnswer? removed = await OnAControlPlaneAsync(access, except: machine.Address, KubeadmScripts.EtcdRemoveMember(seat.Id), Quick, ct);

            if (removed is null || !removed.Succeeded)
            {
                throw new InvalidOperationException($"Could not remove {machine.Address} from etcd: {Brief(removed?.Said ?? "no other control plane answered")}");
            }

            // The change is over when etcd no longer lists the seat. Until then the machine
            // stays in our list and keeps its disks.

            await WaitUntilSeatIsGoneAsync(access, machine.Address, ct);

            string notWiped = "";

            if (seat.IsHealthy)
            {
                ShellAnswer wiped = await shell.RunAsync(access.To(machine), KubeadmScripts.Reset(access.Shape), Slow, ct);
                notWiped = wiped.Succeeded ? "" : $" It could not be wiped: {Brief(wiped.Said)}";
            }

            string leftover = await NodeLeftoverAsync(access, machine, except: machine.Address, ct);
            await records.ForgetMachineAsync(machine.Id, ct);

            return BareMetalOutcome.Done((decision.Caution ?? $"{machine.Address} is no longer a control plane of this cluster.") + notWiped + leftover, clusterId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Removing {Address} from kubeadm cluster {ClusterId} failed", machine.Address, clusterId);
            await records.SetMachineAsync(machine.Id, BareMetalMachineState.Failed, ex.Message, ct);
            return BareMetalOutcome.Refused(ex.Message, clusterId);
        }
        finally
        {
            await records.ReleaseChangeAsync(cluster.Id, ct);
        }
    }

    /// <summary>
    /// The machine is out; now its node in Kubernetes. If that cannot be removed the machine
    /// is still gone, so this never fails the removal: it returns a sentence to add, or nothing.
    /// </summary>
    private async Task<string> NodeLeftoverAsync(Access access, BareMetalMachine machine, string? except, CancellationToken ct)
    {
        ShellAnswer? deleted = await OnAControlPlaneAsync(access, except, NodeScript(machine, KubeadmScripts.DeleteNode), Quick, ct);

        return deleted is { Succeeded: true }
            ? ""
            : $" Its node is still listed in Kubernetes ({Brief(deleted?.Said ?? "no control plane answered")}); delete it there.";
    }

    /// <summary>A script about a machine's node, or one that does nothing when EntKube never learnt the node's name.</summary>
    private static string NodeScript(BareMetalMachine machine, Func<string, string> script) =>
        machine.NodeName is { Length: > 0 } name ? script(name) : "true";

    /// <summary>
    /// Run a script on the first control plane that takes it, leaving out the one machine the
    /// script is about. Returns the last answer, or null when there was nobody to ask.
    /// </summary>
    private async Task<ShellAnswer?> OnAControlPlaneAsync(Access access, string? except, string script, TimeSpan timeout, CancellationToken ct)
    {
        ShellAnswer? last = null;

        foreach (SshMachine controlPlane in access.ControlPlanes().Where(m => m.Address != except))
        {
            last = await shell.RunAsync(controlPlane, script, timeout, ct);

            if (last.Succeeded)
            {
                return last;
            }
        }

        return last;
    }

    // ──────── Restarting a machine ────────

    /// <summary>
    /// An operator wants a machine restarted: a new kernel is waiting, or the machine is
    /// misbehaving. The machine keeps its disks, its packages and its place in the cluster.
    ///
    /// This follows the steps a Talos machine's restart follows, because what can go wrong is
    /// the same. A control plane is restarted only when the others can agree without it.
    /// Nothing else changes the cluster's machines meanwhile. What runs on the machine is
    /// moved to other machines first, unless the operator says not to; when something may
    /// not be moved, the machine is not restarted and the operator reads why. And EntKube
    /// stays until it has seen the machine back.
    ///
    /// A restart of all machines (<see cref="RollingRestart"/>) comes here once for each
    /// machine in its line, and says so with <paramref name="onlyInItsTurn"/>.
    /// </summary>
    public async Task<BareMetalOutcome> RestartMachineAsync(
        Guid tenantId, Guid clusterId, Guid machineId, bool withoutMovingWork = false, bool onlyInItsTurn = false,
        CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);
        BareMetalMachine? machine = access?.Cluster.Machines.FirstOrDefault(m => m.Id == machineId);

        if (access is null || machine is null)
        {
            return BareMetalOutcome.Refused("Machine not found in this cluster.");
        }

        if (machine.State != BareMetalMachineState.Member)
        {
            // A machine that is still joining, or on its way out, is in the middle of
            // something else. Restarting it now would break that off halfway.

            return BareMetalOutcome.Refused($"{machine.Address} is not a settled member of this cluster, so it is not restarted from here. Let what is happening to it finish, or remove it and add it again.");
        }

        BareMetalCluster cluster = access.Cluster;
        bool holdsASeat = machine.Role == BareMetalMachineRole.ControlPlane;

        if (holdsASeat)
        {
            // A control plane is one of the machines etcd needs in order to agree. The rules
            // look at who is answering right now and decide whether this one can be spared.

            ControlPlaneView view = await ObserveAsync(access, ct);
            EtcdMember? seat = view.Members.FirstOrDefault(m => m.Address == machine.Address);

            if (seat is not null)
            {
                ControlPlaneDecision decision = ControlPlaneRules.MayRestart(view.Members, seat.Id, cluster.HasChangeRunning(DateTime.UtcNow));

                if (!decision.Allowed)
                {
                    // "Somebody else is busy with this cluster" is no verdict on the restart
                    // itself, and is said in a way a restart of all machines can tell apart:
                    // it waits for the other change instead of giving up.

                    return cluster.HasChangeRunning(DateTime.UtcNow)
                        ? BareMetalOutcome.NotNow(decision.Reason, clusterId)
                        : BareMetalOutcome.Refused(decision.Reason);
                }
            }

            // When no control plane answered at all, or this one holds no seat, there is no
            // agreement left to protect, and a restart may be the repair. We go on.
        }

        // One thing at a time happens to a cluster's machines, workers included: a restart
        // in the middle of an add or a restore is how a change goes wrong.

        if (!await records.TryClaimChangeAsync(cluster.Id, $"restarting {machine.Address}", ct))
        {
            return BareMetalOutcome.NotNow(OneAtATime, clusterId);
        }

        try
        {
            // A restart of all machines works through a line, and more than one copy of
            // EntKube may be working through it. Now that the cluster is ours, we look once
            // more: if another copy has restarted this machine since, it is not restarted
            // a second time.

            if (onlyInItsTurn && !await records.IsQueuedForRestartAsync(machine.Id, ct))
            {
                return BareMetalOutcome.NotNow($"{machine.Address} is no longer waiting for a restart.", clusterId);
            }

            // Before the order is given we note which start this is. That is how we later
            // tell "it is back" from "it has not gone down yet": a machine told to restart
            // keeps answering for some seconds while it winds down.

            ShellAnswer asked = await shell.RunAsync(access.To(machine), KubeadmScripts.LookAtStart(machine.Address, holdsASeat), Quick, ct);
            string? startBefore = asked.Succeeded ? KubeadmScripts.ReadStart(asked.Output).Id : null;

            if (startBefore is null)
            {
                return BareMetalOutcome.Refused(
                    $"{machine.Address} does not answer, so it cannot be asked to restart. Restart it by its power switch or from its management console; it rejoins the cluster by itself.", clusterId);
            }

            // Now the work on the machine. With only one machine there is nowhere to move
            // it to, so nothing is asked of Kubernetes then.

            bool hasSomewhereToGo = cluster.Machines.Count(m => m.State == BareMetalMachineState.Member) > 1;
            bool openItAfterwards = false;
            string moved = "";

            if (!withoutMovingWork && hasSomewhereToGo)
            {
                NodeEmptied emptied = await emptyNode(tenantId, clusterId, machine.Address, ct);

                if (emptied.Problem is not null)
                {
                    // Something on the machine could not be moved: it may not be interrupted,
                    // or nothing else has room for it. The machine stays up. The node was
                    // closed on the way, so we open it again, unless it was somebody else
                    // who had closed it.

                    string stillClosed = emptied.WasAlreadyClosed ? "" : await OpenNodeAgainAsync(tenantId, clusterId, machine.Address, ct);

                    return BareMetalOutcome.Refused(
                        $"What runs on {machine.Address} could not be moved to other machines, so it was not restarted: {emptied.Problem.TrimEnd('.')}.{stillClosed}{NodeEmptied.RestartAnywayHint}", clusterId);
                }

                openItAfterwards = !emptied.WasAlreadyClosed;

                moved = emptied.WasAlreadyClosed
                    ? " What ran on it was moved to other machines first. Its node was closed to new work before the restart and was left closed."
                    : " What ran on it was moved to other machines first.";
            }

            BareMetalOutcome outcome = await RestartAndStayAsync(access, machine, startBefore, ct);

            if (outcome.Succeeded)
            {
                // If the machine stood in line for a restart of all machines, it has had its
                // turn, whoever gave it. This is written down while the cluster is still
                // ours, so that nobody can take the same machine in between.

                await records.UnqueueRestartAsync(machine.Id, ct);
            }

            // However the restart went, a node we closed is opened again: a machine that
            // comes back later, by itself or by hand, should take work without anybody
            // having to remember that it was closed.

            string leftClosed = openItAfterwards ? await OpenNodeAgainAsync(tenantId, clusterId, machine.Address, ct) : "";

            return outcome with { Message = outcome.Message + (outcome.Succeeded ? moved : "") + leftClosed };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Restarting {Address} of kubeadm cluster {ClusterId} failed", machine.Address, clusterId);
            return BareMetalOutcome.Refused($"The restart of {machine.Address} did not finish: {ex.Message}", clusterId);
        }
        finally
        {
            await records.ReleaseChangeAsync(cluster.Id, ct);
        }
    }

    /// <summary>
    /// Give the order, and stay until the machine has been seen back: started anew and up,
    /// for a control plane with its etcd answering, and with its node ready in Kubernetes.
    /// </summary>
    private async Task<BareMetalOutcome> RestartAndStayAsync(Access access, BareMetalMachine machine, string startBefore, CancellationToken ct)
    {
        Guid clusterId = access.Cluster.ClusterId;
        ShellAnswer told = await shell.RunAsync(access.To(machine), KubeadmScripts.Restart(), Quick, ct);

        if (!told.Succeeded || !KubeadmScripts.TookTheOrder(told.Output))
        {
            return BareMetalOutcome.Refused($"{machine.Address} did not take the order to restart: {Brief(told.Said)}", clusterId);
        }

        try
        {
            await WaitUntilStartedAnewAsync(access, machine, startBefore, ct);

            if (machine.Role == BareMetalMachineRole.ControlPlane)
            {
                // The machine is up, but a control plane is not back until its etcd serves
                // again. Coming back sooner would invite the next restart too early.

                await WaitUntilSeatAnswersAsync(access, machine.Address, ct);
            }

            await WaitUntilNodeIsReadyAsync(access, machine, ct);

            return BareMetalOutcome.Done($"{machine.Address} was restarted and is running again.", clusterId);
        }
        catch (TimeoutException ex)
        {
            // The machine keeps its state as a member: it was told to restart, not taken
            // out, and it is still counted when the control plane is looked at.

            logger.LogWarning(ex, "Restarting {Address} of kubeadm cluster {ClusterId} was not seen to finish", machine.Address, clusterId);
            return BareMetalOutcome.Refused(ex.Message, clusterId);
        }
    }

    /// <summary>
    /// Wait for a machine that was told to restart: until it answers with another start than
    /// the one it had, with its kubelet running and, for a control plane, its own API server
    /// answering.
    /// </summary>
    private async Task WaitUntilStartedAnewAsync(Access access, BareMetalMachine machine, string startBefore, CancellationToken ct)
    {
        bool controlPlane = machine.Role == BareMetalMachineRole.ControlPlane;

        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ShellAnswer answer = await shell.RunAsync(access.To(machine), KubeadmScripts.LookAtStart(machine.Address, controlPlane), Quick, ct);

            if (answer.Succeeded)
            {
                KubeadmStart start = KubeadmScripts.ReadStart(answer.Output);

                if (start.Id != startBefore && start.IsUp(controlPlane))
                {
                    return;
                }
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{machine.Address} was told to restart and has not come back yet. Give it a few minutes and look at the machine list again; if it stays away, look at the machine's console.");
    }

    private async Task WaitUntilSeatAnswersAsync(Access access, string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ControlPlaneView view = await ObserveAsync(access, ct);

            if (view.Members.Any(m => m.Address == address && m.IsHealthy && !m.IsLearner))
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} is running again, but its etcd has not answered yet. It keeps trying; check the control plane again before restarting another machine.");
    }

    /// <summary>
    /// A machine is up some time before its node is: the kubelet has to report in and the
    /// pod network has to start on it. Kubernetes is asked through a control plane. A machine
    /// whose node name EntKube never learnt is taken at its own word.
    /// </summary>
    private async Task WaitUntilNodeIsReadyAsync(Access access, BareMetalMachine machine, CancellationToken ct)
    {
        if (machine.NodeName is not { Length: > 0 } name)
        {
            return;
        }

        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ShellAnswer? answer = await OnAControlPlaneAsync(access, except: null, KubeadmScripts.NodeIsReady(name), Quick, ct);

            if (answer is { Succeeded: true } && KubeadmScripts.ReadNodeIsReady(answer.Output))
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{machine.Address} has started again, but Kubernetes does not call its node ready yet. Look at the node on the cluster's Nodes tab before restarting another machine.");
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

    // ──────── Upgrading Kubernetes ────────

    /// <summary>
    /// Take the next machine of the cluster to a newer Kubernetes, and say whether that was
    /// the last. An upgrade of the whole cluster is this, called again and again
    /// (<see cref="KubernetesUpgrade"/> does the calling, in the background).
    ///
    /// The order is the one kubeadm asks for: control planes first, then workers, each by
    /// address. A kubelet may be older than the API server it talks to but never newer, so
    /// the machines that run the cluster go first. No machine is skipped: when the next one
    /// does not answer, nothing after it is touched.
    ///
    /// Which machine is next is not written down anywhere. Each machine is asked which
    /// kubelet it has, and the first that is behind is taken. So a run that was broken off,
    /// by a failure or by EntKube stopping, goes on where it was when it is asked for again.
    ///
    /// One machine's turn has two halves. First the new kubeadm, which on a control plane
    /// replaces the API server, the controller manager, the scheduler and etcd on that
    /// machine. Then, with the work moved to other machines, the new kubelet. The machine
    /// itself is not restarted.
    /// </summary>
    public async Task<KubernetesStep> UpgradeKubernetesOnNextMachineAsync(
        Guid tenantId, Guid clusterId, string to, bool withoutMovingWork, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return KubernetesStep.NotDone(BareMetalOutcome.Refused("Bare-metal cluster not found."));
        }

        BareMetalCluster cluster = access.Cluster;

        // One thing at a time happens to a cluster's machines. Whoever else is at work is
        // waited for; that is not a verdict on the upgrade.

        if (!await records.TryClaimChangeAsync(cluster.Id, $"upgrading Kubernetes to {to}", ct))
        {
            return KubernetesStep.NotDone(BareMetalOutcome.NotNow(OneAtATime, clusterId));
        }

        try
        {
            List<BareMetalMachine> inOrder = cluster.Machines
                .Where(m => m.State == BareMetalMachineState.Member)
                .OrderBy(m => m.Role == BareMetalMachineRole.ControlPlane ? 0 : 1)
                .ThenBy(m => m.Address, StringComparer.Ordinal)
                .ToList();

            foreach (BareMetalMachine machine in inOrder)
            {
                ShellAnswer asked = await shell.RunAsync(access.To(machine), KubeadmScripts.KubeletRuns(), Quick, ct);
                string? runs = asked.Succeeded ? KubeadmScripts.ReadKubeletRuns(asked.Output) : null;

                if (runs is null)
                {
                    return KubernetesStep.NotDone(BareMetalOutcome.Refused(
                        $"{machine.Address} does not answer, or does not say which Kubernetes it runs, so the upgrade does not go past it: {Brief(asked.Said)} Bring the machine back, or remove it from the cluster, and ask for the upgrade again; it goes on from here.", clusterId));
                }

                if (runs == to)
                {
                    continue;
                }

                KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade(runs, to);

                if (!decision.Allowed)
                {
                    return KubernetesStep.NotDone(BareMetalOutcome.Refused(
                        $"{machine.Address} runs Kubernetes {runs} and was not upgraded. {decision.Reason.Replace("This cluster runs", "It runs").Replace("which this cluster runs", "which this machine runs")}", clusterId));
                }

                return KubernetesStep.NotDone(await UpgradeKubernetesOnAsync(tenantId, access, machine, to, withoutMovingWork, ct));
            }

            // Nobody is behind any more. Only now does the cluster count as running the new
            // release: a machine added from here on is prepared with it.

            await records.SetKubernetesVersionAsync(cluster.Id, to, ct);

            return new KubernetesStep(BareMetalOutcome.Done($"Every machine runs Kubernetes {to}.", clusterId), Finished: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Upgrading Kubernetes on kubeadm cluster {ClusterId} failed", clusterId);
            return KubernetesStep.NotDone(BareMetalOutcome.Refused($"The upgrade did not finish: {ex.Message}", clusterId));
        }
        finally
        {
            await records.ReleaseChangeAsync(cluster.Id, ct);
        }
    }

    /// <summary>One machine's turn: kubeadm, the work moved, the kubelet, and the node seen back on the new release.</summary>
    private async Task<BareMetalOutcome> UpgradeKubernetesOnAsync(
        Guid tenantId, Access access, BareMetalMachine machine, string to, bool withoutMovingWork, CancellationToken ct)
    {
        BareMetalCluster cluster = access.Cluster;
        Guid clusterId = cluster.ClusterId;
        bool holdsASeat = machine.Role == BareMetalMachineRole.ControlPlane;

        if (holdsASeat)
        {
            // kubeadm stops this machine's etcd and API server and starts the new ones. For
            // that moment the others have to agree without it, exactly as during a restart.

            ControlPlaneView view = await ObserveAsync(access, ct);
            EtcdMember? seat = view.Members.FirstOrDefault(m => m.Address == machine.Address);

            if (seat is not null)
            {
                ControlPlaneDecision decision = ControlPlaneRules.MayRestart(view.Members, seat.Id, anotherChangeIsRunning: false);

                if (!decision.Allowed)
                {
                    return BareMetalOutcome.Refused($"Kubernetes on {machine.Address} was not upgraded. {decision.Reason}", clusterId);
                }
            }
        }

        // The first half. It can take minutes: the new images are fetched first.

        ShellAnswer kubeadm = await shell.RunAsync(access.To(machine), KubeadmScripts.UpgradeKubeadm(to, holdsASeat), VerySlow, ct);

        if (!kubeadm.Succeeded || KubeadmScripts.ReadUpgraded(kubeadm.Output) is null)
        {
            return BareMetalOutcome.Refused(
                $"Kubernetes on {machine.Address} was not upgraded: {Brief(kubeadm.Said)} The whole of what kubeadm said is on the machine in /var/log/entkube-kubeadm-upgrade.log. Asking for the upgrade again tries this machine again.", clusterId);
        }

        try
        {
            if (holdsASeat)
            {
                // Its etcd was replaced a moment ago. The work is not moved, and the next
                // machine is not looked at, before it serves again.

                await WaitUntilSeatAnswersAsync(access, machine.Address, ct);
            }

            // The second half begins with the work on the machine, as before a restart.

            bool hasSomewhereToGo = cluster.Machines.Count(m => m.State == BareMetalMachineState.Member) > 1;
            bool openItAfterwards = false;
            string moved = "";

            if (!withoutMovingWork && hasSomewhereToGo)
            {
                NodeEmptied emptied = await emptyNode(tenantId, clusterId, machine.Address, ct);

                if (emptied.Problem is not null)
                {
                    string stillClosed = emptied.WasAlreadyClosed ? "" : await OpenNodeAgainAsync(tenantId, clusterId, machine.Address, ct);

                    return BareMetalOutcome.Refused(
                        $"What runs on {machine.Address} could not be moved to other machines, so its kubelet was not upgraded: {emptied.Problem.TrimEnd('.')}.{stillClosed} Its kubeadm is already the new one; asking for the upgrade again goes on with this machine. You can choose to upgrade without moving anything first; the containers on each machine may then be started again as its kubelet is replaced, whatever a disruption budget says.", clusterId);
                }

                openItAfterwards = !emptied.WasAlreadyClosed;

                moved = emptied.WasAlreadyClosed
                    ? " What ran on it was moved to other machines first. Its node was closed to new work before the upgrade and was left closed."
                    : " What ran on it was moved to other machines first.";
            }

            ShellAnswer kubelet = await shell.RunAsync(access.To(machine), KubeadmScripts.UpgradeKubelet(to), Slow, ct);

            BareMetalOutcome outcome = kubelet.Succeeded
                ? await NodeIsSeenOnAsync(access, machine, to, ct)
                : BareMetalOutcome.Refused($"The kubelet on {machine.Address} was not upgraded: {Brief(kubelet.Said)} Asking for the upgrade again tries this machine again.", clusterId);

            // However it went, a node we closed is opened again.

            string leftClosed = openItAfterwards ? await OpenNodeAgainAsync(tenantId, clusterId, machine.Address, ct) : "";

            return outcome with { Message = outcome.Message + (outcome.Succeeded ? moved : "") + leftClosed };
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Upgrading Kubernetes on {Address} of kubeadm cluster {ClusterId} was not seen to finish", machine.Address, clusterId);
            return BareMetalOutcome.Refused(ex.Message, clusterId);
        }
    }

    /// <summary>
    /// The kubelet was replaced and started. The machine counts as upgraded when Kubernetes
    /// itself says so: its node is ready, and has reported in with the new kubelet. Asked of
    /// another control plane when there is one, so that it is the cluster's view.
    /// </summary>
    private async Task<BareMetalOutcome> NodeIsSeenOnAsync(Access access, BareMetalMachine machine, string to, CancellationToken ct)
    {
        Guid clusterId = access.Cluster.ClusterId;

        if (machine.NodeName is not { Length: > 0 } name)
        {
            // A machine whose node name EntKube never learnt is taken at its own word.
            return BareMetalOutcome.Done($"{machine.Address} runs Kubernetes {to} now.", clusterId);
        }

        string? notThisOne = access.ControlPlanes().Count(m => m.Address != machine.Address) > 0 ? machine.Address : null;

        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ShellAnswer? answer = await OnAControlPlaneAsync(access, except: notThisOne, KubeadmScripts.NodeRuns(name), Quick, ct);

            if (answer is { Succeeded: true } && KubeadmScripts.ReadNodeRuns(answer.Output, to))
            {
                return BareMetalOutcome.Done($"{machine.Address} runs Kubernetes {to} now.", clusterId);
            }

            await Task.Delay(pace.Interval, ct);
        }

        return BareMetalOutcome.Refused(
            $"The new kubelet was installed on {machine.Address}, but the machine has not reported in to Kubernetes as ready on {to}. Look at the node on the cluster's Nodes tab, and at the kubelet on the machine (journalctl -u kubelet), before asking for the upgrade again.", clusterId);
    }

    // ──────── Taking a whole cluster down ────────

    /// <summary>
    /// The cluster is to be given up. A last snapshot is stored, so the decision can still be
    /// undone by a rebuild; then the cluster is taken off every machine, the workers first.
    /// The cluster's record stays in EntKube until an operator unregisters it.
    /// </summary>
    public async Task<BareMetalOutcome> DecommissionAsync(
        Guid tenantId, Guid clusterId, bool withoutSnapshot = false, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return BareMetalOutcome.Refused(NotFound);
        }

        BareMetalCluster cluster = access.Cluster;

        if (!await records.TryClaimChangeAsync(cluster.Id, "taking the cluster down", ct))
        {
            return BareMetalOutcome.Refused(OneAtATime);
        }

        try
        {
            if (!withoutSnapshot)
            {
                ControlPlaneView view = await ObserveAsync(access, ct);
                string? noSnapshot = view.Problem ?? await SnapshotAsync(tenantId, access, view, "before taking the cluster down", ct);

                if (noSnapshot is not null)
                {
                    return BareMetalOutcome.Refused(noSnapshot + WithoutSnapshotHint);
                }
            }

            // A machine that does not answer is named, because it still holds the cluster's keys.

            List<string> silent = [];

            foreach (BareMetalMachine machine in cluster.Machines.OrderByDescending(m => m.Role).ThenBy(m => m.Address))
            {
                ShellAnswer wiped = await shell.RunAsync(access.To(machine), KubeadmScripts.Reset(access.Shape), Slow, ct);

                if (!wiped.Succeeded)
                {
                    silent.Add(machine.Address);
                }

                await records.ForgetMachineAsync(machine.Id, ct);
            }

            string unreachable = silent.Count == 0 ? "" : $" Not wiped, because they did not answer: {string.Join(", ", silent)}. They still hold this cluster's keys; reinstall them before using them for anything else.";

            return BareMetalOutcome.Done(
                $"The cluster was taken off {cluster.Machines.Count - silent.Count} of {cluster.Machines.Count} machines. They keep their operating system and the Kubernetes packages.{unreachable} Unregister the cluster to remove it from EntKube; its snapshots stay on their storage.",
                clusterId);
        }
        finally
        {
            await records.ReleaseChangeAsync(cluster.Id, ct);
        }
    }

    // ──────── Snapshots of etcd ────────

    /// <summary>
    /// A snapshot outside any change: asked for by an operator, or taken by the schedule. It
    /// holds the cluster's "changing" mark while it runs, so no control plane is added or
    /// removed underneath it.
    /// </summary>
    public async Task<BareMetalOutcome> TakeSnapshotAsync(
        Guid tenantId, Guid clusterId, string reason = "asked for by an operator", CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return BareMetalOutcome.Refused(NotFound);
        }

        ControlPlaneView view = await ObserveAsync(access, ct);

        if (view.Problem is not null)
        {
            return BareMetalOutcome.Refused(view.Problem);
        }

        if (!await records.TryClaimChangeAsync(access.Cluster.Id, "taking a snapshot of etcd", ct))
        {
            return BareMetalOutcome.Refused(OneAtATime);
        }

        try
        {
            string? why = await SnapshotAsync(tenantId, access, view, reason, ct);

            return why is null
                ? BareMetalOutcome.Done("A snapshot of etcd was taken and stored.", clusterId)
                : BareMetalOutcome.Refused(why, clusterId);
        }
        finally
        {
            await records.ReleaseChangeAsync(access.Cluster.Id, ct);
        }
    }

    /// <summary>
    /// Have a healthy control plane write a copy of etcd, fetch it, seal it with the cluster's
    /// snapshot key and store it on the cluster's storage link. Returns null when the copy is
    /// safely stored, and otherwise why it is not. It never throws for a snapshot that could
    /// not be taken: the caller decides what that means.
    /// </summary>
    private async Task<string?> SnapshotAsync(Guid tenantId, Access access, ControlPlaneView view, string reason, CancellationToken ct)
    {
        BareMetalCluster cluster = access.Cluster;

        if (cluster.SnapshotStorageLinkId is null)
        {
            return "This cluster has nowhere to keep snapshots of etcd. Choose a storage link for them first; it must be storage this cluster does not serve itself.";
        }

        EtcdMember? healthy = view.Members.FirstOrDefault(m => m.IsHealthy && !m.IsLearner && cluster.Machines.Any(machine => machine.Address == m.Address));

        if (healthy is null)
        {
            return "No control plane is healthy enough to take a snapshot from.";
        }

        SshMachine source = access.To(cluster.Machines.First(m => m.Address == healthy.Address));
        string directory = NewWorkDirectory();

        try
        {
            ShellAnswer taken = await shell.RunAsync(source, KubeadmScripts.Snapshot(), Slow, ct);

            if (!taken.Succeeded)
            {
                return $"The snapshot could not be taken from {healthy.Address}: {Brief(taken.Said)}";
            }

            // The copy holds every Secret of the cluster in plain form. It comes to a folder
            // only EntKube can read, and is removed from the machine whether or not it arrived.

            string plainFile = Path.Combine(directory, "etcd.snapshot");
            ShellAnswer fetched = await shell.DownloadAsync(source, KubeadmScripts.TransferredSnapshot, plainFile, ct);
            await shell.RunAsync(source, KubeadmScripts.CloseTransfer(), Quick, ct);

            if (!fetched.Succeeded || !File.Exists(plainFile))
            {
                return $"The snapshot could not be fetched from {healthy.Address}: {Brief(fetched.Said)}";
            }

            return await keeper.StoreAsync(tenantId, cluster, plainFile, directory, reason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Taking a snapshot of kubeadm cluster {ClusterId} failed", cluster.ClusterId);
            return $"The snapshot could not be stored: {ex.Message}";
        }
        finally
        {
            TryDelete(directory);
        }
    }

    // ──────── Rebuilding from a snapshot ────────

    /// <summary>
    /// The control plane is lost: too few of its machines are left for etcd to agree on
    /// anything, or none at all. The operator picks a snapshot and a machine, and we rebuild
    /// the control plane on that machine from the snapshot, as the same cluster: the workers
    /// and every kubeconfig keep working.
    ///
    /// Everything written to the cluster after the snapshot is gone afterwards, so this is
    /// refused while etcd still works. And everything that can be checked is checked before
    /// any machine is wiped: once the survivors are wiped there is nothing to go back to.
    /// </summary>
    public async Task<BareMetalOutcome> RestoreAsync(
        Guid tenantId, Guid clusterId, Guid snapshotId, string address, string? fingerprint, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return BareMetalOutcome.Refused(NotFound);
        }

        BareMetalCluster cluster = access.Cluster;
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

        if (!KubeadmScripts.IsAddress(address))
        {
            return BareMetalOutcome.Refused(AddressMustBeAnAddress);
        }

        string? identity = await vault.GetClusterSecretValueAsync(tenantId, clusterId, IdentityName, ct);

        if (identity is null)
        {
            return BareMetalOutcome.Refused("This cluster's certificate authorities are not in the vault, so its control plane cannot be rebuilt as the same cluster.");
        }

        List<BareMetalMachine> controlPlanes = cluster.Machines.Where(m => m.Role == BareMetalMachineRole.ControlPlane).ToList();
        BareMetalMachine? itsOwn = controlPlanes.FirstOrDefault(m => m.Address == address);

        // Is the control plane really lost? If a majority still answers, etcd works, and the
        // right repair is to remove the dead member and add a new one.

        ControlPlaneView view = await ObserveAsync(access, ct);
        List<EtcdMember> voters = view.Members.Where(m => !m.IsLearner).ToList();
        bool etcdWorks = view.Problem is null && voters.Count(m => m.IsHealthy) >= ControlPlaneRules.Majority(voters.Count);

        if (etcdWorks)
        {
            return BareMetalOutcome.Refused(
                "This cluster's etcd is still working, so there is nothing to restore. A restore would throw away everything written since the snapshot. Remove the control plane that is not answering and add a new one instead.");
        }

        // The machine the control plane is rebuilt on must answer. One of the cluster's own is
        // wiped by us in a moment; any other must be a machine that is not in a cluster.

        SshMachine target = itsOwn is null ? access.To(address, fingerprint) : access.To(itsOwn);
        (KubeadmMachineFacts? facts, string? shown, string? unusable) = await LookAtAsync(target, controlPlane: true, ct, mayBeInACluster: itsOwn is not null);

        if (unusable is not null)
        {
            return BareMetalOutcome.Refused(unusable);
        }

        target = target with { Fingerprint = shown };

        if (!await records.TryClaimChangeAsync(cluster.Id, $"restoring from the snapshot of {snapshot.TakenAt:yyyy-MM-dd HH:mm} UTC", ct))
        {
            return BareMetalOutcome.Refused(OneAtATime);
        }

        string directory = NewWorkDirectory();
        Guid? rebuiltMachineId = null;

        try
        {
            // Fetch the snapshot and open it with the cluster's key. A file that is missing,
            // damaged or sealed with another key stops the restore here, while every machine
            // is still as it was.

            string plainFile = Path.Combine(directory, "etcd.snapshot");
            string? unopened = await keeper.OpenAsync(tenantId, cluster, snapshot, directory, plainFile, ct);

            if (unopened is not null)
            {
                return BareMetalOutcome.Refused(unopened);
            }

            // From here on machines are changed. Every control plane we know of is wiped: one
            // that survived still remembers the old membership, and a restored etcd must not
            // meet it. A machine that does not answer is noted.

            List<string> silent = [];

            foreach (BareMetalMachine machine in controlPlanes)
            {
                ShellAnswer wiped = await shell.RunAsync(access.To(machine), KubeadmScripts.Reset(access.Shape), Slow, ct);

                if (!wiped.Succeeded)
                {
                    silent.Add(machine.Address);
                }

                await records.ForgetMachineAsync(machine.Id, ct);
            }

            rebuiltMachineId = await records.RememberMachineAsync(cluster.Id, address, BareMetalMachineRole.ControlPlane, shown, ct);
            await records.PinMachineAsync(rebuiltMachineId.Value, shown ?? "", facts!.Hostname, ct);

            // Prepare the machine, carry the snapshot to it, and rebuild: etcd from the
            // snapshot as a cluster of one, and a control plane on top of it.

            await MustAsync(target, KubeadmScripts.Prepare(cluster.KubernetesVersion, MirrorsOf(cluster)), VerySlow, "be prepared for Kubernetes", ct);
            await MustAsync(target, KubeadmScripts.OpenTransfer(), Quick, "make room for the snapshot", ct);

            ShellAnswer carried = await shell.UploadAsync(target, plainFile, KubeadmScripts.TransferredSnapshot, ct);

            if (!carried.Succeeded)
            {
                throw new InvalidOperationException($"The snapshot could not be carried to {address}: {Brief(carried.Said)}");
            }

            await MustAsync(target, KubeadmScripts.Rebuild(access.Shape, address, access.EncryptionKey, identity), Slow, "rebuild the control plane from the snapshot", ct);
            await StoreKubeconfigAsync(tenantId, clusterId, target, cluster.Endpoint, ct);
            await records.SetMachineAsync(rebuiltMachineId.Value, BareMetalMachineState.Member, error: null, ct);

            // Say plainly what the cluster is now, and what is left for the operator.

            List<string> former = controlPlanes.Where(m => m.Address != address).Select(m => m.Address).ToList();
            string lost = former.Count == 0 ? "" : $" The former control planes ({string.Join(", ", former)}) are no longer part of it; their nodes are still listed in Kubernetes until they are deleted there.";
            string unreachable = silent.Count == 0 ? "" : $" Not wiped, because they did not answer: {string.Join(", ", silent)}. Do not start them again without reinstalling them.";

            return BareMetalOutcome.Done(
                $"The control plane was rebuilt on {address} from the snapshot of {snapshot.TakenAt:yyyy-MM-dd HH:mm} UTC. Everything written after that moment is gone.{lost}{unreachable} The cluster now has one control plane; add the others.",
                clusterId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Restoring kubeadm cluster {ClusterId} failed", clusterId);

            if (rebuiltMachineId is not null)
            {
                await records.SetMachineAsync(rebuiltMachineId.Value, BareMetalMachineState.Failed, ex.Message, ct);
            }

            return BareMetalOutcome.Refused($"The restore did not finish: {ex.Message} The snapshot is unchanged and the restore can be started again.", clusterId);
        }
        finally
        {
            TryDelete(directory);
            await records.ReleaseChangeAsync(cluster.Id, ct);
        }
    }

    // ──────── Certificates ────────

    /// <summary>
    /// Ask every control plane when its certificates run out, and write down the first of
    /// those days. The kubeconfig EntKube itself reaches the cluster with counts too: it
    /// carries a certificate of the same kind, and it may come from a machine that has since
    /// been replaced. Nothing is changed on any machine.
    ///
    /// Returns that day, or null when no control plane answered. Then nothing is written
    /// down either: what EntKube knew before is still the best it knows.
    /// </summary>
    public async Task<DateTime?> LookAtCertificatesAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return null;
        }

        List<DateTime> seen = [];

        foreach (SshMachine controlPlane in access.ControlPlanes())
        {
            DateTime? runsOut = await CertificatesOnAsync(controlPlane, ct);

            if (runsOut is not null)
            {
                seen.Add(runsOut.Value);
            }
        }

        if (seen.Count == 0)
        {
            return null;
        }

        DateTime? ourOwn = await OurKubeconfigRunsOutAsync(tenantId, access, ct);

        if (ourOwn is not null)
        {
            seen.Add(ourOwn.Value);
        }

        await records.SetCertificatesAsync(access.Cluster.Id, seen.Min(), now, ct);
        return seen.Min();
    }

    /// <summary>
    /// Give the control planes a new year of certificates, one machine at a time.
    ///
    /// kubeadm's certificates last a year. When they run out the control planes stop trusting
    /// each other and the cluster stops; so they are renewed long before, by the schedule, or
    /// whenever an operator asks. On each control plane kubeadm writes new certificates and
    /// what runs the control plane there is restarted to use them. We go on to the next
    /// machine only when this one answers again. On three test machines that shared the API
    /// address, the address was silent for at most seventeen seconds at a time while they were
    /// restarted in turn. A cluster with one control plane is without its API for about a
    /// minute.
    ///
    /// Afterwards EntKube fetches the administrator's kubeconfig again, because the one it
    /// holds carries a certificate from before.
    /// </summary>
    /// <param name="everything">
    /// True when an operator asked: every control plane is renewed. False for the schedule:
    /// a control plane whose certificates still have long to run is left alone, so that one
    /// machine that keeps failing does not have the others restarted every hour.
    /// </param>
    public async Task<BareMetalOutcome> RenewCertificatesAsync(
        Guid tenantId, Guid clusterId, bool everything, DateTime now, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return BareMetalOutcome.Refused(NotFound);
        }

        // Restarting a control plane while another is joining or leaving is asking for
        // trouble, so this takes the same mark every control-plane change takes.

        if (!await records.TryClaimChangeAsync(access.Cluster.Id, "renewing certificates", ct))
        {
            return BareMetalOutcome.Refused(OneAtATime);
        }

        List<string> renewed = [];
        List<string> notRenewed = [];
        List<DateTime> seen = [];
        SshMachine? freshest = null;
        DateTime freshestRunsOut = DateTime.MinValue;
        string? stoppedBecause = null;

        try
        {
            foreach (SshMachine controlPlane in access.ControlPlanes())
            {
                // First look. A machine that does not answer is named and passed by: the
                // others still need their certificates.

                DateTime? runsOut = await CertificatesOnAsync(controlPlane, ct);

                if (runsOut is null)
                {
                    notRenewed.Add($"{controlPlane.Address} (did not answer)");
                    continue;
                }

                if (everything || CertificateWatch.IsDue(runsOut, now))
                {
                    ShellAnswer answer = await shell.RunAsync(controlPlane, KubeadmScripts.RenewCertificates(access.Shape, controlPlane.Address), Slow, ct);

                    if (!answer.Succeeded)
                    {
                        // kubeadm could not write new certificates. Nothing was restarted
                        // on this machine, and its old dates still stand.

                        notRenewed.Add($"{controlPlane.Address} ({Brief(answer.Said)})");
                        seen.Add(runsOut.Value);
                        continue;
                    }

                    KubeadmRenewal renewal = KubeadmScripts.ReadRenewal(answer.Output);
                    runsOut = KubeadmScripts.SoonestExpiry(renewal.Certificates) ?? runsOut;
                    renewed.Add(controlPlane.Address);

                    if (renewal.WasReady && !renewal.IsReady)
                    {
                        // This control plane answered before and does not answer now. The
                        // next one is not restarted on top of that: one control plane down
                        // is something a cluster of three lives with, two is not.

                        seen.Add(runsOut.Value);
                        stoppedBecause = $"{controlPlane.Address} got new certificates but its API server did not answer again within three minutes. The control planes after it were left as they were. Look at the machine, then renew again.";
                        break;
                    }
                }

                seen.Add(runsOut.Value);

                if (runsOut.Value > freshestRunsOut)
                {
                    freshest = controlPlane;
                    freshestRunsOut = runsOut.Value;
                }
            }

            // EntKube's own way in. It is fetched again when a control plane has new
            // certificates, and also when only our copy is about to run out: that happens to
            // a cluster whose every control plane was replaced since the copy was made.

            DateTime? ourOwn = await OurKubeconfigRunsOutAsync(tenantId, access, ct);
            bool oursIsDue = CertificateWatch.IsDue(ourOwn, now) && freshestRunsOut > ourOwn;
            string ourAccess = "";

            if (freshest is not null && (renewed.Count > 0 || oursIsDue))
            {
                await StoreKubeconfigAsync(tenantId, clusterId, freshest, access.Cluster.Endpoint, ct);
                ourOwn = freshestRunsOut;
                ourAccess = " EntKube fetched a new kubeconfig for itself; a copy you downloaded earlier stops working when its own year is up.";
            }

            if (ourOwn is not null && seen.Count > 0)
            {
                seen.Add(ourOwn.Value);
            }

            if (seen.Count > 0)
            {
                await records.SetCertificatesAsync(access.Cluster.Id, seen.Min(), now, ct);
            }

            // Say plainly what happened, machine by machine where it matters.

            string left = notRenewed.Count == 0 ? "" : $" Not renewed: {string.Join("; ", notRenewed)}.";

            if (stoppedBecause is not null)
            {
                return BareMetalOutcome.Refused(stoppedBecause + ourAccess + left, clusterId);
            }

            if (renewed.Count == 0 && notRenewed.Count > 0)
            {
                return BareMetalOutcome.Refused($"No control plane's certificates were renewed.{left}", clusterId);
            }

            string until = seen.Count == 0 ? "" : $" The first certificate now runs out on {seen.Min():yyyy-MM-dd}.";

            string what = renewed.Count == 0
                ? "No control plane's certificates are close to running out, so none was restarted."
                : $"The certificates of {string.Join(", ", renewed)} were renewed, one control plane at a time.";

            return notRenewed.Count == 0
                ? BareMetalOutcome.Done(what + until + ourAccess, clusterId)
                : BareMetalOutcome.Refused(what + until + ourAccess + left, clusterId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Renewing the certificates of kubeadm cluster {ClusterId} failed", clusterId);
            return BareMetalOutcome.Refused($"The renewal did not finish: {ex.Message} Renewed so far: {(renewed.Count == 0 ? "none" : string.Join(", ", renewed))}.", clusterId);
        }
        finally
        {
            await records.ReleaseChangeAsync(access.Cluster.Id, ct);
        }
    }

    /// <summary>When the first certificate on this control plane runs out, or null when it could not say.</summary>
    private async Task<DateTime?> CertificatesOnAsync(SshMachine controlPlane, CancellationToken ct)
    {
        ShellAnswer answer = await shell.RunAsync(controlPlane, KubeadmScripts.CertificateDates(), Quick, ct);

        return answer.Succeeded ? KubeadmScripts.SoonestExpiry(KubeadmScripts.ReadCertificates(answer.Output)) : null;
    }

    /// <summary>When the certificate in the kubeconfig EntKube holds for this cluster runs out, if it carries one.</summary>
    private async Task<DateTime?> OurKubeconfigRunsOutAsync(Guid tenantId, Access access, CancellationToken ct)
    {
        if (access.Cluster.Cluster.KubeconfigSecretId is not { } secretId)
        {
            return null;
        }

        KubeconfigBundle? ours = await vault.GetKubeconfigBundleByIdAsync(tenantId, secretId, ct);

        return CertificateWatch.KubeconfigRunsOut(ours?.ConfigYaml);
    }

    // ──────── Patches of the operating system ────────

    /// <summary>
    /// Ask the machines of a cluster which updates of their operating system wait, and
    /// write down what each one says. The machines are asked at the same time. Nothing is
    /// installed and nothing is restarted: EntKube reports, and a person decides.
    ///
    /// A machine that does not answer, or whose answer cannot be read, keeps what was
    /// written down for it before, with the day it was seen. Only machines that are members
    /// of the cluster are asked.
    ///
    /// Returns how many machines answered.
    /// </summary>
    /// <param name="onlyWhatIsDue">
    /// True for the watch that comes by every hour: a machine seen within the day is left
    /// alone, unless a person was told about it. False when an operator asks: every machine.
    /// </param>
    public async Task<int> LookAtOsPatchesAsync(
        Guid tenantId, Guid clusterId, DateTime now, bool onlyWhatIsDue, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return 0;
        }

        return (await AskAboutOsPatchesAsync(access, now, onlyWhatIsDue, ct)).Count(answer => answer.Answered);
    }

    /// <summary>
    /// The same look, asked for by an operator from the Machines panel: every machine, and
    /// an answer in words that names the machines that did not answer.
    /// </summary>
    public async Task<BareMetalOutcome> LookAtOsPatchesNowAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        if (access is null)
        {
            return BareMetalOutcome.Refused(NotFound);
        }

        List<(string Address, bool Answered)> answers = await AskAboutOsPatchesAsync(access, now, onlyWhatIsDue: false, ct);

        if (answers.Count == 0)
        {
            return BareMetalOutcome.Done("This cluster has no machines to ask yet.", clusterId);
        }

        List<string> silent = answers.Where(a => !a.Answered).Select(a => a.Address).ToList();

        string counted = $"{answers.Count - silent.Count} of {answers.Count} machines answered.";

        return BareMetalOutcome.Done(
            silent.Count == 0 ? counted : $"{counted} No answer from {string.Join(", ", silent)}: what is shown for them is from the last time they did.",
            clusterId);
    }

    private async Task<List<(string Address, bool Answered)>> AskAboutOsPatchesAsync(
        Access access, DateTime now, bool onlyWhatIsDue, CancellationToken ct)
    {
        async Task<(string Address, bool Answered)> AskAsync(BareMetalMachine machine)
        {
            ShellAnswer answer = await shell.RunAsync(access.To(machine), KubeadmScripts.OsPatches(), PatchLook, ct);
            OsPatchReport? report = answer.Succeeded ? KubeadmScripts.ReadOsPatches(answer.Output) : null;

            if (report is null)
            {
                return (machine.Address, false);
            }

            await records.SetOsPatchesAsync(machine.Id, report, now, ct);
            return (machine.Address, true);
        }

        List<BareMetalMachine> toAsk = access.Cluster.Machines
            .Where(m => m.State == BareMetalMachineState.Member)
            .Where(m => !onlyWhatIsDue || OsPatchWatch.LookIsDue(m, now))
            .OrderBy(m => m.Address, StringComparer.Ordinal)
            .ToList();

        return [.. await Task.WhenAll(toAsk.Select(AskAsync))];
    }

    // ──────── Looking at the control plane ────────

    /// <summary>What the control plane looks like right now, for the page that shows it.</summary>
    public async Task<ControlPlaneView> ObserveControlPlaneAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        Access? access = await OpenAsync(tenantId, clusterId, ct);

        return access is null
            ? new ControlPlaneView([], NotFound)
            : await ObserveAsync(access, ct);
    }

    /// <summary>
    /// Ask the control planes, one after the other, who holds a seat in etcd and which of them
    /// answer. The first that can say is believed; one machine sees the whole of etcd.
    /// </summary>
    private async Task<ControlPlaneView> ObserveAsync(Access access, CancellationToken ct)
    {
        foreach (SshMachine controlPlane in access.ControlPlanes())
        {
            ShellAnswer answer = await shell.RunAsync(controlPlane, KubeadmScripts.EtcdView(), Quick, ct);
            IReadOnlyList<EtcdMember> members = KubeadmScripts.ReadEtcd(answer.Output);

            if (members.Count > 0)
            {
                return new ControlPlaneView(members, null);
            }
        }

        return new ControlPlaneView([],
            "None of this cluster's control planes answered, so EntKube cannot see its etcd. If the machines are down for good, the cluster has to be restored from a snapshot.");
    }

    private async Task WaitUntilVotingAsync(Access access, string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ControlPlaneView view = await ObserveAsync(access, ct);

            if (view.Members.Any(m => m.Address == address && !m.IsLearner))
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} joined but has not taken its seat in etcd. It keeps trying; look again in a few minutes before changing anything else.");
    }

    private async Task WaitUntilSeatIsGoneAsync(Access access, string address, CancellationToken ct)
    {
        for (int attempt = 0; attempt < pace.Attempts; attempt++)
        {
            ControlPlaneView view = await ObserveAsync(access, ct);

            if (view.Problem is null && view.Members.All(m => m.Address != address))
            {
                return;
            }

            await Task.Delay(pace.Interval, ct);
        }

        throw new TimeoutException($"{address} was removed from etcd but is still listed there. It has not been wiped. Check the control plane again before changing anything else.");
    }

    // ──────── Reaching the machines ────────

    /// <summary>
    /// Everything needed to work on one cluster's machines for the length of one request: what
    /// EntKube remembers about the cluster, and the keys from the vault. Held in memory only.
    /// </summary>
    private sealed record Access(BareMetalCluster Cluster, KubeadmShape Shape, string SshKey, string EncryptionKey)
    {
        /// <summary>One of the cluster's own machines, which must show the host key that was pinned for it.</summary>
        public SshMachine To(BareMetalMachine machine) => To(machine.Address, machine.Fingerprint);

        public SshMachine To(string address, string? fingerprint) =>
            new SshMachine(address, Cluster.SshPort, Cluster.SshUser ?? "root", SshKey, string.IsNullOrWhiteSpace(fingerprint) ? null : fingerprint.Trim());

        /// <summary>The control planes that are members, in a steady order.</summary>
        public IEnumerable<SshMachine> ControlPlanes() =>
            Cluster.Machines
                .Where(m => m.Role == BareMetalMachineRole.ControlPlane && m.State == BareMetalMachineState.Member)
                .OrderBy(m => m.AddedAt).ThenBy(m => m.Address)
                .Select(machine => To(machine));
    }

    /// <summary>Load the cluster and its keys, or null when it is not this tenant's kubeadm cluster.</summary>
    private async Task<Access?> OpenAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        BareMetalCluster? cluster;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            cluster = await db.BareMetalClusters
                .AsNoTracking()
                .Include(b => b.Machines)
                .Include(b => b.Cluster)
                .FirstOrDefaultAsync(b => b.ClusterId == clusterId && b.TenantId == tenantId && b.Base == BareMetalBase.Kubeadm, ct);
        }

        if (cluster is null)
        {
            return null;
        }

        string sshKey = await vault.GetClusterSecretValueAsync(tenantId, clusterId, SshKeyName, ct)
            ?? throw new InvalidOperationException("This cluster's SSH key is not in the vault, so EntKube cannot reach its machines.");

        string encryptionKey = await vault.GetClusterSecretValueAsync(tenantId, clusterId, EncryptionKeyName, ct)
            ?? throw new InvalidOperationException("This cluster's encryption key is not in the vault, so no control plane can be configured for it.");

        return new Access(cluster, ShapeOf(cluster.Cluster.Name, cluster.Endpoint, cluster.KubernetesVersion, cluster.WorkloadsOnControlPlanes, cluster.SharedApiAddress), sshKey, encryptionKey);
    }

    /// <summary>
    /// Sign in to a machine and ask what it is. Returns what it said and the host key it
    /// showed, or the reason it cannot be used. Nothing is changed on the machine.
    /// </summary>
    private async Task<(KubeadmMachineFacts? Facts, string? Fingerprint, string? Unusable)> LookAtAsync(
        SshMachine machine, bool controlPlane, CancellationToken ct, bool mayBeInACluster = false)
    {
        ShellAnswer answer = await shell.RunAsync(machine, KubeadmScripts.Probe(machine.Address), Quick, ct);

        if (!answer.Succeeded)
        {
            return (null, answer.Fingerprint,
                $"EntKube could not work on the machine at {machine.Address}: {Brief(answer.Said)} Check that it accepts SSH on port {machine.Port} for {machine.User} with the key you gave, and that {machine.User} can become root without a password.");
        }

        KubeadmMachineFacts facts = KubeadmScripts.ReadProbe(answer.Output);

        if (mayBeInACluster)
        {
            facts = facts with { InACluster = false };
        }

        return (facts, answer.Fingerprint, KubeadmScripts.WhyUnusable(facts, machine.Address, controlPlane));
    }

    private async Task<ShellAnswer> MustAsync(SshMachine machine, string script, TimeSpan timeout, string what, CancellationToken ct)
    {
        ShellAnswer answer = await shell.RunAsync(machine, script, timeout, ct);

        if (!answer.Succeeded)
        {
            throw new InvalidOperationException($"{machine.Address} could not {what}: {Brief(answer.Said)}");
        }

        return answer;
    }

    /// <summary>Fetch the administrator's kubeconfig from a control plane and keep it in the vault.</summary>
    private async Task StoreKubeconfigAsync(Guid tenantId, Guid clusterId, SshMachine controlPlane, string endpoint, CancellationToken ct)
    {
        ShellAnswer kubeconfig = await MustAsync(controlPlane, KubeadmScripts.ReadKubeconfig(), Quick, "hand over the kubeconfig", ct);

        (bool stored, string? storeError, _) = await vault.SetClusterKubeconfigAsync(
            tenantId, clusterId,
            new KubeconfigBundle
            {
                ConfigYaml = kubeconfig.Output,
                ApiServerUrl = endpoint,
                ContextName = null,

                // The certificate inside lasts a year. Written down, so that the advisor's
                // warning about credentials that run out covers this one too.
                ExpiresAt = CertificateWatch.KubeconfigRunsOut(kubeconfig.Output),
            },
            updatedBy: "bare-metal", ct);

        if (!stored)
        {
            throw new InvalidOperationException(storeError ?? "The kubeconfig could not be stored in the vault.");
        }
    }

    // ──────── Small things ────────

    private const string NotFound = "Bare-metal cluster not found.";

    private const string AddressMustBeAnAddress = "Give the machine's IP address, not its name: it is the address its kubelet and etcd announce to the others.";

    private const string WithoutSnapshotHint = " Nothing was changed. You can choose to go on without a snapshot.";

    private static readonly string OneAtATime = ControlPlaneRules.MayAdd([], 1, anotherChangeIsRunning: true).Reason;

    private static KubeadmShape ShapeOf(string name, string endpoint, string version, bool workloadsOnControlPlanes, bool sharedApiAddress)
    {
        Uri api = new Uri(endpoint);
        return new KubeadmShape(name, $"{api.Host}:{api.Port}", version, workloadsOnControlPlanes, sharedApiAddress);
    }

    private static string? HostOf(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? api) ? api.Host : null;

    private static string[] MirrorsOf(BareMetalCluster cluster) =>
        (cluster.RegistryMirrors ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The end of what a machine said: that is where kubeadm and apt put the reason.</summary>
    private static string Brief(string said)
    {
        string trimmed = said.Trim();
        return trimmed.Length <= 1200 ? trimmed : "…" + trimmed[^1200..];
    }

    private static string? WhatIsWrongWith(NewKubeadmCluster request)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || !KubeadmScripts.IsClusterName(request.Name))
        {
            return "The cluster needs a name of lower-case letters, digits and dashes.";
        }

        if (!ControlPlaneRules.IsSupportedSize(request.ControlPlanes))
        {
            return "A control plane is one, three or five machines. An even number adds a machine that can fail without adding a failure the cluster can survive.";
        }

        bool endpointIsUsable = Uri.TryCreate(request.Endpoint, UriKind.Absolute, out Uri? endpoint)
            && endpoint.Scheme == Uri.UriSchemeHttps
            && KubeadmScripts.IsApiAddress($"{endpoint.Host}:{endpoint.Port}");

        if (!endpointIsUsable)
        {
            return "The API address must look like https://10.0.0.10:6443. It should be an address that outlives any single machine.";
        }

        string? notShareable = request.SharedApiAddress ? BareMetalPlan.WhyNotShareable(request.Endpoint, request.FirstMachineAddress) : null;

        if (notShareable is not null)
        {
            return notShareable;
        }

        if (!KubeadmScripts.IsVersion(request.KubernetesVersion))
        {
            return "The Kubernetes version must be written in full, like 1.37.3.";
        }

        if (!KubeadmScripts.IsAddress(request.FirstMachineAddress))
        {
            return AddressMustBeAnAddress;
        }

        if (string.IsNullOrWhiteSpace(request.SshUser) || request.SshUser.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
        {
            return "Give the user EntKube signs in to the machines as, for example ubuntu.";
        }

        if (request.SshPort is < 1 or > 65535)
        {
            return "The SSH port must be between 1 and 65535.";
        }

        if (!request.SshPrivateKey.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            return "Paste the SSH private key EntKube signs in with, the whole file including its first and last line. It is kept in the vault.";
        }

        string? badMirror = request.RegistryMirrors.FirstOrDefault(m => !KubeadmScripts.IsMirror(m));

        if (badMirror is not null)
        {
            return $"The registry mirror “{badMirror}” must be written as registry=address, for example docker.io=https://cache.example.com/docker.io.";
        }

        return null;
    }

    private static string NewWorkDirectory() =>
        SecretFile.CreateDirectory(Path.Combine(Path.GetTempPath(), $"entkube-kubeadm-{Guid.NewGuid():N}"));

    private void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove the kubeadm work folder {Directory}", directory);
        }
    }
}
