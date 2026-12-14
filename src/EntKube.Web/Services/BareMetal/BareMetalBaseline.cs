using System.Net;
using System.Net.Sockets;
using EntKube.Web.Data;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// What the operator chose to put on a new cluster that runs on their own machines.
/// </summary>
/// <param name="AddressRange">
/// The addresses LoadBalancer Services may be given, as first-last or a CIDR block. Blank means
/// no load balancer is installed.
/// </param>
/// <param name="Storage">The volume provider.</param>
/// <param name="IngressAndTls">cert-manager and the Traefik gateway.</param>
/// <param name="Observability">The Prometheus stack.</param>
/// <param name="SelfHealing">EntKube's self-heal controller.</param>
/// <param name="AnnounceFromControlPlanes">
/// Let control-plane machines answer for load-balancer addresses. Needed when the cluster has no
/// worker machines.
/// </param>
/// <param name="VolumeCopies">How many machines each replicated volume is kept on.</param>
/// <param name="VolumeDirectory">
/// Where on each machine replicated volumes are kept, when that is not the driver's own default.
/// Talos machines have one directory the kubelet can see, and it is not the default.
/// </param>
public sealed record BareMetalEssentials(
    string? AddressRange,
    BareMetalStorage Storage,
    bool IngressAndTls,
    bool Observability,
    bool SelfHealing,
    bool AnnounceFromControlPlanes = false,
    int VolumeCopies = 3,
    string? VolumeDirectory = null)
{
    /// <summary>True when an address range was given, which is what asks for a load balancer.</summary>
    public bool WantsLoadBalancer => !string.IsNullOrWhiteSpace(AddressRange);
}

/// <summary>
/// The essentials for a cluster on its own machines, as an ordered list of catalog components.
///
/// A cloud gives a cluster two things a rack of machines does not: an address for every
/// LoadBalancer Service, and a volume for every claim. Until both exist, an ingress gateway
/// waits for an address that never comes and a database waits for a volume that never comes.
/// This is the counterpart of <see cref="ProductionBaseline"/>, which assumes a cloud has
/// already provided both.
/// </summary>
public static class BareMetalBaseline
{
    /// <summary>
    /// Says what is wrong with a choice, in words for the operator. An empty list means the
    /// choice can be installed.
    /// </summary>
    /// <param name="choice">What the operator picked.</param>
    /// <param name="addressesInUse">
    /// Addresses the cluster already answers on: its machines and its API address. Entries that
    /// are names rather than addresses are ignored.
    /// </param>
    public static IReadOnlyList<string> Problems(BareMetalEssentials choice, IEnumerable<string> addressesInUse)
    {
        List<string> problems = [];

        // Somebody who ticked nothing has nothing to install. Saying so beats a run with no steps.

        bool anything = choice.WantsLoadBalancer || choice.Storage != BareMetalStorage.None
            || choice.IngressAndTls || choice.Observability || choice.SelfHealing;

        if (!anything)
        {
            problems.Add("Nothing is selected to install.");
            return problems;
        }

        // The address range is the one thing here we cannot guess and must not get wrong:
        // MetalLB answers for every address in it, whoever else already has one.

        if (choice.WantsLoadBalancer)
        {
            if (!TryReadRange(choice.AddressRange!, out IPAddress? first, out IPAddress? last))
            {
                problems.Add(
                    "The address range must be IPv4, written first-last (192.168.10.240-192.168.10.250) "
                    + "or as a CIDR block (192.168.10.240/28).");
            }
            else
            {
                foreach (string inUse in addressesInUse)
                {
                    if (IPAddress.TryParse(inUse, out IPAddress? taken) && Contains(first!, last!, taken))
                    {
                        problems.Add(
                            $"The address range includes {inUse}, which a machine or the cluster's API address "
                            + "already uses. Two things would answer for it.");
                    }
                }
            }
        }

        // The gateway's Service is of type LoadBalancer. Without addresses to hand out it stays
        // pending, and the install waits out its timeout.

        if (choice.IngressAndTls && !choice.WantsLoadBalancer)
        {
            problems.Add("The ingress gateway needs a load-balancer address. Give an address range, or leave ingress out.");
        }

        // Prometheus keeps its data on a claimed volume.

        if (choice.Observability && choice.Storage == BareMetalStorage.None)
        {
            problems.Add("Monitoring keeps its data on a volume. Choose where volumes are kept, or leave monitoring out.");
        }

        return problems;
    }

