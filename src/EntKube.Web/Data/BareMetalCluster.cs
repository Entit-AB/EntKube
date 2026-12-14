namespace EntKube.Web.Data;

/// <summary>What a bare-metal cluster's machines run, and therefore how EntKube reaches them.</summary>
public enum BareMetalBase
{
    /// <summary>Talos Linux: no SSH, one machine configuration, driven through the Talos API.</summary>
    Talos,

    /// <summary>A general-purpose Linux the customer keeps, with kubeadm driven over SSH.</summary>
    Kubeadm
}

/// <summary>Where a cluster on its own machines keeps its volumes.</summary>
public enum BareMetalStorage
{
    /// <summary>No volume provider is installed.</summary>
    None,

    /// <summary>A directory on the machine the pod runs on (local-path-provisioner).</summary>
    LocalVolumes,

    /// <summary>Volumes copied across machines (Longhorn). The machines need iSCSI.</summary>
    Replicated
}

/// <summary>The part a machine plays in its cluster.</summary>
public enum BareMetalMachineRole
{
    ControlPlane,
    Worker
}

/// <summary>Where a machine is on its way into, or out of, a cluster.</summary>
public enum BareMetalMachineState
{
    /// <summary>EntKube has handed it a configuration and is waiting for it to come up.</summary>
    Joining,

    /// <summary>It is part of the cluster.</summary>
    Member,

    /// <summary>It is being drained and wiped.</summary>
    Leaving,

    /// <summary>The last thing EntKube tried with it did not work; <see cref="BareMetalMachine.LastError"/> says what.</summary>
    Failed
}

