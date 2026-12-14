using EntKube.Web.Services.BareMetal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// EntKube drives kubeadm by running scripts on the machines over SSH. These tests pin what
/// those scripts contain and how their answers are read. The sample outputs were captured from
/// Ubuntu 24.04 machines running Kubernetes 1.37.3 with etcd 3.7.0.
/// </summary>
public class KubeadmScriptsTests
{
    private static readonly KubeadmShape Shape = new KubeadmShape("rack-one", "10.8.0.10:6443", "1.37.3", WorkloadsOnControlPlanes: false);

    private const string EncryptionKey = "c2VjcmV0LWtleS1zZWNyZXQta2V5LXNlY3JldC1rZXkh";

    // ──────── Every script ────────

    [Fact]
    public void EveryScript_RunsAsOneFunctionWithItsInputClosed()
    {
        // A script reaches the machine on the shell's input. A command inside it that reads its
        // own input (the etcd restore container did, on the real machines) would swallow the
        // rest of the script, and the script would end early without an error.

        // Act
        string script = KubeadmScripts.Reset();

        // Assert
        script.Should().StartWith("# entkube: reset\n");
        script.Should().Contain("entkube_step() {\nset -euo pipefail");
        script.TrimEnd().Should().EndWith("}\nentkube_step < /dev/null");
        script.Should().NotContain("\r");
    }

    // ──────── Looking at a machine before using it ────────

    private const string AGoodMachine = """
        os=ubuntu
        version=24.04
        hostname=ek-k2
        cpus=2
        memory=2972
        cgroup=cgroup2fs
        owns-address=yes
        in-a-cluster=no
        """;

    [Fact]
    public void ReadProbe_OfAFreshUbuntuMachine_FindsNothingWrong()
    {
        // Act
        KubeadmMachineFacts facts = KubeadmScripts.ReadProbe(AGoodMachine);

        // Assert
        facts.Hostname.Should().Be("ek-k2");
        KubeadmScripts.WhyUnusable(facts, "10.8.0.12", controlPlane: true).Should().BeNull();
    }

    [Theory]
    [InlineData("os=ubuntu", "os=fedora", "Ubuntu 22.04 or 24.04, or Debian 12 or 13")]
    [InlineData("owns-address=yes", "owns-address=no", "is not one of the machine's own addresses")]
    [InlineData("in-a-cluster=no", "in-a-cluster=yes", "already belongs to a Kubernetes cluster")]
    [InlineData("cgroup=cgroup2fs", "cgroup=tmpfs", "cgroup v2")]
    [InlineData("cpus=2", "cpus=1", "two processors")]
    public void WhyUnusable_NamesWhatIsWrongWithTheMachine(string good, string bad, string expected)
    {
        // Arrange
        KubeadmMachineFacts facts = KubeadmScripts.ReadProbe(AGoodMachine.Replace(good, bad));

        // Act
        string? why = KubeadmScripts.WhyUnusable(facts, "10.8.0.12", controlPlane: true);

        // Assert
        why.Should().Contain(expected);
    }

    [Fact]
    public void WhyUnusable_LetsAWorkerBeSmallerThanAControlPlane()
    {
        // Arrange
        KubeadmMachineFacts facts = KubeadmScripts.ReadProbe(AGoodMachine.Replace("cpus=2", "cpus=1"));

        // Act + Assert
        KubeadmScripts.WhyUnusable(facts, "10.8.0.12", controlPlane: false).Should().BeNull();
    }

    [Fact]
    public void ReadProbe_OfSomethingThatIsNotAnAnswer_IsUnusableRatherThanAnError()
    {
        // Act
        KubeadmMachineFacts facts = KubeadmScripts.ReadProbe("bash: line 1: syntax error");

        // Assert
        KubeadmScripts.WhyUnusable(facts, "10.8.0.12", controlPlane: false).Should().NotBeNull();
    }

    // ──────── Preparing a machine ────────

    [Fact]
    public void Prepare_InstallsTheAskedKubernetesVersionAndHoldsIt()
    {
        // Act
        string script = KubeadmScripts.Prepare("1.37.3", []);

        // Assert — the package source is per minor version, the packages are pinned to the patch.
        script.Should().Contain("https://pkgs.k8s.io/core:/stable:/v1.37/deb/");
        script.Should().Contain("\"kubeadm=1.37.3-*\"");
        script.Should().Contain("apt-mark hold kubelet kubeadm kubectl");
        script.Should().Contain("swapoff -a");
        script.Should().Contain("SystemdCgroup");
        script.Should().Contain("cri-tools", "the etcd commands run through crictl, which kubeadm no longer brings with it");
    }

    [Fact]
    public void Prepare_WithAMirror_TellsContainerdToPullThroughIt()
    {
        // Act
        string script = KubeadmScripts.Prepare("1.37.3", ["docker.io=https://cache.example.com/docker.io", "ghcr.io=https://cache.example.com"]);

        // Assert
        script.Should().Contain("/etc/containerd/certs.d/docker.io/hosts.toml");
        script.Should().Contain("server = \"https://registry-1.docker.io\"");
        script.Should().Contain("[host.\"https://cache.example.com/docker.io\"]");
        script.Should().Contain("override_path = true", "the mirror serves the registry under a path of its own");
        script.Should().Contain("server = \"https://ghcr.io\"");
    }