    /// <summary>
    /// The components to install, in the order they must go in: addresses and volumes first,
    /// then the things that wait for them.
    /// </summary>
    public static IReadOnlyList<BaselineStep> BuildSteps(BareMetalEssentials choice)
    {
        List<BaselineStep> steps = [];

        // The load balancer, then the addresses it may hand out. The pool is its own component
        // because it is a resource MetalLB reads, and can only be applied once MetalLB is there.

        if (choice.WantsLoadBalancer)
        {
            Dictionary<string, string> speaker = new()
            {
                ["announce-from-control-planes"] = choice.AnnounceFromControlPlanes ? "true" : "false"
            };

            steps.Add(new BaselineStep("metallb", Parameters: speaker));
            steps.Add(new BaselineStep(
                "metallb-address-pool",
                Parameters: new Dictionary<string, string> { ["addresses"] = Tidy(choice.AddressRange!) }));
        }

        // One volume provider. Both make themselves the default storage class, so never both.

        if (choice.Storage == BareMetalStorage.LocalVolumes)
        {
            steps.Add(new BaselineStep("local-path-provisioner"));
        }

        if (choice.Storage == BareMetalStorage.Replicated)
        {
            Dictionary<string, string> volumes = new() { ["replica-count"] = choice.VolumeCopies.ToString() };

            if (!string.IsNullOrWhiteSpace(choice.VolumeDirectory))
            {
                volumes["data-path"] = choice.VolumeDirectory;
            }

            steps.Add(new BaselineStep("longhorn", Parameters: volumes));
        }

        // From here on, the same components a cloud cluster gets.

        if (choice.IngressAndTls)
        {
            steps.Add(new BaselineStep("cert-manager"));
            steps.Add(new BaselineStep("traefik"));
        }

        if (choice.Observability)
        {
            steps.Add(new BaselineStep("kube-prometheus-stack"));
        }

        if (choice.SelfHealing)
        {
            steps.Add(new BaselineStep("entkube-selfheal"));
        }

        return steps;
    }

    /// <summary>
    /// Reads a range written as first-last or as a CIDR block into its first and last address.
    /// IPv4 only: the pool is announced by ARP.
    /// </summary>
    public static bool TryReadRange(string text, out IPAddress? first, out IPAddress? last)
    {
        first = null;
        last = null;

        string tidy = Tidy(text);

        // A CIDR block: the base address and how many leading bits are fixed.

        if (tidy.Contains('/'))
        {
            string[] parts = tidy.Split('/');

            if (parts.Length != 2 || !TryReadIPv4(parts[0], out IPAddress? block)
                || !int.TryParse(parts[1], out int prefix) || prefix < 0 || prefix > 32)
            {
                return false;
            }

            uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
            uint start = Number(block!) & mask;

            first = FromNumber(start);
            last = FromNumber(start | ~mask);
            return true;
        }

        // first-last.

        string[] ends = tidy.Split('-');

        if (ends.Length != 2 || !TryReadIPv4(ends[0], out first) || !TryReadIPv4(ends[1], out last))
        {
            first = null;
            last = null;
            return false;
        }

        if (Number(first!) > Number(last!))
        {
            first = null;
            last = null;
            return false;
        }

        return true;
    }