/// <summary>
/// A cluster EntKube built on machines the customer owns, as opposed to one it was handed a
/// kubeconfig for. It sits beside the <see cref="KubernetesCluster"/> row every cluster has
/// and remembers what only a cluster we built needs: which machines it is made of, what it
/// is meant to look like, and whether somebody is changing its control plane right now.
///
/// The cluster's secrets are not here. They are in the vault, under the cluster.
/// </summary>
public class BareMetalCluster
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>The cluster row this belongs to. One bare-metal record per cluster.</summary>
    public Guid ClusterId { get; set; }

    public BareMetalBase Base { get; set; } = BareMetalBase.Talos;

    /// <summary>
    /// The address the Kubernetes API is reached on, e.g. <c>https://10.0.0.10:6443</c>.
    /// It must outlive any single machine: a shared address, a DNS name or a load balancer.
    /// </summary>
    public required string Endpoint { get; set; }

    /// <summary>
    /// True when the control planes answer on <see cref="Endpoint"/> themselves: the address
    /// is no machine's own, one control plane holds it at a time, and another takes it over
    /// when that one goes. False when something of the site's answers there (a load balancer,
    /// a DNS name), or when the address is simply the first machine's.
    /// </summary>
    public bool SharedApiAddress { get; set; }

    public required string KubernetesVersion { get; set; }

    /// <summary>How many control planes this cluster is meant to have: one, three or five.</summary>
    public int IntendedControlPlanes { get; set; } = 3;

    /// <summary>The disk Talos installs itself to on each machine, e.g. <c>/dev/sda</c>.</summary>
    public string? InstallDisk { get; set; }

    /// <summary>
    /// Talos only: the installer image the machines are installed from, when the operator built
    /// one with system extensions in it. Null uses the image that ships with the Talos release.
    /// </summary>
    public string? InstallImage { get; set; }

    /// <summary>
    /// True when the control-plane machines also run ordinary workloads and answer for
    /// load-balancer addresses. A small cluster has no machines to spare for a control plane
    /// that does nothing else; a large one keeps them apart.
    /// </summary>
    public bool WorkloadsOnControlPlanes { get; set; }

    /// <summary>
    /// The addresses LoadBalancer Services may be given, as <c>first-last</c> or a CIDR block,
    /// chosen when the cluster was created. Null when the operator gave none: then EntKube
    /// installs no load balancer by itself.
    /// </summary>
    public string? ServiceAddresses { get; set; }

    /// <summary>
    /// Where the cluster keeps its volumes, chosen when the cluster was created. On Talos this
    /// also decides what the machines are installed with: replicated volumes need a directory
    /// mounted into the kubelet, and every machine added later must get the same.
    /// </summary>
    public BareMetalStorage Volumes { get; set; } = BareMetalStorage.None;

    /// <summary>
    /// When EntKube started installing the load balancer and the volumes by itself. It does so
    /// once, the first time a machine that can run workloads has joined; after that the
    /// operator changes them like any other component.
    /// </summary>
    public DateTime? EssentialsStartedAt { get; set; }

    /// <summary>True when the operator chose a load balancer or volumes for EntKube to install.</summary>
    public bool HasEssentialsPlanned => !string.IsNullOrWhiteSpace(ServiceAddresses) || Volumes != BareMetalStorage.None;

    /// <summary>kubeadm only: the account EntKube signs in to the machines with over SSH.</summary>
    public string? SshUser { get; set; }

    /// <summary>kubeadm only: the port the machines accept SSH on.</summary>
    public int SshPort { get; set; } = 22;

    /// <summary>
    /// Where the machines pull images from instead of the public registries, one per line as
    /// <c>docker.io=https://cache.example.com/docker.io</c>. Kept with the cluster because every
    /// machine added later must get the same answer as the first.
    /// </summary>
    public string? RegistryMirrors { get; set; }

    /// <summary>
    /// The storage link this cluster's etcd snapshots are kept on. It must be storage the
    /// cluster does not serve itself: a snapshot kept on the cluster is gone in exactly the
    /// case it is needed. Null until an operator has chosen one.
    /// </summary>
    public Guid? SnapshotStorageLinkId { get; set; }

    /// <summary>
    /// How many hours may pass between two snapshots of this cluster's etcd. Null until an
    /// operator has chosen, and then it is one hour (<see cref="Services.BareMetal.SnapshotPlan"/>).
    /// </summary>
    public int? SnapshotEveryHours { get; set; }

    /// <summary>
    /// How many days a snapshot is kept. Null until an operator has chosen, and then it is
    /// a week. The three newest are kept however old they are.
    /// </summary>
    public int? SnapshotKeepDays { get; set; }

    /// <summary>
    /// kubeadm only: when the first of the control planes' certificates runs out, as EntKube
    /// last saw it on the machines. kubeadm's certificates last a year; EntKube renews them
    /// well before this day. Null until EntKube has looked for the first time.
    /// </summary>
    public DateTime? CertificatesExpireAt { get; set; }

    /// <summary>kubeadm only: when EntKube last looked at the certificates on the machines.</summary>
    public DateTime? CertificatesCheckedAt { get; set; }

    /// <summary>
    /// When an operator asked for every machine to be restarted, one at a time, or null when
    /// no such restart is running. EntKube works through the machines in the background;
    /// each machine that still waits carries <see cref="BareMetalMachine.RestartQueuedAt"/>.
    /// </summary>
    public DateTime? RestartAllStartedAt { get; set; }

    /// <summary>The operator's choice for that restart: not to move the work off each machine first.</summary>
    public bool RestartAllWithoutMovingWork { get; set; }

    /// <summary>
    /// Whether that run upgrades Talos on each machine as it takes it, instead of only
    /// restarting it. An upgrade restarts the machine too, so the same line serves both.
    /// </summary>
    public bool RestartAllUpgrades { get; set; }

    /// <summary>
    /// How the last restart of all machines ended, for the operator to read: that every
    /// machine was restarted, or where it stopped, why, and which machines were left.
    /// Null while one is running and before the first.
    /// </summary>
    public string? RestartAllNote { get; set; }

    /// <summary>
    /// The Kubernetes release an operator asked this cluster to be upgraded to, while that
    /// upgrade is running. EntKube works through it in the background.
    /// </summary>
    public string? KubernetesUpgradeTo { get; set; }

    /// <summary>When that upgrade was asked for, or null when none is running.</summary>
    public DateTime? KubernetesUpgradeStartedAt { get; set; }

    /// <summary>The operator's choice for that upgrade: not to move the work off each machine first. kubeadm only.</summary>
    public bool KubernetesUpgradeWithoutMovingWork { get; set; }

    /// <summary>
    /// How the last upgrade of Kubernetes ended, for the operator to read: that the cluster
    /// runs the new release, or where it stopped and why. Null while one is running and
    /// before the first.
    /// </summary>
    public string? KubernetesUpgradeNote { get; set; }

    /// <summary>
    /// What is being done to the control plane right now, in a few words, or null when
    /// nothing is. Control-plane changes run one at a time; this is the marker that says so.
    /// </summary>
    public string? ChangeInProgress { get; set; }

    /// <summary>When that change began, so a marker left behind by a crash can be recognised.</summary>
    public DateTime? ChangeStartedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public KubernetesCluster Cluster { get; set; } = null!;

    public ICollection<BareMetalMachine> Machines { get; set; } = [];

    public ICollection<EtcdSnapshot> Snapshots { get; set; } = [];

    /// <summary>
    /// The fingerprint of the key that machines show when they announce themselves at boot,
    /// or nothing when the cluster takes no machines that way. The key itself is shown once,
    /// when it is made, and is not kept: what is stored here cannot be used to enrol a machine.
    /// </summary>
    public string? EnrolmentKeyFingerprint { get; set; }

    public ICollection<BareMetalWaitingMachine> WaitingMachines { get; set; } = [];

    /// <summary>The management controllers EntKube may switch this cluster's machines on and off through.</summary>
    public ICollection<BareMetalPowerSwitch> PowerSwitches { get; set; } = [];

    /// <summary>
    /// The fingerprint of the certificate the cluster's autoscaler shows when it calls
    /// EntKube, or nothing when the cluster does not grow and shrink by itself. The
    /// certificate's key is shown once, when it is made, and is not kept.
    /// </summary>
    public string? AutoscalerCertificateFingerprint { get; set; }

    /// <summary>The fewest workers that announced themselves the autoscaler must leave in the cluster.</summary>
    public int AutoscaleSmallest { get; set; }

    /// <summary>The most workers that announced themselves the autoscaler may bring the cluster to.</summary>
    public int AutoscaleLargest { get; set; }

    /// <summary>A marker older than this was left by a run that died; a new change may take over.</summary>
    public static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Is somebody changing the control plane at this moment? A marker that has stood for
    /// longer than any change takes no longer counts, or one crash would lock the cluster for good.
    /// </summary>
    public bool HasChangeRunning(DateTime now) =>
        ChangeInProgress is not null && ChangeStartedAt is not null && now - ChangeStartedAt.Value < AbandonedAfter;

    /// <summary>Mark that the change is over, however it ended.</summary>
    public void EndChange()
    {
        ChangeInProgress = null;
        ChangeStartedAt = null;
    }
}