    [Theory]
    [InlineData("1.37")]
    [InlineData("v1.37.3")]
    [InlineData("1.37.3; reboot")]
    [InlineData("1.37.3\n")]
    public void Prepare_RefusesAVersionItCannotPutInAScript(string version)
    {
        // Act
        Action act = () => KubeadmScripts.Prepare(version, []);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("docker.io=https://cache.example.com/\"\nreboot")]
    [InlineData("docker.io$(reboot)=https://cache.example.com")]
    [InlineData("docker.io=ftp://cache.example.com")]
    public void Prepare_RefusesAMirrorItCannotPutInAScript(string mirror)
    {
        // Act
        Action act = () => KubeadmScripts.Prepare("1.37.3", [mirror]);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    // ──────── The first control plane ────────

    [Fact]
    public void Init_DescribesTheClusterAndHardensItsApiServer()
    {
        // Act
        string script = KubeadmScripts.Init(Shape, "10.8.0.12", EncryptionKey);

        // Assert
        script.Should().Contain("clusterName: \"rack-one\"");
        script.Should().Contain("kubernetesVersion: \"v1.37.3\"");
        script.Should().Contain("controlPlaneEndpoint: \"10.8.0.10:6443\"");
        script.Should().Contain("advertiseAddress: \"10.8.0.12\"");
        script.Should().Contain("encryption-provider-config");
        script.Should().Contain("audit-policy-file");
        script.Should().Contain("authentication-config");
        script.Should().Contain("protectKernelDefaults: true");
        script.Should().Contain("readOnlyPort: 0");
        script.Should().Contain("kubeadm init --config /etc/kubernetes/entkube/kubeadm.yaml");
    }

    [Fact]
    public void Init_EncryptsSecretsWithTheClustersKey()
    {
        // Act
        string script = KubeadmScripts.Init(Shape, "10.8.0.12", EncryptionKey);

        // Assert
        script.Should().Contain("secretbox");
        script.Should().Contain($"secret: {EncryptionKey}");
    }

    [Fact]
    public void Init_LetsStrangersReadOnlyWhatJoiningAndHealthChecksNeed()
    {
        // Act
        string script = KubeadmScripts.Init(Shape, "10.8.0.12", EncryptionKey);

        // Assert — a machine that joins reads cluster-info before it has any credentials.
        script.Should().Contain("- path: /livez");
        script.Should().Contain("- path: /api/v1/namespaces/kube-public/configmaps/cluster-info");
    }

    [Fact]
    public void Init_KeepsControlPlanesForTheControlPlane_UnlessTheClusterIsSmall()
    {
        // Act
        string apart = KubeadmScripts.Init(Shape, "10.8.0.12", EncryptionKey);
        string together = KubeadmScripts.Init(Shape with { WorkloadsOnControlPlanes = true }, "10.8.0.12", EncryptionKey);

        // Assert — without the line kubeadm puts its usual taint on a control plane.
        apart.Should().NotContain("taints: []");
        together.Should().Contain("taints: []");
    }

    [Theory]
    [InlineData("Rack One", "10.8.0.10:6443", "10.8.0.12")]
    [InlineData("rack-one", "10.8.0.10:6443\"\nfoo: bar", "10.8.0.12")]
    [InlineData("rack-one", "10.8.0.10:6443", "ek-k2.example.com")]
    public void Init_RefusesWhatItCannotPutInAScript(string name, string api, string address)
    {
        // Act
        Action act = () => KubeadmScripts.Init(new KubeadmShape(name, api, "1.37.3", false), address, EncryptionKey);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    // ──────── Joining ────────

    private static readonly KubeadmJoinMaterial Material =
        new KubeadmJoinMaterial("abcdef.0123456789abcdef", "sha256:" + new string('a', 64), new string('b', 64));

    [Fact]
    public void ReadJoinMaterial_ReadsTheTokenTheHashAndTheCertificateKey()
    {
        // Arrange
        string output = $"certkey={new string('b', 64)}\ntoken=abcdef.0123456789abcdef\nhash=sha256:{new string('a', 64)}\n";

        // Act
        KubeadmJoinMaterial? material = KubeadmScripts.ReadJoinMaterial(output);

        // Assert
        material.Should().Be(Material);
    }

    [Fact]
    public void ReadJoinMaterial_WithoutAToken_IsNothing()
    {
        // Act + Assert
        KubeadmScripts.ReadJoinMaterial("error: something").Should().BeNull();
    }

    [Fact]
    public void JoinMaterial_ForAWorker_DoesNotShareTheControlPlanesCertificates()
    {
        // Act
        string worker = KubeadmScripts.JoinMaterial(forControlPlane: false);
        string controlPlane = KubeadmScripts.JoinMaterial(forControlPlane: true);

        // Assert
        worker.Should().NotContain("upload-certs");
        controlPlane.Should().Contain("upload-certs");
        worker.Should().Contain("kubeadm token create --ttl 30m");
    }

    [Fact]
    public void Join_AsAWorker_NeedsOnlyTheTokenAndTheClustersHash()
    {
        // Act
        string script = KubeadmScripts.Join(Shape, "10.8.0.14", Material with { CertificateKey = null }, encryptionKey: null);

        // Assert
        script.Should().Contain("apiServerEndpoint: \"10.8.0.10:6443\"");
        script.Should().Contain("token: \"abcdef.0123456789abcdef\"");
        script.Should().Contain($"caCertHashes: [\"sha256:{new string('a', 64)}\"]");
        script.Should().NotContain("controlPlane:");
        script.Should().NotContain("encryption.yaml");
    }

    [Fact]
    public void Join_AsAControlPlane_BringsTheFilesItsApiServerNeeds()
    {
        // On the real machines a second control plane's API server would not start: it is told
        // to read the encryption key and the audit policy, and only the first machine had them.

        // Act
        string script = KubeadmScripts.Join(Shape, "10.8.0.13", Material, EncryptionKey);

        // Assert
        script.Should().Contain("/etc/kubernetes/entkube/encryption.yaml");
        script.Should().Contain($"secret: {EncryptionKey}");
        script.Should().Contain("/etc/kubernetes/entkube/audit-policy.yaml");
        script.Should().Contain("/etc/kubernetes/entkube/authentication.yaml");
        script.Should().Contain("controlPlane:");
        script.Should().Contain($"certificateKey: \"{new string('b', 64)}\"");
        script.Should().Contain("advertiseAddress: \"10.8.0.13\"");
    }

    [Fact]
    public void Join_DoesNotLeaveTheTokenOnTheMachine()
    {
        // Act
        string script = KubeadmScripts.Join(Shape, "10.8.0.13", Material, EncryptionKey);

        // Assert
        script.Should().Contain("rm -f /etc/kubernetes/entkube/join.yaml");
    }

    [Fact]
    public void Join_RefusesAControlPlaneWithoutTheClustersKey()
    {
        // Act
        Action act = () => KubeadmScripts.Join(Shape, "10.8.0.13", Material, encryptionKey: null);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    // ──────── Reading etcd ────────

    private const string TwoMembers = """
        558560ebb469896b, started, ek-k3, https://10.8.0.13:2380, https://10.8.0.13:2379, false
        bb805b7838be541b, started, ek-k2, https://10.8.0.12:2380, https://10.8.0.12:2379, false
        ---
        [{"endpoint":"https://10.8.0.13:2379","health":true,"took":"17.702928ms"},{"endpoint":"https://10.8.0.12:2379","health":true,"took":"19.554103ms"}]
        """;

    [Fact]
    public void ReadEtcd_ReadsEveryMemberWithTheAddressOfItsOwnMachine()
    {
        // Act
        IReadOnlyList<EtcdMember> members = KubeadmScripts.ReadEtcd(TwoMembers);

        // Assert
        members.Should().BeEquivalentTo(
        [
            new EtcdMember("558560ebb469896b", "ek-k3", "10.8.0.13", IsLearner: false, IsHealthy: true),
            new EtcdMember("bb805b7838be541b", "ek-k2", "10.8.0.12", IsLearner: false, IsHealthy: true),
        ]);
    }

    [Fact]
    public void ReadEtcd_AMemberThatDoesNotAnswer_IsNotHealthy()
    {
        // Arrange
        string output = """
            558560ebb469896b, started, ek-k3, https://10.8.0.13:2380, https://10.8.0.13:2379, false
            bb805b7838be541b, started, ek-k2, https://10.8.0.12:2380, https://10.8.0.12:2379, false
            ---
            [{"endpoint":"https://10.8.0.12:2379","health":true,"took":"9.9ms"},{"endpoint":"https://10.8.0.13:2379","health":false,"took":"5.0s","error":"context deadline exceeded"}]
            """;

        // Act
        IReadOnlyList<EtcdMember> members = KubeadmScripts.ReadEtcd(output);

        // Assert
        members.Single(m => m.Address == "10.8.0.13").IsHealthy.Should().BeFalse();
        members.Single(m => m.Address == "10.8.0.12").IsHealthy.Should().BeTrue();
    }

    [Fact]
    public void ReadEtcd_AMemberStillJoining_IsALearnerWithoutAName()
    {
        // Arrange — a member that was added a moment ago and has not started yet.
        string output = """
            290e1b5b15cb379, unstarted, , https://10.8.0.13:2380, , true
            bb805b7838be541b, started, ek-k2, https://10.8.0.12:2380, https://10.8.0.12:2379, false
            ---
            [{"endpoint":"https://10.8.0.12:2379","health":true,"took":"9.9ms"}]
            """;

        // Act
        IReadOnlyList<EtcdMember> members = KubeadmScripts.ReadEtcd(output);

        // Assert
        EtcdMember joining = members.Single(m => m.Address == "10.8.0.13");
        joining.IsLearner.Should().BeTrue();
        joining.IsHealthy.Should().BeFalse();
        joining.Hostname.Should().Be("10.8.0.13", "a member without a name is called by its address");
    }

    [Fact]
    public void ReadEtcd_WhenTheHealthAnswerIsNotReadable_StillListsTheMembers()
    {
        // Arrange
        string output = "bb805b7838be541b, started, ek-k2, https://10.8.0.12:2380, https://10.8.0.12:2379, false\n---\nError: unhealthy cluster\n";

        // Act
        IReadOnlyList<EtcdMember> members = KubeadmScripts.ReadEtcd(output);

        // Assert
        members.Should().ContainSingle().Which.IsHealthy.Should().BeFalse();
    }

    [Fact]
    public void ReadEtcd_OfAnAnswerWithoutMembers_IsEmpty()
    {
        // Act + Assert
        KubeadmScripts.ReadEtcd("time=\"…\" level=error msg=\"execing command in container\"").Should().BeEmpty();
    }

    [Theory]
    [InlineData("bb805b7838be541b; reboot")]
    [InlineData("")]
    public void EtcdRemoveMember_RefusesAnythingThatIsNotAMemberId(string id)
    {
        // Act
        Action act = () => KubeadmScripts.EtcdRemoveMember(id);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    // ──────── Snapshots and rebuilding ────────

    [Fact]
    public void Snapshot_LeavesTheCopyWhereOnlyTheSshUserCanFetchIt()
    {
        // Act
        string script = KubeadmScripts.Snapshot();

        // Assert
        script.Should().Contain("snapshot save");
        script.Should().Contain("install -d -m 0700 -o \"${SUDO_USER:-root}\" /var/lib/entkube-transfer");
        script.Should().Contain("chmod 0600 /var/lib/entkube-transfer/etcd.snapshot");
    }

    [Fact]
    public void Rebuild_RestoresEtcdFromTheSnapshotAndStartsTheControlPlaneOnIt()
    {
        // Act
        string script = KubeadmScripts.Rebuild(Shape, "10.8.0.12", EncryptionKey, identity: "aWRlbnRpdHk=");

        // Assert — the cluster keeps its certificate authorities and its encryption key, or the
        // workers would not know it and the restored Secrets could not be read.
        script.Should().Contain("aWRlbnRpdHk=");
        script.Should().Contain($"secret: {EncryptionKey}");
        script.Should().Contain("etcdutl snapshot restore /work/etcd.snapshot");
        script.Should().Contain("--initial-cluster \"$NODE=https://10.8.0.12:2380\"");
        script.Should().Contain("kubeadm init --config /etc/kubernetes/entkube/kubeadm.yaml --ignore-preflight-errors=DirAvailable--var-lib-etcd");
        script.Should().Contain("rm -rf /var/lib/entkube-transfer");
    }

    [Fact]
    public void Rebuild_RefusesAnIdentityThatIsNotBase64()
    {
        // Act
        Action act = () => KubeadmScripts.Rebuild(Shape, "10.8.0.12", EncryptionKey, identity: "$(reboot)");

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    // ──────── Nodes ────────

    [Theory]
    [InlineData("ek-k2; reboot")]
    [InlineData("EK_K2")]
    public void Drain_RefusesANodeNameItCannotPutInAScript(string node)
    {
        // Act
        Action act = () => KubeadmScripts.Drain(node);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Reset_WipesTheClusterFromTheMachineButLeavesTheFirewallAlone()
    {
        // Act
        string script = KubeadmScripts.Reset();

        // Assert — flushing the firewall on a machine that drops by default cuts EntKube off from it.
        script.Should().Contain("kubeadm reset -f");
        script.Should().Contain("/etc/kubernetes/entkube");
        script.Should().NotContain("iptables -F");
    }

    // ──────── The shared API address ────────

    private static readonly KubeadmShape Shared = Shape with { SharedApiAddress = true };

    private static int Where(string script, string text)
    {
        int at = script.IndexOf(text, StringComparison.Ordinal);
        at.Should().BeGreaterThan(-1, $"the script should contain “{text}”");
        return at;
    }

    [Fact]
    public void Init_WithASharedApiAddress_HoldsItWhileKubeadmRuns_AndHandsItToKubeVipAfterwards()
    {
        // kubeadm reaches the new cluster through its API address while it sets it up. What
        // announces that address needs the cluster to exist. So the machine holds the address
        // by hand first, and kube-vip is started once kubeadm is done.

        // Act
        string script = KubeadmScripts.Init(Shared, "10.8.0.12", EncryptionKey);

        // Assert — in that order.
        int held = Where(script, "ip addr replace 10.8.0.10/32 dev \"$CARD\"");
        int initialised = Where(script, "kubeadm init --config");
        int announced = Where(script, "install -m 0600 /etc/kubernetes/entkube/kube-vip.yaml /etc/kubernetes/manifests/kube-vip.yaml");
        held.Should().BeLessThan(initialised);
        initialised.Should().BeLessThan(announced);

        // Assert — the card is the one that holds the machine's own address, and kube-vip is
        // told to hold the address for the control plane only, by announcing it on the network.
        script.Should().Contain("awk -v own=\"10.8.0.12\"");
        script.Should().Contain($"{BareMetalPlan.KubeVipImage} entkube-kube-vip-manifest /kube-vip manifest pod");
        script.Should().Contain("--interface \"$CARD\" --address 10.8.0.10 --controlplane --arp --leaderElection");
        script.Should().NotContain("--services", "addresses for Services are the load balancer's to give out");

        // Assert — the script does not say "done" before something really announces the address.
        Where(script, "plndr-cp-lock").Should().BeLessThan(Where(script, "echo \"initialised="));
    }

    [Fact]
    public void Init_WhenKubeadmFails_LetsGoOfTheSharedAddress()
    {
        // A machine left holding the address would answer for a cluster that does not exist.
        string script = KubeadmScripts.Init(Shared, "10.8.0.12", EncryptionKey);

        script.Should().MatchRegex(@"kubeadm init [^\n]*\|\| \{ ip addr del 10\.8\.0\.10/32 dev ""\$CARD""");
    }

    [Fact]
    public void WithoutASharedApiAddress_NoScriptTouchesAddressesOrKubeVip()
    {
        // Act
        string[] scripts =
        [
            KubeadmScripts.Init(Shape, "10.8.0.12", EncryptionKey),
            KubeadmScripts.Join(Shape, "10.8.0.13", Material, EncryptionKey),
            KubeadmScripts.Rebuild(Shape, "10.8.0.12", EncryptionKey, identity: "aWRlbnRpdHk="),
            KubeadmScripts.Reset(Shape),
            KubeadmScripts.Reset(),
        ];

        // Assert
        scripts.Should().OnlyContain(s => !s.Contains("kube-vip") && !s.Contains("ip addr"));
    }

    [Fact]
    public void Join_AsAControlPlane_OfAClusterWithASharedApiAddress_StartsKubeVipOnceItHasJoined()
    {
        // kubeadm refuses to join a machine whose folder of pods to run is not empty, so
        // kube-vip's description goes there afterwards.

        // Act
        string script = KubeadmScripts.Join(Shared, "10.8.0.13", Material, EncryptionKey);

        // Assert
        Where(script, "kubeadm join --config").Should().BeLessThan(Where(script, "/etc/kubernetes/manifests/kube-vip.yaml"));
        script.Should().Contain("awk -v own=\"10.8.0.13\"");
        script.Should().Contain("--address 10.8.0.10 --controlplane --arp --leaderElection");

        // A joiner never holds the address by hand: another control plane has it.
        script.Should().NotContain("ip addr replace");
    }

    [Fact]
    public void Join_AsAWorker_OfAClusterWithASharedApiAddress_AnnouncesNothing()
    {
        // A worker that won the address could not serve the API on it.
        string script = KubeadmScripts.Join(Shared, "10.8.0.14", Material with { CertificateKey = null }, encryptionKey: null);

        script.Should().NotContain("kube-vip").And.NotContain("ip addr");
    }

    [Fact]
    public void Rebuild_OfAClusterWithASharedApiAddress_BringsTheAddressBackWithTheControlPlane()
    {
        // Act
        string script = KubeadmScripts.Rebuild(Shared, "10.8.0.12", EncryptionKey, identity: "aWRlbnRpdHk=");

        // Assert — the same three steps as when the cluster was first made.
        int held = Where(script, "ip addr replace 10.8.0.10/32 dev \"$CARD\"");
        int initialised = Where(script, "kubeadm init --config");
        int announced = Where(script, "/etc/kubernetes/manifests/kube-vip.yaml");
        held.Should().BeLessThan(initialised);
        initialised.Should().BeLessThan(announced);
    }

    [Fact]
    public void Reset_OfAMachineThatLeavesAClusterWithASharedApiAddress_TakesTheAddressOffIt()
    {
        // What announced the address is killed with everything else and may not have tidied
        // up. A machine that kept the address would go on answering for a cluster it has left.

        // Act
        string script = KubeadmScripts.Reset(Shared);

        // Assert
        script.Should().Contain("awk -v shared=\"10.8.0.10\"");
        script.Should().Contain("ip addr del 10.8.0.10/32 dev \"$card\"");
    }

    [Theory]
    [InlineData("drain")]
    [InlineData("delete-node")]
    [InlineData("join-material")]
    public void AScriptThatAsksTheApi_WaitsForItFirst(string step)
    {
        // When the control plane that held the shared address has just left, nobody answers on
        // it for a few seconds. A script that asked at once would fail for no lasting reason.

        // Act
        string script = step switch
        {
            "drain" => KubeadmScripts.Drain("ek-k2"),
            "delete-node" => KubeadmScripts.DeleteNode("ek-k2"),
            _ => KubeadmScripts.JoinMaterial(forControlPlane: true),
        };

        // Assert
        string firstQuestion = step == "join-material" ? "kubeadm certs certificate-key" : "kubectl d";
        Where(script, "kubectl get --raw /readyz").Should().BeLessThan(Where(script, firstQuestion));
    }

    // ──────── Certificates ────────

    // What a control plane answered on the day its cluster was made (10 December 2026).
    private const string ACertificateAnswer = """
        certificate pki/apiserver-etcd-client.crt 1828444810
        certificate pki/apiserver-kubelet-client.crt 1828444810
        certificate pki/apiserver.crt 1828444810
        authority pki/ca.crt 2112268810
        authority pki/etcd/ca.crt 2112268810
        certificate pki/etcd/healthcheck-client.crt 1828444810
        certificate pki/etcd/peer.crt 1828444810
        certificate pki/etcd/server.crt 1828444810
        authority pki/front-proxy-ca.crt 2112268810
        certificate pki/front-proxy-client.crt 1828444810
        certificate admin.conf 1828444859
        certificate super-admin.conf 1828444810
        certificate controller-manager.conf 1828444810
        certificate scheduler.conf 1828444810
        """;

    [Fact]
    public void CertificateDates_OnlyReads()
    {
        // Looking is done every day on every control plane. It must change nothing there.

        // Act
        string script = KubeadmScripts.CertificateDates();

        // Assert
        script.Should().StartWith("# entkube: certificate-dates\n");
        script.Should().Contain("openssl x509 -noout -enddate");
        script.Should().NotContain("renew").And.NotContain("crictl stop");
    }

    [Fact]
    public void ReadCertificates_TellsTheCertificatesThatLastAYearFromTheAuthoritiesThatLastTen()
    {
        // Act
        IReadOnlyList<KubeadmCertificate> certificates = KubeadmScripts.ReadCertificates(ACertificateAnswer);

        // Assert
        certificates.Should().HaveCount(14);
        certificates.Where(c => c.IsAuthority).Select(c => c.Name).Should().BeEquivalentTo("pki/ca.crt", "pki/etcd/ca.crt", "pki/front-proxy-ca.crt");

        KubeadmCertificate api = certificates.Single(c => c.Name == "pki/apiserver.crt");
        api.ExpiresAt.Should().Be(new DateTime(2027, 12, 10, 13, 20, 10, DateTimeKind.Utc));
        api.ExpiresAt.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void SoonestExpiry_IsTheFirstCertificateToRunOut_AndNeverAnAuthority()
    {
        // The authorities are not renewed by this, so they must not decide when it is done.

        // Arrange
        string answer = ACertificateAnswer.Replace("authority pki/ca.crt 2112268810", "authority pki/ca.crt 1000000000");

        // Act
        DateTime? soonest = KubeadmScripts.SoonestExpiry(KubeadmScripts.ReadCertificates(answer));

        // Assert
        soonest.Should().Be(new DateTime(2027, 12, 10, 13, 20, 10, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("")]
    [InlineData("certificate pki/apiserver.crt soon\n")]
    [InlineData("sudo: a password is required\n")]
    public void ReadCertificates_OfAnAnswerThatIsNotOne_FindsNoCertificates(string answer)
    {
        // Nothing read means "not known", which never counts as "still valid for a long time".
        KubeadmScripts.SoonestExpiry(KubeadmScripts.ReadCertificates(answer)).Should().BeNull();
    }

    [Fact]
    public void RenewCertificates_RenewsFirst_ThenStopsWhatStillHoldsTheOldOnes_ThenWaitsForThisMachine()
    {
        // Act
        string script = KubeadmScripts.RenewCertificates(Shape, "10.8.0.12");

        // Assert — in that order. What runs the control plane read its certificates when it
        // started, and the kubelet starts each of them again by itself once it is stopped.
        int renewed = Where(script, "kubeadm certs renew all");
        int stopped = Where(script, "crictl stop");
        int waited = Where(script, "came_back=yes");
        renewed.Should().BeLessThan(stopped);
        stopped.Should().BeLessThan(waited);

        script.Should().Contain("for name in etcd kube-apiserver kube-controller-manager kube-scheduler; do");

        // The question "is it back" is put to this machine itself, not to the cluster's API
        // address, behind which another control plane would answer for it.
        script.Should().Contain("--server \"https://10.8.0.12:6443\"");
    }

    [Fact]
    public void RenewCertificates_NeverMovesWhatTheKubeletStartsTheControlPlaneFrom()
    {
        // The other way to restart a control plane is to move its pod descriptions away and
        // back. A connection that drops in between would leave the machine without a control
        // plane. Stopping a container cannot: the kubelet starts it again whatever happens to us.
        string script = KubeadmScripts.RenewCertificates(Shape, "10.8.0.12");

        script.Should().NotContain("/etc/kubernetes/manifests");
    }

    [Fact]
    public void RenewCertificates_OfAClusterWithASharedApiAddress_AlsoRestartsWhatAnnouncesTheAddress()
    {
        // kube-vip signs in to the cluster with the administrator's certificate, which it read
        // when it started. Left running, it would lose the address the day the old one runs out.
        string script = KubeadmScripts.RenewCertificates(Shared, "10.8.0.12");

        script.Should().Contain("for name in etcd kube-apiserver kube-controller-manager kube-scheduler kube-vip; do");
    }

    [Fact]
    public void ReadRenewal_OfAControlPlaneThatCameBack_SaysSoAndGivesItsNewDates()
    {
        // Arrange
        string answer = "was-ready=yes\nrenewed=yes\nready=yes\n" + ACertificateAnswer;

        // Act
        KubeadmRenewal renewal = KubeadmScripts.ReadRenewal(answer);

        // Assert
        renewal.WasReady.Should().BeTrue();
        renewal.IsReady.Should().BeTrue();
        renewal.Certificates.Should().HaveCount(14);
    }

    [Theory]
    [InlineData("was-ready=yes\nrenewed=yes\nready=no\n", true, false)]
    [InlineData("was-ready=no\nrenewed=yes\nready=no\n", false, false)]
    [InlineData("", false, false)]
    public void ReadRenewal_BelievesOnlyWhatWasSaid(string answer, bool wasReady, bool isReady)
    {
        KubeadmRenewal renewal = KubeadmScripts.ReadRenewal(answer);

        renewal.WasReady.Should().Be(wasReady);
        renewal.IsReady.Should().Be(isReady);
    }

    // ──────── Restarting a machine ────────

    [Fact]
    public void LookAtStart_AsksWhichStartThisIs_AndWhetherTheKubeletRuns()
    {
        // Every start of a Linux machine has an id of its own. A machine that was told to
        // restart goes on answering for some seconds, so "it answers" is not "it is back":
        // another id is.

        // Act
        string script = KubeadmScripts.LookAtStart("10.8.0.21", controlPlane: false);

        // Assert
        script.Should().StartWith("# entkube: look-at-start\n");
        script.Should().Contain("/proc/sys/kernel/random/boot_id");
        script.Should().Contain("systemctl is-active --quiet kubelet");
        script.Should().NotContain("/readyz", "a worker has no API server to ask");
    }

    [Fact]
    public void LookAtStart_OfAControlPlane_AlsoAsksThisMachinesOwnApiServer()
    {
        // Act
        string script = KubeadmScripts.LookAtStart("10.8.0.12", controlPlane: true);

        // Assert — this machine itself, not the cluster's API address, behind which another
        // control plane would answer for it.
        script.Should().Contain("--server \"https://10.8.0.12:6443\"");
        script.Should().Contain("/readyz");
    }

    [Fact]
    public void LookAtStart_RefusesAnAddressItCannotPutInAScript()
    {
        // Act
        Action act = () => KubeadmScripts.LookAtStart("10.8.0.12; reboot", controlPlane: true);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ReadStart_OfAWorkerThatIsUp_GivesItsStartAndSaysItRuns()
    {
        // Act
        KubeadmStart start = KubeadmScripts.ReadStart("start=0b0a3c0e-7a55-4e0b-9d6e-2f1c33a1b9aa\nkubelet=yes\n");

        // Assert
        start.Id.Should().Be("0b0a3c0e-7a55-4e0b-9d6e-2f1c33a1b9aa");
        start.KubeletRuns.Should().BeTrue();
        start.ApiAnswers.Should().BeNull("nobody asked a worker about an API server");
        start.IsUp(controlPlane: false).Should().BeTrue();
    }

    [Theory]
    [InlineData("start=abc\nkubelet=yes\napi=yes\n", true)]
    [InlineData("start=abc\nkubelet=yes\napi=no\n", false)]
    [InlineData("start=abc\nkubelet=no\napi=yes\n", false)]
    [InlineData("start=abc\nkubelet=yes\n", false)]
    [InlineData("start=abc\n", false)]
    [InlineData("kubelet=yes\napi=yes\n", false)]
    [InlineData("", false)]
    public void ReadStart_OfAControlPlane_IsUpOnlyWhenItSaidAPlainYesToEverything(string answer, bool up)
    {
        // An answer that was cut short reads as a machine that is not up yet.

        // Act
        KubeadmStart start = KubeadmScripts.ReadStart(answer);

        // Assert
        start.IsUp(controlPlane: true).Should().Be(up);
    }

    [Theory]
    [InlineData("start=abc\nkubelet=yes\n", true)]
    [InlineData("start=abc\nkubelet=no\n", false)]
    [InlineData("start=abc\n", false)]
    [InlineData("kubelet=yes\n", false)]
    [InlineData("", false)]
    public void ReadStart_OfAWorker_IsUpOnlyWhenItGaveItsStartAndSaidItsKubeletRuns(string answer, bool up)
    {
        // A worker is not asked about an API server. What it does have to say, it has to
        // say: a kubelet nobody mentioned is not a kubelet that runs.

        // Act
        KubeadmStart start = KubeadmScripts.ReadStart(answer);

        // Assert
        start.IsUp(controlPlane: false).Should().Be(up);
    }

    [Fact]
    public void Restart_HandsTheOrderToTheMachineItself_SoTheAnswerStillReachesUs()
    {
        // A machine that restarts in the middle of our connection would look like a machine
        // that could not be reached. The order is left with the machine's own service manager,
        // to carry out a few seconds later, and the script says that it was taken.

        // Act
        string script = KubeadmScripts.Restart();

        // Assert
        script.Should().StartWith("# entkube: restart\n");
        script.Should().Contain("systemd-run");
        script.Should().Contain("systemctl reboot");
        Where(script, "systemctl reboot").Should().BeLessThan(Where(script, "ordered=yes"));
        script.Should().NotContain("reboot -f", "the machine is to shut down in order, not be cut off");
    }

    [Theory]
    [InlineData("ordered=yes\n", true)]
    [InlineData("Running timer as unit: run-r1.timer\nordered=yes\n", true)]
    [InlineData("", false)]
    [InlineData("ordered=no\n", false)]
    public void TookTheOrder_OnlyWhenTheMachineSaidSo(string answer, bool took)
    {
        KubeadmScripts.TookTheOrder(answer).Should().Be(took);
    }

    [Fact]
    public void NodeIsReady_AsksKubernetesAboutThatNode_AfterWaitingForTheApi()
    {
        // Act
        string script = KubeadmScripts.NodeIsReady("ek-k2");

        // Assert
        script.Should().StartWith("# entkube: node-is-ready\n");
        script.Should().Contain("kubectl get node ek-k2");
        Where(script, "kubectl get --raw /readyz").Should().BeLessThan(Where(script, "kubectl get node"));
    }

    [Theory]
    [InlineData("ready=True\n", true)]
    [InlineData("ready=False\n", false)]
    [InlineData("ready=Unknown\n", false)]
    [InlineData("ready=\n", false)]
    [InlineData("", false)]
    public void ReadNodeIsReady_OnlyWhenKubernetesSaysTrue(string answer, bool ready)
    {
        KubeadmScripts.ReadNodeIsReady(answer).Should().Be(ready);
    }

    [Theory]
    [InlineData("ek-k2; reboot")]
    [InlineData("EK_K2")]
    public void NodeIsReady_RefusesANodeNameItCannotPutInAScript(string node)
    {
        // Act
        Action act = () => KubeadmScripts.NodeIsReady(node);

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    // ──────── Upgrading Kubernetes ────────

    [Theory]
    [InlineData("kubelet=v1.37.3\n", "1.37.3")]
    [InlineData("kubelet=\n", null)]
    [InlineData("kubelet=v1.37.3-rc.1\n", null)]
    [InlineData("", null)]
    public void ReadKubeletRuns_GivesTheRelease_OnlyWhenTheMachineNamedOne(string answer, string? release)
    {
        KubeadmScripts.ReadKubeletRuns(answer).Should().Be(release);
    }

    [Fact]
    public void UpgradeKubeadm_OnAControlPlane_UpgradesTheClusterOnlyWhileItIsNotYetOnTheRelease()
    {
        // Act
        string script = KubeadmScripts.UpgradeKubeadm("1.38.2", controlPlane: true);

        // Assert — packages of the new minor release, kubeadm alone, and held again.
        script.Should().StartWith("# entkube: upgrade-kubeadm\n");
        script.Should().Contain("https://pkgs.k8s.io/core:/stable:/v1.38/deb/ /\" > /etc/apt/sources.list.d/entkube-kubernetes.list");
        script.Should().Contain("$APT install \"kubeadm=1.38.2-*\"").And.Contain("apt-mark hold kubeadm");
        script.Should().NotContain("kubelet=1.38.2", "the kubelet waits until the work has been moved");

        // The cluster's own word decides which of the two this machine does.
        script.Should().Contain("if [ \"$cluster\" != \"v1.38.2\" ]; then");
        script.Should().Contain("kubeadm upgrade apply \"v1.38.2\" --yes");
        script.Should().Contain("kubeadm upgrade node");
        script.IndexOf("kubeadm upgrade apply", StringComparison.Ordinal).Should().BeLessThan(script.IndexOf("kubeadm upgrade node", StringComparison.Ordinal));
    }

    [Fact]
    public void UpgradeKubeadm_OnAWorker_NeverUpgradesTheCluster()
    {
        // Act
        string script = KubeadmScripts.UpgradeKubeadm("1.38.2", controlPlane: false);

        // Assert
        script.Should().Contain("kubeadm upgrade node").And.NotContain("kubeadm upgrade apply").And.NotContain("kubeadm-config");
    }

    [Theory]
    [InlineData("1.38")]
    [InlineData("v1.38.2")]
    [InlineData("1.38.2; reboot")]
    public void TheUpgradeScripts_RefuseAReleaseTheyCannotPutInAScript(string release)
    {
        FluentActions.Invoking(() => KubeadmScripts.UpgradeKubeadm(release, controlPlane: true)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => KubeadmScripts.UpgradeKubelet(release)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("upgraded=cluster\n", "cluster")]
    [InlineData("upgraded=machine\n", "machine")]
    [InlineData("upgraded=\n", null)]
    [InlineData("", null)]
    public void ReadUpgraded_SaysWhichOfTheTwoWasDone(string answer, string? what)
    {
        KubeadmScripts.ReadUpgraded(answer).Should().Be(what);
    }

    [Fact]
    public void UpgradeKubelet_InstallsTheKubeletAndKubectl_AndStartsTheKubeletAgain()
    {
        // Act
        string script = KubeadmScripts.UpgradeKubelet("1.38.2");

        // Assert
        script.Should().StartWith("# entkube: upgrade-kubelet\n");
        script.Should().Contain("$APT install \"kubelet=1.38.2-*\" \"kubectl=1.38.2-*\"").And.Contain("apt-mark hold kubelet kubectl");
        script.IndexOf("systemctl daemon-reload", StringComparison.Ordinal).Should().BeLessThan(script.IndexOf("systemctl restart kubelet", StringComparison.Ordinal));
        script.Should().NotContain("kubeadm upgrade");
    }

    [Theory]
    [InlineData("ready=True\nkubelet=v1.38.2\n", true)]
    [InlineData("ready=True\nkubelet=v1.37.3\n", false)]
    [InlineData("ready=False\nkubelet=v1.38.2\n", false)]
    [InlineData("ready=Unknown\nkubelet=v1.38.2\n", false)]
    [InlineData("ready=True\n", false)]
    public void ReadNodeRuns_OnlyWhenTheNodeIsReady_AndItsKubeletIsTheNewRelease(string answer, bool there)
    {
        KubeadmScripts.ReadNodeRuns(answer, "1.38.2").Should().Be(there);
    }

    [Fact]
    public void NodeRuns_AsksKubernetesAboutThatNode()
    {
        // Act
        string script = KubeadmScripts.NodeRuns("rack-one-cp-1");

        // Assert
        script.Should().StartWith("# entkube: node-runs\n");
        script.Should().Contain("kubectl get node rack-one-cp-1 ").And.Contain(".status.nodeInfo.kubeletVersion");
        FluentActions.Invoking(() => KubeadmScripts.NodeRuns("a; reboot")).Should().Throw<ArgumentException>();
    }
}