    private static bool Contains(IPAddress first, IPAddress last, IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork
        && Number(address) >= Number(first)
        && Number(address) <= Number(last);

    private static bool TryReadIPv4(string text, out IPAddress? address) =>
        IPAddress.TryParse(text, out address)
        && address.AddressFamily == AddressFamily.InterNetwork
        // "10.1" parses as an address (10.0.0.1). Nobody types a range that way on purpose.
        && text.Count(c => c == '.') == 3;

    private static string Tidy(string text) => text.Replace(" ", "").Trim();

    private static uint Number(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();

        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static IPAddress FromNumber(uint number) =>
        new([(byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number]);
}

/// <summary>
/// What a new cluster on its own machines is given without the operator having to come back
/// for it: addresses for its Services and somewhere to keep volumes.
///
/// A cloud provider's cluster arrives with both. Here the operator is asked once, when the
/// cluster is created, for the one thing nobody can guess (which addresses on their network are
/// free) and EntKube chooses the rest.
/// </summary>
public static class BareMetalPlan
{
    /// <summary>
    /// The Talos release EntKube installs machines with. It is the release of the
    /// <c>talosctl</c> in EntKube's own image, which is what produces the machines' configuration.
    /// </summary>
    public const string TalosVersion = "v1.14.7";

    /// <summary>
    /// The image factory's name for "stock Talos with nothing added". It is what
    /// <c>talosctl</c> itself names when no image is given.
    /// </summary>
    public const string StockTalosSchematic = "376567988ad370138ad8b2698212367b8edcb69b5fd68c80be1f2ec7d603b4ba";

    /// <summary>
    /// The image factory's name for "stock Talos plus the iscsi-tools and util-linux-tools
    /// extensions". The factory derives it from that list and gives the same answer every time,
    /// so it is written down here and no machine has to ask.
    /// </summary>
    public const string ReplicatedVolumesSchematic = "613e1592b2da41ae5e265e8789429f22e121aab91cb4deb6bc3c0b6262961245";

    /// <summary>
    /// The installer image for a Talos machine that keeps replicated volumes. Stock Talos has no
    /// iSCSI and no package manager to add it with, so it has to be in what the machine is
    /// installed from. A site that cannot reach the factory gives its own image instead.
    /// </summary>
    public const string TalosImageForReplicatedVolumes =
        "factory.talos.dev/metal-installer/" + ReplicatedVolumesSchematic + ":" + TalosVersion;

    /// <summary>
    /// What announces a kubeadm cluster's shared API address: kube-vip, run by the kubelet of
    /// every control plane. Talos needs nothing of the kind, it has this built in. Named by
    /// version, so every control plane of every cluster runs the one that was tested.
    /// </summary>
    public const string KubeVipImage = "ghcr.io/kube-vip/kube-vip:v1.3.2";

    /// <summary>
    /// Should the control planes share the API address, when the operator left it to EntKube?
    /// Yes when the address is a plain IP address that is not the first machine's own: then it
    /// is an address set aside for the cluster, and somebody has to answer on it. A name is
    /// answered by whatever the site's DNS points at, and the first machine's own address is
    /// answered by that machine.
    /// </summary>
    public static bool SuggestsSharedApiAddress(string endpoint, string firstMachineAddress) =>
        WhyNotShareable(endpoint, firstMachineAddress) is null;

    /// <summary>
    /// Why the control planes cannot share this API address, or null when they can. Checked
    /// before the first machine is touched.
    /// </summary>
    public static string? WhyNotShareable(string endpoint, string firstMachineAddress)
    {
        string? host = Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? api) ? api.Host : null;

        // Machines take an address over from each other by announcing it on their network.
        // That works for an address, not for a name.

        if (host is null || !KubeadmScripts.IsAddress(host) || host.Contains(':'))
        {
            return "The control planes can only share an IPv4 address, like https://10.0.0.10:6443. A name is answered by whatever your DNS points it at: choose that the address is answered by something of your own.";
        }

        // Whichever control plane holds the address answers with its own API server, and
        // that listens where Kubernetes always does.

        if (api!.Port != 6443)
        {
            return $"The control planes answer on port 6443, so an address they share has to be written as https://{host}:6443.";
        }

        if (host == firstMachineAddress.Trim())
        {
            return $"{host} is the first machine's own address, so the control planes cannot share it: it would go when that machine goes. Give a free address on the same network, or choose that the address is the machine's own.";
        }

        return null;
    }

    /// <summary>
    /// The volumes EntKube suggests for a new cluster. A cluster meant to have three control
    /// planes is meant to lose a machine and carry on, so its volumes are copied across
    /// machines. A cluster of one keeps them on the machine: there is nowhere to copy them to.
    /// </summary>
    public static BareMetalStorage SuggestedVolumes(int intendedControlPlanes) =>
        intendedControlPlanes >= 3 ? BareMetalStorage.Replicated : BareMetalStorage.LocalVolumes;

    /// <summary>
    /// What is wrong with a plan, checked before the first machine is touched. Only the
    /// addresses can be wrong: a range nobody can read, or one that includes an address the
    /// cluster itself is about to answer on.
    /// </summary>
    public static IReadOnlyList<string> Problems(string? serviceAddresses, BareMetalStorage volumes, IEnumerable<string> addressesInUse)
    {
        if (string.IsNullOrWhiteSpace(serviceAddresses))
        {
            return [];
        }

        return BareMetalBaseline.Problems(Essentials(serviceAddresses, volumes, announceFromControlPlanes: false), addressesInUse);
    }

    /// <summary>
    /// The plan as something the installer understands: the load balancer and the volumes, and
    /// none of the extras. Ingress, monitoring and the rest stay a choice the operator makes.
    /// </summary>
    public static BareMetalEssentials Essentials(
        string? serviceAddresses, BareMetalStorage volumes, bool announceFromControlPlanes, string? volumeDirectory = null) =>
        new BareMetalEssentials(
            AddressRange: string.IsNullOrWhiteSpace(serviceAddresses) ? null : serviceAddresses,
            Storage: volumes,
            IngressAndTls: false,
            Observability: false,
            SelfHealing: false,
            AnnounceFromControlPlanes: announceFromControlPlanes,
            VolumeDirectory: volumeDirectory);
}