/// <summary>
/// A copy of a cluster's etcd that EntKube took and stored outside the cluster. The row says
/// when and why it was taken and where it is; the copy itself is sealed with the cluster's
/// snapshot key, which is in the vault.
/// </summary>
public class EtcdSnapshot
{
    public Guid Id { get; set; }

    public Guid BareMetalClusterId { get; set; }

    public DateTime TakenAt { get; set; } = DateTime.UtcNow;

    /// <summary>Why it was taken, e.g. "before adding control plane 10.0.0.22".</summary>
    public required string Reason { get; set; }

    public Guid StorageLinkId { get; set; }

    /// <summary>The object's key in the storage link's bucket.</summary>
    public required string ObjectKey { get; set; }

    /// <summary>The size of the sealed file.</summary>
    public long SizeBytes { get; set; }

    public BareMetalCluster BareMetalCluster { get; set; } = null!;
}

/// <summary>One machine of a bare-metal cluster.</summary>
public class BareMetalMachine
{
    public Guid Id { get; set; }

    public Guid BareMetalClusterId { get; set; }

    /// <summary>The address EntKube reaches the machine on.</summary>
    public required string Address { get; set; }

    public BareMetalMachineRole Role { get; set; }

    public BareMetalMachineState State { get; set; } = BareMetalMachineState.Joining;

