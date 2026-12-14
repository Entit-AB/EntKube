using System.Net;
using System.Text.Json;

namespace EntKube.Web.Services.BareMetal;

/// <summary>A seat in etcd as <c>talosctl etcd members</c> lists it, before we know whether its machine answers.</summary>
public sealed record TalosEtcdSeat(string Id, string Hostname, string Address, bool IsLearner);

/// <summary>Where a Talos machine is in its life, in the terms EntKube cares about.</summary>
public enum TalosMachineStage
{
    /// <summary>We could not tell: the machine did not answer, or said something we do not know.</summary>
    Unknown,

    /// <summary>Booted from the Talos image and waiting to be told what it is.</summary>
    WaitingForConfiguration,

    /// <summary>Has its configuration and is installing, booting or starting its services.</summary>
    Starting,

    /// <summary>Up, and everything Talos expects of it is running.</summary>
    Running
}

/// <summary>
/// The words EntKube says to <c>talosctl</c>, and how it reads the replies.
///
/// EntKube does not write Talos machine configuration itself. The format is more than a
/// dozen documents and moves between releases, so the tool that ships with each Talos
/// version produces it. This class only builds argument lists and reads output; it runs
/// nothing, which is what lets every line of it be tested without a machine.
///
/// Secrets never appear in an argument list. They are written to owner-only files and the
/// arguments carry the paths.
/// </summary>
public static class TalosCommands
{
    // ──────── Producing a cluster's secrets and configuration ────────

    /// <summary>Create the bundle of certificates and tokens a new cluster is built from.</summary>
    public static IReadOnlyList<string> GenerateSecrets(string secretsFile) =>
        ["gen", "secrets", "--output-file", secretsFile, "--force"];

    /// <summary>
    /// Removes the two things that keep ordinary work off a control-plane machine. Written for
    /// Talos 1.14, where they live in the node's own document; the cluster-wide
    /// <c>allowSchedulingOnControlPlanes</c> is refused when that document is present.
    /// </summary>
    public const string ControlPlanesRunWorkloadsPatch =
        """{"apiVersion":"v1alpha1","kind":"KubeNodeConfig","taints":{"node-role.kubernetes.io/control-plane":{"$patch":"delete"}},"labels":{"node.kubernetes.io/exclude-from-external-load-balancers":{"$patch":"delete"}}}""";

    /// <summary>
    /// Gives every machine a directory for replicated volumes that the kubelet can see. On Talos
    /// the kubelet runs in a container of its own and sees only what Talos hands it; a "user
    /// volume" of the directory kind is a directory under <c>/var/mnt</c> that it does see.
    ///
    /// Written for Talos 1.14. The older way, <c>machine.kubelet.extraMounts</c>, is refused there
    /// ("kubelet config is already set"), and the kubelet's own document has no field for mounts.
    /// </summary>
    public const string ReplicatedVolumesPatch =
        """{"apiVersion":"v1alpha1","kind":"UserVolumeConfig","name":"longhorn","volumeType":"directory"}""";

    /// <summary>Where that directory is on the machine. Longhorn is told to keep its copies here.</summary>
    public const string ReplicatedVolumesDirectory = "/var/mnt/longhorn";

