using EntKube.Web.Services.BareMetal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// EntKube drives Talos through <c>talosctl</c>. These tests pin the commands it issues and
/// how it reads the answers. The sample outputs were captured from Talos 1.14.7.
/// </summary>
public class TalosCommandsTests
{
    // ──────── Reading etcd's member list ────────

    private const string ThreeMembers = """
        NODE       ID                 HOSTNAME   PEER URLS               CLIENT URLS             LEARNER
        10.5.0.2   3480a96ed6c55d15   ek-m3      https://10.5.0.4:2380   https://10.5.0.4:2379   false
        10.5.0.2   c3d3020cf75b8728   ek-m1      https://10.5.0.2:2380   https://10.5.0.2:2379   false
        10.5.0.2   da3ebb224408e6f8   ek-m2      https://10.5.0.3:2380   https://10.5.0.3:2379   false
        """;

    // A machine that was added a moment ago: it has a seat but no name and no client address yet.
    private const string OneStillJoining = """
        NODE       ID                 HOSTNAME                  PEER URLS               CLIENT URLS             LEARNER
        10.5.0.2   15ef8a1a4a6599cd                             https://10.5.0.5:2380                           true
        10.5.0.2   c3d3020cf75b8728   ek-talos-controlplane-1   https://10.5.0.2:2380   https://10.5.0.2:2379   false
        """;

    [Fact]
    public void ReadKubeletCertificate_AsksTheMachineItselfForTheCertificateAndNotTheKey()
    {
        // Act
        IReadOnlyList<string> arguments = TalosCommands.ReadKubeletCertificate("/work/talosconfig", "10.0.0.31");

        // Assert
        arguments.Should().Equal(
            "--talosconfig", "/work/talosconfig", "--endpoints", "10.0.0.31", "--nodes", "10.0.0.31",
            "read", "/var/lib/kubelet/pki/kubelet.crt");
    }

    [Fact]
    public void Reboot_TellsTheOneMachineAndDoesNotWaitForIt()
    {
        // Act — talosctl would wait by itself; EntKube watches the machine come back in its own way.
        IReadOnlyList<string> arguments = TalosCommands.Reboot("/work/talosconfig", "10.0.0.31");

        // Assert
        arguments.Should().Equal(
            "--talosconfig", "/work/talosconfig", "--endpoints", "10.0.0.31", "--nodes", "10.0.0.31",
            "reboot", "--wait=false");
    }

    [Fact]
    public void UpgradeKubernetes_AsksOneControlPlaneToTakeTheWholeClusterToTheRelease()
    {
        // Act
        IReadOnlyList<string> arguments = TalosCommands.UpgradeKubernetes("/work/talosconfig", "10.0.0.21", "1.37.3", onlyLook: false);

        // Assert
        arguments.Should().Equal(
            "--talosconfig", "/work/talosconfig", "--endpoints", "10.0.0.21", "--nodes", "10.0.0.21",
            "upgrade-k8s", "--to", "1.37.3");
    }

    [Fact]
    public void UpgradeKubernetes_OnlyLooking_ChangesNothing()
    {
        // Act
        IReadOnlyList<string> arguments = TalosCommands.UpgradeKubernetes("/work/talosconfig", "10.0.0.21", "1.37.3", onlyLook: true);

        // Assert
        arguments.Should().EndWith(["upgrade-k8s", "--to", "1.37.3", "--dry-run"]);
    }