    /// <summary>The name the machine has as a Kubernetes node, once it has one.</summary>
    public string? NodeName { get; set; }

    /// <summary>
    /// The fingerprint the machine showed on its console while it waited for a configuration.
    /// When the operator gave it, EntKube refused to configure any machine that did not present it.
    /// </summary>
    public string? Fingerprint { get; set; }

    public string? LastError { get; set; }

    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the certificate this machine's kubelet answers with runs out, as EntKube last read
    /// it off the machine. Only kept for Talos machines: there the kubelet makes it for itself
    /// when it starts, it lasts a year, and only a restart of the machine brings a new one.
    /// Null until EntKube has managed to look.
    /// </summary>
    public DateTime? KubeletCertificateExpiresAt { get; set; }

    /// <summary>When EntKube last read that day off the machine.</summary>
    public DateTime? KubeletCertificateCheckedAt { get; set; }

    /// <summary>
    /// How many updates of the machine's operating system wait to be installed, as the
    /// machine last said. Only kept for the Linux machines of a kubeadm cluster: a Talos
    /// machine has no packages, and is patched by upgrading Talos. Null until EntKube has
    /// managed to ask.
    /// </summary>
    public int? OsPatchesWaiting { get; set; }

    /// <summary>How many of those updates are security patches.</summary>
    public int? OsSecurityPatchesWaiting { get; set; }

    /// <summary>
    /// Whether something has been installed on the machine that only a restart brings into
    /// use: a new kernel, most often.
    /// </summary>
    public bool? OsRestartNeeded { get; set; }

    /// <summary>
    /// When the machine itself last asked for new package lists. What it says is waiting is
    /// only as new as this: EntKube asks the machine and does not make it look again.
    /// Null when the machine could not say.
    /// </summary>
    public DateTime? OsPackageListsFrom { get; set; }

    /// <summary>When the machine last answered EntKube about its patches.</summary>
    public DateTime? OsPatchesCheckedAt { get; set; }

    /// <summary>
    /// Set while this machine waits for its turn in a restart of all the cluster's machines,
    /// to when that restart was asked for. Null once the machine has been restarted, and for
    /// every machine when no such restart is running.
    /// </summary>
    public DateTime? RestartQueuedAt { get; set; }

    /// <summary>
    /// The name this machine's node carries towards the cluster's autoscaler, for a worker
    /// that came in by announcing itself. Nothing for a machine that was added by its
    /// address: the autoscaler is never told about those, so it cannot take them away.
    /// </summary>
    public string? ProviderId { get; set; }

    /// <summary>
    /// Set when the cluster's autoscaler asked for this machine to be taken out, to when it
    /// asked. The machine is removed by the background task, because wiping a machine takes
    /// minutes and the autoscaler waits five seconds for its answer.
    /// </summary>
    public DateTime? RemovalQueuedAt { get; set; }

    public BareMetalCluster BareMetalCluster { get; set; } = null!;
}

/// <summary>
/// A machine that started from an image with EntKube's address in it and has announced
/// itself, and that is not part of the cluster yet. It asks again about once a minute. It is
/// given nothing until a person accepts it; then it is handed the worker configuration the
/// next time it asks, once.
/// </summary>
public class BareMetalWaitingMachine
{
    public Guid Id { get; set; }

    public Guid BareMetalClusterId { get; set; }

    /// <summary>What tells this machine from the others: its UUID, or its network card when the UUID says nothing.</summary>
    public required string Identity { get; set; }

    /// <summary>What the machine said about itself. None of it is proof; it is what a person compares with the label on the machine.</summary>
    public string? Uuid { get; set; }