    /// <summary>
    /// Tells one control plane to take part in answering on the cluster's shared API address.
    /// The control planes agree among themselves, through etcd, which one of them holds the
    /// address; when that machine goes, another takes it over. Nothing else has to be installed.
    ///
    /// The address is put on one network card, and cards are named differently from machine to
    /// machine, so this is written for each machine with the card it was seen to have.
    ///
    /// Written for Talos 1.14, where this is a document of its own (<c>Layer2VIPConfig</c>).
    /// </summary>
    public static string SharedApiAddressPatch(string sharedAddress, string networkCard)
    {
        // Both values end up in a machine's configuration, so neither is taken on trust.

        if (!IPAddress.TryParse(sharedAddress, out IPAddress? parsed) || parsed.ToString() != sharedAddress)
        {
            throw new ArgumentException($"“{sharedAddress}” is not an IP address.", nameof(sharedAddress));
        }

        if (networkCard.Length == 0 || networkCard.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':')))
        {
            throw new ArgumentException($"“{networkCard}” is not the name of a network card.", nameof(networkCard));
        }

        return $$"""{"apiVersion":"v1alpha1","kind":"Layer2VIPConfig","name":"{{sharedAddress}}","link":"{{networkCard}}"}""";
    }

    /// <summary>
    /// What makes a worker's kubelet write this name on its node when it registers. The
    /// cluster's autoscaler tells machines apart by it.
    ///
    /// It is a patch to the kubelet's own document. Talos 1.14 writes the kubelet's settings
    /// there, and a machine refuses a configuration that also has them in the older place
    /// (<c>.machine.kubelet</c>): "kubelet config is already set in v1alpha1 config". talosctl
    /// itself accepts both, so only a machine shows the difference.
    /// </summary>
    public static string ProviderIdPatch(string providerId) =>
        """{"apiVersion":"v1alpha1","kind":"KubeletConfig","extraArgs":{"provider-id":"PROVIDER-ID"}}""".Replace("PROVIDER-ID", providerId);

    /// <summary>
    /// Turn a cluster's secrets into the configuration for its control planes and workers,
    /// plus the credentials EntKube itself uses to talk to the machines afterwards.
    /// </summary>
    public static IReadOnlyList<string> GenerateConfig(
        string clusterName, string endpoint, string secretsFile, string outputDirectory,
        string? kubernetesVersion, string? installDisk, IReadOnlyList<string> registryMirrors,
        string? installImage = null, bool workloadsOnControlPlanes = false, bool replicatedVolumes = false,
        string? workerPatch = null)
    {
        List<string> arguments =
        [
            "gen", "config", clusterName, endpoint,
            "--with-secrets", secretsFile,

            // By default every node registers with Sidero's public discovery service.
            // A closed site cannot reach it and others will not want it; the machines
            // find each other through the cluster's own API instead.
            "--with-cluster-discovery=false",

            // The comments and examples treble the size of what we keep in memory and add nothing.
            "--with-docs=false",
            "--with-examples=false",
            "--output", outputDirectory,
            "--force",
        ];

        if (!string.IsNullOrWhiteSpace(kubernetesVersion))
        {
            arguments.AddRange(["--kubernetes-version", kubernetesVersion]);
        }

        if (!string.IsNullOrWhiteSpace(installDisk))
        {
            arguments.AddRange(["--install-disk", installDisk]);
        }

        // An image the operator built with extra system extensions in it. Talos has no package
        // manager, so anything the operating system must carry is chosen here, at install.

        if (!string.IsNullOrWhiteSpace(installImage))
        {
            arguments.AddRange(["--install-image", installImage]);
        }

        // A small cluster has no machines to spare for a control plane that runs nothing else.
        // Taking away the taint lets ordinary pods land there; taking away the label lets the
        // machines answer for load-balancer addresses like any other.

        if (workloadsOnControlPlanes)
        {
            arguments.AddRange(["--config-patch-control-plane", ControlPlanesRunWorkloadsPatch]);
        }

        // Replicated volumes live where the workloads are, which can be any machine: the mount
        // goes to control planes and workers alike.

        if (replicatedVolumes)
        {
            arguments.AddRange(["--config-patch", ReplicatedVolumesPatch]);
        }

        // Something only this one worker's configuration is to say, such as the name its node
        // carries towards the autoscaler.

        if (!string.IsNullOrWhiteSpace(workerPatch))
        {
            arguments.AddRange(["--config-patch-worker", workerPatch]);
        }

        // Each mirror sends pulls for one public registry through another address,
        // which is how nodes on a closed network reach the image cache.

        foreach (string mirror in registryMirrors)
        {
            arguments.AddRange(["--registry-mirror", mirror]);
        }

        return arguments;
    }

    // ──────── Talking to a machine that has no configuration yet ────────

    /// <summary>
    /// Hand a configuration to a machine that is waiting for one. Such a machine accepts a
    /// configuration from anyone who can reach it, so when the operator has read the
    /// fingerprint off its console we insist the machine we reach is that one.
    /// </summary>
    /// <param name="patches">Additions that are this machine's alone, on top of what every machine of its role gets.</param>
    public static IReadOnlyList<string> ApplyToWaitingMachine(string address, string configFile, string? fingerprint, IReadOnlyList<string>? patches = null)
    {
        List<string> arguments = ["apply-config", "--insecure", "--nodes", address, "--endpoints", address, "--file", configFile];

        foreach (string patch in patches ?? [])
        {
            arguments.AddRange(["--config-patch", patch]);
        }

        if (!string.IsNullOrWhiteSpace(fingerprint))
        {
            arguments.AddRange(["--cert-fingerprint", fingerprint]);
        }

        return arguments;
    }

    /// <summary>Ask a machine without configuration what stage it is in.</summary>
    public static IReadOnlyList<string> StageOfWaitingMachine(string address) =>
        ["get", "machinestatus", "--insecure", "--nodes", address, "--endpoints", address, "--output", "json"];

    /// <summary>Ask a machine without configuration which addresses it has, and on which network cards.</summary>
    public static IReadOnlyList<string> AddressesOfWaitingMachine(string address) =>
        ["get", "addresses", "--insecure", "--nodes", address, "--endpoints", address, "--output", "json"];

    // ──────── Talking to a machine that belongs to a cluster ────────

    /// <summary>Ask an enrolled machine what stage it is in.</summary>
    public static IReadOnlyList<string> StageOfMachine(string talosconfig, string endpoint, string address) =>
        [.. Enrolled(talosconfig, endpoint, address), "get", "machinestatus", "--output", "json"];

    /// <summary>Start etcd on the very first control plane. Run once per cluster, never on a joiner.</summary>
    public static IReadOnlyList<string> Bootstrap(string talosconfig, string address) =>
        [.. Enrolled(talosconfig, address, address), "bootstrap"];

    /// <summary>
    /// Start etcd on an empty control plane from a snapshot instead of from nothing. This is
    /// how a cluster that lost its control plane comes back: one member, holding the snapshot's data.
    /// </summary>
    public static IReadOnlyList<string> BootstrapFromSnapshot(string talosconfig, string address, string snapshotFile) =>
        [.. Enrolled(talosconfig, address, address), "bootstrap", "--recover-from", snapshotFile];

    /// <summary>List who holds a seat in etcd.</summary>
    public static IReadOnlyList<string> EtcdMembers(string talosconfig, string address) =>
        [.. Enrolled(talosconfig, address, address), "etcd", "members"];

    /// <summary>Ask each control plane how its own etcd is doing. A machine that is gone simply does not answer.</summary>
    public static IReadOnlyList<string> EtcdStatus(string talosconfig, string endpoint, IReadOnlyList<string> addresses) =>
        [.. Enrolled(talosconfig, endpoint, string.Join(",", addresses)), "etcd", "status"];

    /// <summary>Take a member's seat away. Asked of a healthy machine, about another one.</summary>
    public static IReadOnlyList<string> EtcdRemoveMember(string talosconfig, string address, string memberId) =>
        [.. Enrolled(talosconfig, address, address), "etcd", "remove-member", memberId];

    /// <summary>
    /// Ask a healthy control plane to give up its own seat. It hands over leadership first if
    /// it has it, which is why a living machine is asked to leave rather than removed by another.
    /// </summary>
    public static IReadOnlyList<string> EtcdLeave(string talosconfig, string address) =>
        [.. Enrolled(talosconfig, address, address), "etcd", "leave"];

    /// <summary>Have a healthy control plane write a copy of etcd's database to a file here.</summary>
    public static IReadOnlyList<string> EtcdSnapshot(string talosconfig, string address, string snapshotFile) =>
        [.. Enrolled(talosconfig, address, address), "etcd", "snapshot", snapshotFile];

    /// <summary>Fetch the administrator's kubeconfig for the cluster.</summary>
    public static IReadOnlyList<string> FetchKubeconfig(string talosconfig, string address, string kubeconfigFile) =>
        [.. Enrolled(talosconfig, address, address), "kubeconfig", kubeconfigFile, "--force", "--merge=false"];

    /// <summary>Where a machine keeps the certificate its kubelet answers with. The key beside it is never read.</summary>
    public const string KubeletCertificateFile = "/var/lib/kubelet/pki/kubelet.crt";

    /// <summary>
    /// Read the certificate a machine's kubelet answers with. Asked of the machine itself, so
    /// that a worker can be read while a control plane is away.
    /// </summary>
    public static IReadOnlyList<string> ReadKubeletCertificate(string talosconfig, string address) =>
        [.. Enrolled(talosconfig, address, address), "read", KubeletCertificateFile];

    /// <summary>
    /// Where a machine says which start this is. Linux makes up a new value every time it
    /// starts, so two different answers mean the machine has restarted in between.
    /// </summary>
    public const string BootIdFile = "/proc/sys/kernel/random/boot_id";

    /// <summary>Ask a machine which start this is.</summary>
    public static IReadOnlyList<string> ReadBootId(string talosconfig, string address) =>
        [.. Enrolled(talosconfig, address, address), "read", BootIdFile];

    /// <summary>
    /// Tell a machine to restart. It keeps its disks, its configuration and its place in the
    /// cluster. Asked of the machine itself, so that it can be restarted while others are away.
    ///
    /// We do not wait here. talosctl would follow the machine's console for as long as it
    /// takes; EntKube watches the machine come back in its own way and says what it saw.
    /// </summary>
    public static IReadOnlyList<string> Reboot(string talosconfig, string address) =>
        [.. Enrolled(talosconfig, address, address), "reboot", "--wait=false"];

    /// <summary>Ask a machine which Talos release it runs.</summary>
    public static IReadOnlyList<string> ReadVersion(string talosconfig, string address) =>
        [.. Enrolled(talosconfig, address, address), "get", "version", "--output", "json"];

    /// <summary>
    /// Tell a machine to install another Talos release from an image and restart into it.
    /// It keeps its disks, its configuration and its place in the cluster, and it keeps the
    /// release it had beside the new one: Talos goes back to it when the new one does not start.
    ///
    /// "--drain=false": Talos would close the machine's node and move the work off it by
    /// itself, and open the node afterwards whoever had closed it. EntKube has moved the work
    /// already, the same way as before a restart, or was told not to.
    ///
    /// Here we do wait, unlike for a restart: talosctl follows the machine until it is back,
    /// and when the image cannot be fetched it says so at once and the machine is untouched.
    /// That reason is worth more to the operator than "it has not come back".
    /// </summary>
    public static IReadOnlyList<string> Upgrade(string talosconfig, string address, string image) =>
        [.. Enrolled(talosconfig, address, address), "upgrade", "--image", image, "--drain=false", "--progress", "plain", "--timeout", "20m0s"];

    /// <summary>
    /// Upgrade Kubernetes on the whole cluster, asked of one control plane. talosctl does it
    /// all from here: it fetches the new images onto every machine first, then takes the
    /// API server, the controller manager and the scheduler of one control plane at a time,
    /// then the kubelet of every machine. No machine is restarted. With
    /// <paramref name="onlyLook"/> it checks that the step is one it can take and changes
    /// nothing.
    /// </summary>
    public static IReadOnlyList<string> UpgradeKubernetes(string talosconfig, string address, string to, bool onlyLook)
    {
        if (!KubeadmScripts.IsVersion(to))
        {
            throw new ArgumentException($"“{to}” is not a Kubernetes version like 1.37.3.");
        }

        return onlyLook
            ? [.. Enrolled(talosconfig, address, address), "upgrade-k8s", "--to", to, "--dry-run"]
            : [.. Enrolled(talosconfig, address, address), "upgrade-k8s", "--to", to];
    }

    /// <summary>
    /// Wipe a machine and send it back to waiting for a configuration. A graceful reset
    /// drains the node and, on a control plane, gives up its etcd seat first.
    ///
    /// We do not wait for the machine to restart. talosctl would, for up to half an hour,
    /// and a machine that is switched off afterwards never comes back. What EntKube needs
    /// to know is whether the seat in etcd is gone, and it looks at that itself.
    /// </summary>
    public static IReadOnlyList<string> Reset(string talosconfig, string endpoint, string address, bool graceful) =>
        [.. Enrolled(talosconfig, endpoint, address), "reset", $"--graceful={(graceful ? "true" : "false")}", "--reboot", "--wait=false"];

    private static List<string> Enrolled(string talosconfig, string endpoint, string nodes) =>
        ["--talosconfig", talosconfig, "--endpoints", endpoint, "--nodes", nodes];

    // ──────── Reading the replies ────────

    /// <summary>
    /// Read the member table. talosctl prints fixed-width columns and leaves some blank for a
    /// machine that is still joining, so we cut each row at the positions of the headings
    /// rather than at whitespace; otherwise a blank name would shift every later column.
    /// </summary>
    public static IReadOnlyList<TalosEtcdSeat> ParseEtcdMembers(string output)
    {
        List<TalosEtcdSeat> seats = [];

        foreach (Dictionary<string, string> row in ReadTable(output, ["NODE", "ID", "HOSTNAME", "PEER URLS", "CLIENT URLS", "LEARNER"]))
        {
            // The peer address is the member's own machine. The NODE column is only who we asked.

            string address = Uri.TryCreate(row["PEER URLS"].Split(',')[0], UriKind.Absolute, out Uri? peer) ? peer.Host : "";

            seats.Add(new TalosEtcdSeat(row["ID"], row["HOSTNAME"], address, row["LEARNER"] == "true"));
        }

        return seats;
    }

    /// <summary>
    /// Read the status table and return the machines whose etcd is serving: they answered,
    /// reported no error, and know who the leader is.
    /// </summary>
    public static IReadOnlySet<string> ParseHealthyAddresses(string output)
    {
        HashSet<string> healthy = [];

        foreach (Dictionary<string, string> row in ReadTable(output, ["NODE", "MEMBER", "LEADER", "ERRORS"]))
        {
            bool hasLeader = row["LEADER"].Trim('0').Length > 0;

            if (row["ERRORS"].Length == 0 && hasLeader)
            {
                healthy.Add(row["NODE"]);
            }
        }

        return healthy;
    }

    /// <summary>Put the two answers together: every seat, and whether the machine behind it is serving.</summary>
    public static IReadOnlyList<EtcdMember> Observe(IReadOnlyList<TalosEtcdSeat> seats, IReadOnlySet<string> healthyAddresses) =>
        seats.Select(s => new EtcdMember(s.Id, s.Hostname, s.Address, s.IsLearner, healthyAddresses.Contains(s.Address))).ToList();

    /// <summary>
    /// Read which Talos release a machine says it runs, e.g. <c>v1.14.6</c>. talosctl prints
    /// a warning first when it is newer than the machine, so the answer is read from where
    /// it begins. Null when the machine did not answer with a release.
    /// </summary>
    public static string? ParseVersion(string output)
    {
        int begins = output.IndexOf('{');

        if (begins < 0)
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(output[begins..]);
            string? version = document.RootElement.GetProperty("spec").GetProperty("version").GetString();

            return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Not an answer at all: an error message, or something cut short.
            return null;
        }
    }

    /// <summary>Read the stage a machine reports about itself.</summary>
    public static TalosMachineStage ParseMachineStage(string output)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(output);
            JsonElement spec = document.RootElement.GetProperty("spec");
            string stage = spec.GetProperty("stage").GetString() ?? "";
            bool ready = spec.GetProperty("status").GetProperty("ready").GetBoolean();

            return stage switch
            {
                "maintenance" => TalosMachineStage.WaitingForConfiguration,
                "installing" or "booting" or "upgrading" or "rebooting" => TalosMachineStage.Starting,
                "running" => ready ? TalosMachineStage.Running : TalosMachineStage.Starting,
                _ => TalosMachineStage.Unknown
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Not an answer at all: an error message, or nothing.
            return TalosMachineStage.Unknown;
        }
    }

    /// <summary>
    /// Read which network card holds an address, from what a machine said about its addresses.
    /// talosctl prints one JSON document per address, one after the other. Null when the
    /// machine did not list the address, or did not answer in JSON at all.
    /// </summary>
    public static string? ParseNetworkCardHolding(string output, string address)
    {
        try
        {
            Utf8JsonReader reader = new Utf8JsonReader(
                System.Text.Encoding.UTF8.GetBytes(output),
                new JsonReaderOptions { AllowMultipleValues = true });

            while (reader.Read())
            {
                using JsonDocument document = JsonDocument.ParseValue(ref reader);

                bool described = document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("spec", out JsonElement spec)
                    && spec.TryGetProperty("address", out JsonElement held)
                    && spec.TryGetProperty("linkName", out JsonElement card)
                    && held.ValueKind == JsonValueKind.String
                    && card.ValueKind == JsonValueKind.String;

                if (!described)
                {
                    continue;
                }

                // An address is listed with the size of its network, like 10.0.0.21/24.

                JsonElement about = document.RootElement.GetProperty("spec");
                string listed = about.GetProperty("address").GetString()!.Split('/')[0];

                if (listed == address)
                {
                    return about.GetProperty("linkName").GetString();
                }
            }
        }
        catch (JsonException)
        {
            // An error message, or nothing: the caller says what that means for the operator.
        }

        return null;
    }

    /// <summary>
    /// Cut a fixed-width table into rows keyed by heading. Only the headings asked for are
    /// returned; each column runs from its heading to the start of the next heading in the table.
    /// </summary>
    private static IEnumerable<Dictionary<string, string>> ReadTable(string output, string[] wanted)
    {
        string[] lines = output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToArray();

        if (lines.Length < 2)
        {
            yield break;
        }

        // Headings are separated by at least two spaces; a single space is part of a heading ("PEER URLS").

        string header = lines[0];
        List<(string Name, int Start)> columns = [];
        int position = 0;

        while (position < header.Length)
        {
            if (header[position] == ' ')
            {
                position++;
                continue;
            }

            int end = header.IndexOf("  ", position, StringComparison.Ordinal);
            end = end < 0 ? header.Length : end;
            columns.Add((header[position..end].Trim(), position));
            position = end;
        }

        if (wanted.Any(w => columns.All(c => c.Name != w)))
        {
            yield break;
        }

        foreach (string line in lines.Skip(1))
        {
            Dictionary<string, string> row = [];

            for (int i = 0; i < columns.Count; i++)
            {
                int start = columns[i].Start;
                int stop = i + 1 < columns.Count ? columns[i + 1].Start : line.Length;
                string value = start >= line.Length ? "" : line[start..Math.Min(stop, line.Length)].Trim();
                row[columns[i].Name] = value;
            }

            yield return row;
        }
    }
}