    [Theory]
    [InlineData("v1.37.3")]
    [InlineData("1.37.3 --from 1.0.0")]
    public void UpgradeKubernetes_RefusesAReleaseThatIsNotOne(string release)
    {
        FluentActions.Invoking(() => TalosCommands.UpgradeKubernetes("/work/talosconfig", "10.0.0.21", release, onlyLook: true)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ReadVersion_AsksTheMachineItselfWhichTalosItRuns()
    {
        // Act
        IReadOnlyList<string> arguments = TalosCommands.ReadVersion("/work/talosconfig", "10.0.0.31");

        // Assert
        arguments.Should().Equal(
            "--talosconfig", "/work/talosconfig", "--endpoints", "10.0.0.31", "--nodes", "10.0.0.31",
            "get", "version", "--output", "json");
    }

    [Fact]
    public void ParseVersion_ReadsTheReleaseTheMachineSaysItRuns()
    {
        // Arrange — as a machine installed with v1.14.6 answered.
        const string answer = """
            {
                "metadata": { "id": "version", "namespace": "runtime", "type": "Versions.runtime.talos.dev" },
                "node": "10.9.0.12",
                "spec": {
                    "name": "Talos",
                    "version": "v1.14.6"
                }
            }
            """;

        // Act & Assert
        TalosCommands.ParseVersion(answer).Should().Be("v1.14.6");
    }

    [Fact]
    public void ParseVersion_SkipsAWarningPrintedBeforeTheAnswer()
    {
        // Arrange — talosctl says this when it is newer than the machine it talks to.
        const string answer = "WARNING: 10.9.0.12: server version 1.14.6 is older than client version 1.14.7\n"
            + """{ "node": "10.9.0.12", "spec": { "name": "Talos", "version": "v1.14.6" } }""";

        // Act & Assert
        TalosCommands.ParseVersion(answer).Should().Be("v1.14.6");
    }

    [Theory]
    [InlineData("")]
    [InlineData("rpc error: code = Unavailable desc = connection refused")]
    [InlineData("""{ "spec": { "name": "Talos" } }""")]
    [InlineData("""{ "spec": { "version": "" } }""")]
    public void ParseVersion_OfSomethingThatIsNoAnswer_IsNothing(string answer)
    {
        // Act & Assert
        TalosCommands.ParseVersion(answer).Should().BeNull();
    }

    [Fact]
    public void Upgrade_NamesTheImage_LeavesTheMovingOfWorkToEntKube_AndWaitsForTheMachine()
    {
        // Act
        IReadOnlyList<string> arguments = TalosCommands.Upgrade("/work/talosconfig", "10.0.0.31", "factory.talos.dev/metal-installer/abc:v1.14.7");

        // Assert — "--drain=false": EntKube has moved the work already, or was told not to.
        // talosctl waits by itself until the machine is back, and says why when it is not.
        arguments.Should().Equal(
            "--talosconfig", "/work/talosconfig", "--endpoints", "10.0.0.31", "--nodes", "10.0.0.31",
            "upgrade", "--image", "factory.talos.dev/metal-installer/abc:v1.14.7", "--drain=false", "--progress", "plain", "--timeout", "20m0s");
    }

    [Fact]
    public void ReadBootId_AsksTheMachineForWhatIsNewEveryTimeItStarts()
    {
        // Act
        IReadOnlyList<string> arguments = TalosCommands.ReadBootId("/work/talosconfig", "10.0.0.31");

        // Assert
        arguments.Should().Equal(
            "--talosconfig", "/work/talosconfig", "--endpoints", "10.0.0.31", "--nodes", "10.0.0.31",
            "read", "/proc/sys/kernel/random/boot_id");
    }

    [Fact]
    public void ParseEtcdMembers_ReadsEveryMemberWithTheAddressOfItsOwnMachine()
    {
        // Act
        IReadOnlyList<TalosEtcdSeat> seats = TalosCommands.ParseEtcdMembers(ThreeMembers);

        // Assert — the address is the member's own, not the node that was asked.
        seats.Should().BeEquivalentTo(
        [
            new TalosEtcdSeat("3480a96ed6c55d15", "ek-m3", "10.5.0.4", false),
            new TalosEtcdSeat("c3d3020cf75b8728", "ek-m1", "10.5.0.2", false),
            new TalosEtcdSeat("da3ebb224408e6f8", "ek-m2", "10.5.0.3", false),
        ]);
    }

    [Fact]
    public void ParseEtcdMembers_KeepsALearnerWhoseNameIsStillBlank()
    {
        // Act
        IReadOnlyList<TalosEtcdSeat> seats = TalosCommands.ParseEtcdMembers(OneStillJoining);

        // Assert — blank columns must not shift the ones after them.
        seats.Should().HaveCount(2);
        seats[0].Should().Be(new TalosEtcdSeat("15ef8a1a4a6599cd", "", "10.5.0.5", true));
        seats[1].IsLearner.Should().BeFalse();
    }

    [Fact]
    public void ParseEtcdMembers_OfNoOutput_IsEmpty()
    {
        TalosCommands.ParseEtcdMembers("").Should().BeEmpty();
    }

    // ──────── Reading which members answer ────────

    private const string StatusAllWell = """
        NODE       MEMBER             DB SIZE   IN USE            LEADER             RAFT INDEX   RAFT TERM   RAFT APPLIED INDEX   LEARNER   PROTOCOL   STORAGE   ERRORS
        10.5.0.2   c3d3020cf75b8728   1.4 MB    1.4 MB (99.71%)   c3d3020cf75b8728   755          2           755                  false     3.7.4      3.7.0
        10.5.0.5   15ef8a1a4a6599cd   1.4 MB    1.4 MB (99.71%)   c3d3020cf75b8728   756          2           756                  false     3.7.4      3.7.0
        """;

    private const string StatusNoLeader = """
        NODE       MEMBER             DB SIZE   IN USE            LEADER             RAFT INDEX   RAFT TERM   RAFT APPLIED INDEX   LEARNER   PROTOCOL   STORAGE   ERRORS
        10.5.0.2   c3d3020cf75b8728   3.3 MB    3.3 MB (99.38%)   0000000000000000   1848         2           1848                 false     3.7.4      3.7.0     etcdserver: no leader
        """;

    [Fact]
    public void ParseHealthyAddresses_ListsTheMachinesThatAnsweredWithoutAnError()
    {
        TalosCommands.ParseHealthyAddresses(StatusAllWell).Should().BeEquivalentTo(["10.5.0.2", "10.5.0.5"]);
    }

    [Fact]
    public void ParseHealthyAddresses_DoesNotCountAMachineThatHasNoLeader()
    {
        // The machine answered, but it cannot serve: a member without a leader is not healthy.
        TalosCommands.ParseHealthyAddresses(StatusNoLeader).Should().BeEmpty();
    }

    [Fact]
    public void Observe_MarksAMemberWhoseMachineDidNotAnswerAsUnhealthy()
    {
        // Arrange — three seats, but only two machines answered the status question.
        IReadOnlyList<TalosEtcdSeat> seats = TalosCommands.ParseEtcdMembers(ThreeMembers);
        IReadOnlySet<string> answered = new HashSet<string> { "10.5.0.2", "10.5.0.3" };

        // Act
        IReadOnlyList<EtcdMember> members = TalosCommands.Observe(seats, answered);

        // Assert
        members.Single(m => m.Hostname == "ek-m3").IsHealthy.Should().BeFalse();
        members.Where(m => m.Hostname != "ek-m3").Should().OnlyContain(m => m.IsHealthy);
    }

    // ──────── Reading where a machine is in its life ────────

    [Theory]
    [InlineData("maintenance", true, TalosMachineStage.WaitingForConfiguration)]
    [InlineData("booting", false, TalosMachineStage.Starting)]
    [InlineData("installing", false, TalosMachineStage.Starting)]
    [InlineData("running", true, TalosMachineStage.Running)]
    [InlineData("running", false, TalosMachineStage.Starting)]
    [InlineData("something-new", true, TalosMachineStage.Unknown)]
    public void ParseMachineStage_ReadsTheStageTalosReports(string stage, bool ready, TalosMachineStage expected)
    {
        // Arrange
        string json = $$"""
            { "node": "10.5.0.2", "spec": { "stage": "{{stage}}", "status": { "ready": {{(ready ? "true" : "false")}}, "unmetConditions": [] } } }
            """;

        // Act / Assert
        TalosCommands.ParseMachineStage(json).Should().Be(expected);
    }

    [Fact]
    public void ParseMachineStage_OfSomethingThatIsNotAnAnswer_IsUnknown()
    {
        TalosCommands.ParseMachineStage("rpc error: connection refused").Should().Be(TalosMachineStage.Unknown);
    }

    // ──────── The commands themselves ────────

    [Fact]
    public void GenerateConfig_SwitchesPublicDiscoveryOffAndNamesTheSecretsAsAFile()
    {
        // Act
        IReadOnlyList<string> arguments = TalosCommands.GenerateConfig(
            clusterName: "prod", endpoint: "https://10.0.0.10:6443", secretsFile: "/w/secrets.yaml", outputDirectory: "/w/out",
            kubernetesVersion: "1.37.1", installDisk: "/dev/nvme0n1", registryMirrors: ["docker.io=https://cache.example.com/docker.io"]);

        // Assert — the secrets never travel on the argument list, only the path to them does.
        arguments.Should().ContainInOrder("gen", "config", "prod", "https://10.0.0.10:6443");
        arguments.Should().ContainInOrder("--with-secrets", "/w/secrets.yaml");
        arguments.Should().Contain("--with-cluster-discovery=false");
        arguments.Should().ContainInOrder("--kubernetes-version", "1.37.1");
        arguments.Should().ContainInOrder("--install-disk", "/dev/nvme0n1");
        arguments.Should().ContainInOrder("--registry-mirror", "docker.io=https://cache.example.com/docker.io");
        arguments.Should().ContainInOrder("--output", "/w/out");
    }

    [Fact]
    public void GenerateConfig_UsesTheInstallImageTheOperatorBuilt()
    {
        // A machine that needs something extra in its operating system (a storage driver's
        // kernel tools, say) is installed from an image built with it. Talos has no package
        // manager to add it afterwards.
        IReadOnlyList<string> with = TalosCommands.GenerateConfig(
            "prod", "https://10.0.0.10:6443", "/w/secrets.yaml", "/w/out", "1.37.1", null, [],
            installImage: "factory.talos.dev/metal-installer/abc123:v1.14.7");
        IReadOnlyList<string> without = TalosCommands.GenerateConfig(
            "prod", "https://10.0.0.10:6443", "/w/secrets.yaml", "/w/out", "1.37.1", null, []);

        with.Should().ContainInOrder("--install-image", "factory.talos.dev/metal-installer/abc123:v1.14.7");
        without.Should().NotContain("--install-image");
    }

    [Fact]
    public void GenerateConfig_LetsControlPlanesRunWorkloadsByTakingTheirTaintAndLabelAway()
    {
        // Talos 1.14 keeps the taint and the "keep me out of load balancing" label in the node's
        // own configuration document. The older cluster-wide switch is refused next to it
        // ("already set in v1alpha1 config"), so the two entries are removed by a patch instead.
        IReadOnlyList<string> shared = TalosCommands.GenerateConfig(
            "prod", "https://10.0.0.10:6443", "/w/secrets.yaml", "/w/out", "1.37.1", null, [],
            workloadsOnControlPlanes: true);
        IReadOnlyList<string> dedicated = TalosCommands.GenerateConfig(
            "prod", "https://10.0.0.10:6443", "/w/secrets.yaml", "/w/out", "1.37.1", null, []);

        int flag = shared.ToList().IndexOf("--config-patch-control-plane");
        flag.Should().BeGreaterThan(0);

        using System.Text.Json.JsonDocument patch = System.Text.Json.JsonDocument.Parse(shared[flag + 1]);
        patch.RootElement.GetProperty("kind").GetString().Should().Be("KubeNodeConfig");
        patch.RootElement.GetProperty("taints").GetProperty("node-role.kubernetes.io/control-plane")
            .GetProperty("$patch").GetString().Should().Be("delete");
        patch.RootElement.GetProperty("labels").GetProperty("node.kubernetes.io/exclude-from-external-load-balancers")
            .GetProperty("$patch").GetString().Should().Be("delete");

        dedicated.Should().NotContain("--config-patch-control-plane");
        shared.Should().NotContain(a => a.Contains("allowSchedulingOnControlPlanes"));
    }

    [Fact]
    public void GenerateConfig_ForReplicatedVolumes_MountsTheirDirectoryIntoTheKubeletOnEveryMachine()
    {
        // Longhorn keeps its copies in a directory on the machine and hands volumes to pods from
        // inside it. On Talos the kubelet runs in a container of its own and sees only what
        // Talos gives it, so without a directory it can see every volume would fail to attach.
        // Talos 1.14 refuses the older machine.kubelet.extraMounts; a directory user volume is its way.
        IReadOnlyList<string> replicated = TalosCommands.GenerateConfig(
            "prod", "https://10.0.0.10:6443", "/w/secrets.yaml", "/w/out", "1.37.1", null, [],
            replicatedVolumes: true);
        IReadOnlyList<string> plain = TalosCommands.GenerateConfig(
            "prod", "https://10.0.0.10:6443", "/w/secrets.yaml", "/w/out", "1.37.1", null, []);

        // Every machine, not only control planes: volumes live where the workloads are.
        int flag = replicated.ToList().IndexOf("--config-patch");
        flag.Should().BeGreaterThan(0);
        replicated[flag + 1].Should().Be(TalosCommands.ReplicatedVolumesPatch);

        using System.Text.Json.JsonDocument patch = System.Text.Json.JsonDocument.Parse(replicated[flag + 1]);
        patch.RootElement.GetProperty("kind").GetString().Should().Be("UserVolumeConfig");
        patch.RootElement.GetProperty("volumeType").GetString().Should().Be("directory");
        TalosCommands.ReplicatedVolumesDirectory.Should().Be("/var/mnt/" + patch.RootElement.GetProperty("name").GetString());
        replicated.Should().NotContain(a => a.Contains("extraMounts"));

        plain.Should().NotContain("--config-patch");
    }

    [Fact]
    public void ApplyToWaitingMachine_PinsTheMachineWhenAFingerprintIsKnown()
    {
        // Act
        IReadOnlyList<string> pinned = TalosCommands.ApplyToWaitingMachine("10.0.0.21", "/w/cp.yaml", "abc=");
        IReadOnlyList<string> unpinned = TalosCommands.ApplyToWaitingMachine("10.0.0.21", "/w/cp.yaml", null);

        // Assert
        pinned.Should().ContainInOrder("apply-config", "--insecure", "--nodes", "10.0.0.21", "--endpoints", "10.0.0.21", "--file", "/w/cp.yaml");
        pinned.Should().ContainInOrder("--cert-fingerprint", "abc=");
        unpinned.Should().NotContain("--cert-fingerprint");
    }

    [Fact]
    public void EveryCommandToAnEnrolledMachine_NamesTheCredentialsFileAndTheMachine()
    {
        // Act
        IReadOnlyList<IReadOnlyList<string>> commands =
        [
            TalosCommands.Bootstrap("/w/talosconfig", "10.0.0.21"),
            TalosCommands.EtcdMembers("/w/talosconfig", "10.0.0.21"),
            TalosCommands.EtcdStatus("/w/talosconfig", "10.0.0.21", ["10.0.0.21", "10.0.0.22"]),
            TalosCommands.EtcdRemoveMember("/w/talosconfig", "10.0.0.21", "c3d3020cf75b8728"),
            TalosCommands.FetchKubeconfig("/w/talosconfig", "10.0.0.21", "/w/kubeconfig"),
            TalosCommands.Reset("/w/talosconfig", "10.0.0.21", "10.0.0.25", graceful: true),
            TalosCommands.EtcdLeave("/w/talosconfig", "10.0.0.23"),
            TalosCommands.BootstrapFromSnapshot("/w/talosconfig", "10.0.0.21", "/w/etcd.snapshot"),
        ];

        // Assert
        commands.Should().OnlyContain(c => c.Contains("--talosconfig") && c.Contains("/w/talosconfig") && c.Contains("--endpoints"));
        commands[2].Should().ContainInOrder("--nodes", "10.0.0.21,10.0.0.22");
        commands[5].Should().ContainInOrder("--nodes", "10.0.0.25").And.Contain("--graceful=true");

        // A reset machine restarts, and by default talosctl waits for it to come back. Whether it
        // does is not what EntKube needs to know, and a machine that is powered off never will.
        commands[5].Should().Contain("--wait=false");
        commands[6].Should().ContainInOrder("--nodes", "10.0.0.23", "etcd", "leave");
        commands[7].Should().ContainInOrder("--nodes", "10.0.0.21", "bootstrap", "--recover-from", "/w/etcd.snapshot");
    }

    // ──────── The shared API address ────────

    [Fact]
    public void SharedApiAddressPatch_NamesTheAddressAndTheNetworkCardItGoesOn()
    {
        // Act
        string patch = TalosCommands.SharedApiAddressPatch("10.0.0.10", "enp0s2");

        // Assert — the document Talos 1.14 reads for a shared address, and nothing else.
        patch.Should().Be("""{"apiVersion":"v1alpha1","kind":"Layer2VIPConfig","name":"10.0.0.10","link":"enp0s2"}""");
    }

    [Theory]
    [InlineData("api.rack.example", "eth0")]
    [InlineData("10.0.0.10\",\"x\":\"", "eth0")]
    [InlineData("10.0.0.10", "")]
    [InlineData("10.0.0.10", "eth0\",\"x\":\"")]
    public void SharedApiAddressPatch_OfSomethingThatIsNotAnAddressOrACard_IsRefused(string address, string card)
    {
        // What goes in here ends up in a machine's configuration. A value that could add a
        // field of its own must never get that far.

        // Act
        Action act = () => TalosCommands.SharedApiAddressPatch(address, card);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ApplyToWaitingMachine_WithSomethingThatIsThisMachinesAlone_AddsItOnTopOfTheSharedConfiguration()
    {
        // Act
        IReadOnlyList<string> withIts = TalosCommands.ApplyToWaitingMachine("10.0.0.21", "/w/cp.yaml", null, ["{\"a\":1}", "{\"b\":2}"]);
        IReadOnlyList<string> without = TalosCommands.ApplyToWaitingMachine("10.0.0.21", "/w/cp.yaml", null);

        // Assert
        withIts.Should().ContainInOrder("--config-patch", "{\"a\":1}", "--config-patch", "{\"b\":2}");
        without.Should().NotContain("--config-patch");
    }

    // What a waiting Talos 1.14 machine prints for "get addresses -o json": one document per
    // address, one after the other, with nothing in between.
    private const string AddressesOfAMachine = """
        {
            "metadata": { "namespace": "network", "type": "AddressStatuses.net.talos.dev", "id": "lo/127.0.0.1/8" },
            "spec": { "address": "127.0.0.1/8", "local": "127.0.0.1", "linkIndex": 1, "linkName": "lo", "family": "inet4", "scope": "host" }
        }
        {
            "metadata": { "namespace": "network", "type": "AddressStatuses.net.talos.dev", "id": "enp0s2/10.0.0.21/24" },
            "spec": { "address": "10.0.0.21/24", "local": "10.0.0.21", "linkIndex": 4, "linkName": "enp0s2", "family": "inet4", "scope": "global" }
        }
        {
            "metadata": { "namespace": "network", "type": "AddressStatuses.net.talos.dev", "id": "enp0s3/10.0.0.210/24" },
            "spec": { "address": "10.0.0.210/24", "local": "10.0.0.210", "linkIndex": 5, "linkName": "enp0s3", "family": "inet4", "scope": "global" }
        }
        """;

    [Fact]
    public void ParseNetworkCardHolding_FindsTheCardWithExactlyThatAddress()
    {
        // 10.0.0.21 and 10.0.0.210 begin the same. Only the first is the address asked about.

        // Act
        string? card = TalosCommands.ParseNetworkCardHolding(AddressesOfAMachine, "10.0.0.21");

        // Assert
        card.Should().Be("enp0s2");
    }

    [Theory]
    [InlineData("10.0.0.99")]
    [InlineData("10.0.0.2")]
    public void ParseNetworkCardHolding_OfAnAddressTheMachineDoesNotHave_IsNull(string address)
    {
        TalosCommands.ParseNetworkCardHolding(AddressesOfAMachine, address).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("rpc error: code = Unavailable desc = connection refused")]
    [InlineData("[1, 2]")]
    public void ParseNetworkCardHolding_OfSomethingThatIsNotAnAnswer_IsNull(string output)
    {
        TalosCommands.ParseNetworkCardHolding(output, "10.0.0.21").Should().BeNull();
    }
}