    public string? Serial { get; set; }

    public string? Mac { get; set; }

    /// <summary>The address it last asked from. That is the address EntKube will reach it on.</summary>
    public required string Address { get; set; }

    public DateTime FirstAskedAt { get; set; }

    public DateTime LastAskedAt { get; set; }

    /// <summary>When a person accepted it, and the address it had been seen at then. Only an ask from that address is answered with the configuration.</summary>
    public DateTime? AcceptedAt { get; set; }

    public string? AcceptedFromAddress { get; set; }

    /// <summary>When it was handed its configuration. That happens once.</summary>
    public DateTime? HandedOutAt { get; set; }

    /// <summary>The machine it became in the cluster, from the hand-out on.</summary>
    public Guid? MachineId { get; set; }

    public BareMetalCluster BareMetalCluster { get; set; } = null!;
}

/// <summary>Whether a machine is switched on, as its management controller last said.</summary>
public enum BareMetalPowerState
{
    /// <summary>Nobody has asked yet, or the controller said something EntKube does not know.</summary>
    Unknown,

    On,

    Off,

    /// <summary>On its way from one to the other.</summary>
    Changing,
}

/// <summary>
/// A machine's management controller: the small computer on a server's board that can switch
/// the server on and off while the server itself is off. EntKube speaks Redfish to it. With
/// one of these, a machine that is switched off can still be counted on: when the cluster
/// needs one more worker it is switched on, starts from its image and announces itself.
///
/// The user name and password are in the vault. What is kept here is where the controller
/// is, the certificate it showed the first time, and which machine it said it belongs to.
/// </summary>
public class BareMetalPowerSwitch
{
    public Guid Id { get; set; }

    public Guid BareMetalClusterId { get; set; }

    /// <summary>What a person calls the machine, such as the label on it.</summary>
    public required string Name { get; set; }

    /// <summary>Where the controller answers, such as <c>https://10.0.9.41</c>.</summary>
    public required string Endpoint { get; set; }

    /// <summary>Which of the controller's systems the machine is, such as <c>/redfish/v1/Systems/1</c>. Read from the controller when it has one system only.</summary>
    public required string SystemPath { get; set; }

    /// <summary>The fingerprint of the certificate the controller showed when it was added. Nothing else is trusted afterwards.</summary>
    public required string CertificateFingerprint { get; set; }

    /// <summary>The vault secret that holds the user name and the password.</summary>
    public Guid CredentialSecretId { get; set; }

    /// <summary>The UUID the controller says the machine has. A machine that announces itself with it is this machine.</summary>
    public string? MachineUuid { get; set; }

    public string? MachineSerial { get; set; }

    public BareMetalPowerState State { get; set; }

    /// <summary>When the controller last said so.</summary>
    public DateTime? StateSeenAt { get; set; }

    /// <summary>Why the controller could not be asked or did not do as told, the last time.</summary>
    public string? LastError { get; set; }

    /// <summary>
    /// When EntKube switched the machine on because the cluster's autoscaler asked for one
    /// more. Until the machine announces itself it is on its way in; when it does, it is
    /// accepted without a person.
    /// </summary>
    public DateTime? SwitchedOnForGrowthAt { get; set; }

    /// <summary>
    /// When the autoscaler had the machine taken out of the cluster. It is switched off once
    /// it has been wiped and has started anew.
    /// </summary>
    public DateTime? SwitchOffSince { get; set; }

    /// <summary>
    /// When the machine was switched on for the autoscaler and did not come, and was set
    /// aside: the cluster does not try to grow by it again until a person has checked or
    /// switched it. <see cref="LastError"/> says what happened, and stays until then.
    /// </summary>
    public DateTime? SetAsideAt { get; set; }

    /// <summary>The machine of the cluster this is, once it has announced itself and been taken in.</summary>
    public Guid? MachineId { get; set; }

    public DateTime AddedAt { get; set; }

    public BareMetalCluster BareMetalCluster { get; set; } = null!;
}
