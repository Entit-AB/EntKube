using System.Net;
using System.Net.Sockets;

namespace EntKube.Web.Services.BareMetal;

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
public sealed record BareMetalEssentials(
    string? AddressRange,
    BareMetalStorage Storage,
    bool IngressAndTls,
    bool Observability,
    bool SelfHealing,
    bool AnnounceFromControlPlanes = false,
    int VolumeCopies = 3)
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
            steps.Add(new BaselineStep(
                "longhorn",
                Parameters: new Dictionary<string, string> { ["replica-count"] = choice.VolumeCopies.ToString() }));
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
