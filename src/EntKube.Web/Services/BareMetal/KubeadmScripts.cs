using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// What every machine of a kubeadm cluster has to agree on: the cluster's name, the address
/// its API is reached on (host and port, without the https), its Kubernetes version, and
/// whether control planes also run ordinary workloads.
/// </summary>
public sealed record KubeadmShape(
    string ClusterName, string ApiHostAndPort, string KubernetesVersion, bool WorkloadsOnControlPlanes, bool SharedApiAddress = false)
{
    /// <summary>The address the control planes share for the API, or null when they share none.</summary>
    public string? SharedAddress => SharedApiAddress ? ApiHostAndPort[..ApiHostAndPort.LastIndexOf(':')] : null;
}

/// <summary>What a machine said about itself when EntKube first looked at it.</summary>
public sealed record KubeadmMachineFacts(
    string Os, string OsVersion, string Hostname, int Cpus, int MemoryMb, string Cgroup, bool OwnsAddress, bool InACluster);

/// <summary>
/// What a machine needs in order to join: a token that lasts half an hour, the hash of the
/// cluster's certificate authority so it joins the right cluster, and, for a control plane
/// only, the key that opens the control plane's shared certificates.
/// </summary>
public sealed record KubeadmJoinMaterial(string Token, string CaHash, string? CertificateKey);

/// <summary>
/// One certificate a control plane holds and the moment it stops being accepted. An authority
/// is one of the cluster's three certificate authorities: they sign the others, last ten
/// years and are not renewed. Everything else lasts a year.
/// </summary>
public sealed record KubeadmCertificate(string Name, DateTime ExpiresAt, bool IsAuthority);

/// <summary>
/// What a control plane said after its certificates were renewed: whether its API answered
/// before, whether it answers again now, and the dates its certificates carry now.
/// </summary>
public sealed record KubeadmRenewal(bool WasReady, bool IsReady, IReadOnlyList<KubeadmCertificate> Certificates);

/// <summary>
/// What a machine said when asked which start this is: the id of this start, whether its
/// kubelet runs, and for a control plane whether its own API server answers (null when
/// nobody asked, as for a worker).
/// </summary>
public sealed record KubeadmStart(string? Id, bool KubeletRuns, bool? ApiAnswers)
{
    /// <summary>Is the machine up, as far as the machine itself can say?</summary>
    public bool IsUp(bool controlPlane) => Id is not null && KubeletRuns && (!controlPlane || ApiAnswers == true);
}

/// <summary>
/// What a machine said about the updates of its operating system: how many wait to be
/// installed, how many of those are security patches, whether it waits for a restart, and
/// when it last asked for new package lists (null when it could not say).
/// </summary>
public sealed record OsPatchReport(int Waiting, int Security, bool RestartNeeded, DateTime? ListsFrom);

/// <summary>
/// The scripts EntKube runs on a machine to make it part of a kubeadm cluster, and the reading
/// of what they print. Nothing here talks to a machine: each method returns the text of a
/// script, so every one of them can be read and tested as text.
///
/// Each script was first run by hand on Ubuntu 24.04 machines with Kubernetes 1.37.3.
///
/// Every value that is written into a script is checked first, and anything that could be read
/// as a second command is refused. The files are written with quoted here-documents, so the
/// shell does not expand what is inside them either.
/// </summary>
public static partial class KubeadmScripts
{
    /// <summary>Where a snapshot waits on a machine between etcd and EntKube. Only the SSH user can read it.</summary>
    public const string TransferDirectory = "/var/lib/entkube-transfer";

    /// <summary>The snapshot's name in <see cref="TransferDirectory"/>.</summary>
    public const string TransferredSnapshot = TransferDirectory + "/etcd.snapshot";

    /// <summary>The addresses pods get. The pod network EntKube installs is told the same.</summary>
    public const string PodSubnet = "10.244.0.0/16";

    private const string ServiceSubnet = "10.96.0.0/12";

    // ──────── Every script ────────

    /// <summary>
    /// A script reaches the machine on the shell's input. So it is wrapped in one function and
    /// run with its own input closed: the shell has then read all of it before it runs any of
    /// it, and no command inside can swallow the rest. It stops at the first thing that fails.
    /// The first line names the step, for whoever reads the machine's logs.
    /// </summary>
    private static string Wrap(string step, string body) =>
        ($"# entkube: {step}\n"
        + "entkube_step() {\n"
        + "set -euo pipefail\n"
        + "export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=a KUBECONFIG=/etc/kubernetes/admin.conf\n"
        + body.Trim() + "\n"
        + "}\n"
        + "entkube_step < /dev/null\n").ReplaceLineEndings("\n");

    // The container runtime can be restarting when a script begins (it was, right after a
    // reset on the real machines). kubeadm gives up at once if it is; we give it a minute.
    private const string WaitForTheRuntime = """
        for attempt in $(seq 1 30); do
          crictl info > /dev/null 2>&1 && break
          sleep 2
        done
        """;

    // Right after a control plane left, the shared API address moves to another one, and for
    // a few seconds nobody answers on it. A script that is about to ask the API waits for it.
    private const string WaitForTheApi = """
        for attempt in $(seq 1 30); do
          kubectl get --raw /readyz > /dev/null 2>&1 && break
          sleep 2
        done
        """;

    // ──────── The shared API address ────────

    /// <summary>
    /// Find the network card that holds this machine's own address. The shared address goes
    /// on the same card: that is the network the other control planes can take it over on.
    /// </summary>
    private static string FindTheNetworkCard(string address, string sharedAddress) => $$"""
        CARD=$(ip -o -4 addr show | awk -v own="{{Address(address)}}" '{ split($4, parts, "/"); if (parts[1] == own) { print $2; exit } }')
        [ -n "$CARD" ] || { echo "No network card on this machine holds {{Address(address)}}, so it cannot answer on the shared API address {{Address(sharedAddress)}}." >&2; exit 1; }
        """;

    /// <summary>
    /// Before kubeadm starts a control plane from nothing: put the shared address on this
    /// machine by hand. kubeadm talks to the cluster through that address while it sets the
    /// cluster up, and what will announce the address afterwards cannot start before the
    /// cluster exists. Nothing when the cluster shares no address.
    /// </summary>
    private static string HoldTheSharedAddress(KubeadmShape shape, string address) => shape.SharedAddress is not { } shared ? "" : $$"""
        {{FindTheNetworkCard(address, shared)}}
        ip addr replace {{Address(shared)}}/32 dev "$CARD"
        """;

    /// <summary>What to do when kubeadm failed while the address was held by hand: let go of it.</summary>
    private static string LetGoOfTheSharedAddress(KubeadmShape shape) => shape.SharedAddress is not { } shared ? "" : $$"""
        ip addr del {{Address(shared)}}/32 dev "$CARD" 2> /dev/null || true;
        """;

    /// <summary>
    /// Once this machine is a control plane: have its kubelet run kube-vip, which holds the
    /// shared address together with the other control planes. They agree through the cluster's
    /// own API which one of them has the address, and another takes it over when that one goes.
    ///
    /// kube-vip writes its own pod description, so it always fits the version that is run.
    /// </summary>
    /// <param name="first">True on a control plane that was just started from nothing: then we wait until the address is really announced.</param>
    private static string AnnounceTheSharedAddress(KubeadmShape shape, string address, bool first)
    {
        if (shape.SharedAddress is not { } shared)
        {
            return "";
        }

        // On the first control plane nothing else can hold the address yet. We wait until
        // kube-vip says it does, and until the API answers there.

        string untilItIsHeld = first
            ? $$"""
              held=no
              for attempt in $(seq 1 60); do
                holder=$(kubectl -n kube-system get lease plndr-cp-lock -o jsonpath='{.spec.holderIdentity}' 2> /dev/null || true)
                if [ -n "$holder" ] && kubectl get --raw /readyz > /dev/null 2>&1; then held=yes; break; fi
                sleep 2
              done
              [ "$held" = yes ] || { echo "The control plane is up, but nothing announces the shared API address {{Address(shared)}}. Look at the kube-vip pod in kube-system on this machine." >&2; exit 1; }
              """
            : "";

        return $$"""
            {{FindTheNetworkCard(address, shared)}}
            ctr -n k8s.io images pull --hosts-dir /etc/containerd/certs.d {{BareMetalPlan.KubeVipImage}} > /var/log/entkube-kube-vip.log 2>&1 || { tail -n 5 /var/log/entkube-kube-vip.log >&2; exit 1; }
            ctr -n k8s.io run --rm --net-host {{BareMetalPlan.KubeVipImage}} entkube-kube-vip-manifest /kube-vip manifest pod               --interface "$CARD" --address {{Address(shared)}} --controlplane --arp --leaderElection               > /etc/kubernetes/entkube/kube-vip.yaml 2>> /var/log/entkube-kube-vip.log || { tail -n 5 /var/log/entkube-kube-vip.log >&2; exit 1; }
            grep -q '^kind: Pod' /etc/kubernetes/entkube/kube-vip.yaml || { echo "kube-vip did not describe a pod for the kubelet to run." >&2; exit 1; }
            install -m 0600 /etc/kubernetes/entkube/kube-vip.yaml /etc/kubernetes/manifests/kube-vip.yaml
            {{untilItIsHeld}}
            """;
    }

    // etcd runs as a container kubeadm started, and its own tools are inside that container.
    private const string EtcdTool = """
        etcd_do() {
          crictl exec "$(crictl ps --name '^etcd$' -q | head -n 1)" etcdctl \
            --cacert /etc/kubernetes/pki/etcd/ca.crt \
            --cert /etc/kubernetes/pki/etcd/healthcheck-client.crt \
            --key /etc/kubernetes/pki/etcd/healthcheck-client.key \
            --endpoints https://127.0.0.1:2379 "$@"
        }
        """;

    // ──────── Looking at a machine before using it ────────

    /// <summary>
    /// Ask a machine what it is, without changing anything on it. Being able to run this at
    /// all also shows that EntKube can sign in and become root.
    /// </summary>
    public static string Probe(string address) => Wrap("probe", $$"""
        . /etc/os-release
        echo "os=${ID:-unknown}"
        echo "version=${VERSION_ID:-unknown}"
        echo "hostname=$(hostname | tr '[:upper:]' '[:lower:]')"
        echo "cpus=$(nproc)"
        echo "memory=$(awk '/MemTotal/{print int($2/1024)}' /proc/meminfo)"
        echo "cgroup=$(stat -fc %T /sys/fs/cgroup)"

        if ip -o addr show | grep -qF " {{Address(address)}}/"; then
          echo "owns-address=yes"
        else
          echo "owns-address=no"
        fi

        if [ -e /etc/kubernetes/kubelet.conf ] || [ -e /etc/kubernetes/admin.conf ] || [ -d /var/lib/etcd/member ]; then
          echo "in-a-cluster=yes"
        else
          echo "in-a-cluster=no"
        fi
        """);

    /// <summary>Read what <see cref="Probe"/> printed. Anything missing reads as unknown, which no rule accepts.</summary>
    public static KubeadmMachineFacts ReadProbe(string output)
    {
        Dictionary<string, string> said = ReadPairs(output);

        string Text(string key) => said.TryGetValue(key, out string? value) ? value : "";

        int Number(string key) => int.TryParse(Text(key), out int value) ? value : 0;

        return new KubeadmMachineFacts(
            Text("os"), Text("version"), Text("hostname"), Number("cpus"), Number("memory"), Text("cgroup"),
            OwnsAddress: Text("owns-address") == "yes",
            InACluster: Text("in-a-cluster") != "no");
    }

    /// <summary>
    /// Can this machine become part of a cluster? Returns null when it can, and otherwise the
    /// reason, in words for the operator. Asked before anything is installed on the machine.
    /// </summary>
    public static string? WhyUnusable(KubeadmMachineFacts facts, string address, bool controlPlane)
    {
        bool supported = (facts.Os, facts.OsVersion) is ("ubuntu", "22.04") or ("ubuntu", "24.04") or ("debian", "12") or ("debian", "13");

        if (!supported)
        {
            string found = facts.Os.Length == 0 ? "something EntKube could not identify" : $"{facts.Os} {facts.OsVersion}";
            return $"The machine at {address} runs {found}. EntKube sets up kubeadm on Ubuntu 22.04 or 24.04, or Debian 12 or 13.";
        }

        if (facts.InACluster)
        {
            return $"The machine at {address} already belongs to a Kubernetes cluster. Take it out of that cluster first, or reinstall it.";
        }

        // The address is what the machine's kubelet and etcd will announce. If the machine is
        // reached through an address that is not its own, the others could not reach it there.

        if (!facts.OwnsAddress)
        {
            return $"{address} is not one of the machine's own addresses. Give the address the machine itself has on the network the cluster uses.";
        }

        if (facts.Cgroup != "cgroup2fs")
        {
            return $"The machine at {address} does not use cgroup v2, which this Kubernetes version needs.";
        }

        if (!HostnameIsUsable().IsMatch(facts.Hostname))
        {
            return $"The machine at {address} is called “{facts.Hostname}”, which cannot be the name of a Kubernetes node. Give it a hostname of lower-case letters, digits and dashes.";
        }

        if (controlPlane && (facts.Cpus < 2 || facts.MemoryMb < 1700))
        {
            return $"The machine at {address} has {facts.Cpus} processor(s) and {facts.MemoryMb} MB of memory. A control plane needs at least two processors and 1700 MB.";
        }

        return null;
    }

    // ──────── Preparing a machine ────────

    /// <summary>
    /// Make a plain Linux machine ready for kubeadm: swap off, the kernel settings Kubernetes
    /// needs, containerd, and the kubelet, kubeadm and kubectl of exactly the cluster's version,
    /// held so that an ordinary system update does not move them. Safe to run again.
    /// </summary>
    /// <param name="mirrors">Where images are pulled from instead, each as <c>registry=address</c>.</param>
    public static string Prepare(string kubernetesVersion, IReadOnlyList<string> mirrors)
    {
        string version = Version(kubernetesVersion);
        string minor = version[..version.LastIndexOf('.')];

        StringBuilder mirrorFiles = new StringBuilder();

        foreach (string mirror in mirrors)
        {
            (string registry, string through) = Mirror(mirror);

            // Docker Hub is the one registry whose real address is not its name.

            string upstream = registry == "docker.io" ? "https://registry-1.docker.io" : $"https://{registry}";
            string underAPath = new Uri(through).AbsolutePath.Trim('/').Length > 0 ? "\n  override_path = true" : "";

            mirrorFiles.Append($$"""
                install -d -m 0755 /etc/containerd/certs.d/{{registry}}
                cat > /etc/containerd/certs.d/{{registry}}/hosts.toml <<'ENTKUBE_EOF'
                server = "{{upstream}}"

                [host."{{through}}"]
                  capabilities = ["pull", "resolve"]{{underAPath}}
                ENTKUBE_EOF

                """);
        }

        return Wrap("prepare", $$"""
            . /etc/os-release
            APT="apt-get -y -qq -o DPkg::Lock::Timeout=300 -o Acquire::Retries=3 -o Acquire::http::Timeout=30"

            # Kubernetes does not run with swap on, now or after a restart.
            swapoff -a
            sed -ri '/^[^#].*\sswap\s/s/^/#/' /etc/fstab

            printf 'overlay\nbr_netfilter\n' > /etc/modules-load.d/entkube-kubernetes.conf
            modprobe overlay
            modprobe br_netfilter

            # The first three let pods reach each other. The rest are what the kubelet insists
            # on when it is told not to change kernel settings by itself.
            cat > /etc/sysctl.d/90-entkube-kubernetes.conf <<'ENTKUBE_EOF'
            net.bridge.bridge-nf-call-iptables = 1
            net.bridge.bridge-nf-call-ip6tables = 1
            net.ipv4.ip_forward = 1
            vm.overcommit_memory = 1
            vm.panic_on_oom = 0
            kernel.panic = 10
            kernel.panic_on_oops = 1
            kernel.keys.root_maxkeys = 1000000
            kernel.keys.root_maxbytes = 25000000
            ENTKUBE_EOF
            sysctl --system > /dev/null

            $APT update
            $APT install ca-certificates curl gpg open-iscsi nfs-common conntrack socat > /dev/null
            install -m 0755 -d /etc/apt/keyrings
            curl -fsSL --retry 3 "https://download.docker.com/linux/$ID/gpg" | gpg --dearmor --yes -o /etc/apt/keyrings/entkube-docker.gpg
            echo "deb [signed-by=/etc/apt/keyrings/entkube-docker.gpg] https://download.docker.com/linux/$ID $VERSION_CODENAME stable" > /etc/apt/sources.list.d/entkube-docker.list
            curl -fsSL --retry 3 "https://pkgs.k8s.io/core:/stable:/v{{minor}}/deb/Release.key" | gpg --dearmor --yes -o /etc/apt/keyrings/entkube-kubernetes.gpg
            echo "deb [signed-by=/etc/apt/keyrings/entkube-kubernetes.gpg] https://pkgs.k8s.io/core:/stable:/v{{minor}}/deb/ /" > /etc/apt/sources.list.d/entkube-kubernetes.list
            $APT update

            $APT install containerd.io cri-tools > /dev/null
            apt-mark unhold kubelet kubeadm kubectl > /dev/null 2>&1 || true
            $APT install "kubelet={{version}}-*" "kubeadm={{version}}-*" "kubectl={{version}}-*" > /dev/null
            apt-mark hold kubelet kubeadm kubectl > /dev/null

            # containerd as the kubelet expects it: cgroups through systemd, and registry
            # mirrors read from one folder.
            install -d -m 0755 /etc/containerd/certs.d
            containerd config default > /etc/containerd/config.toml
            sed -ri 's#^(\s*SystemdCgroup\s*=\s*).*#\1true#' /etc/containerd/config.toml
            sed -ri "s#^(\s*config_path\s*=\s*).*#\1'/etc/containerd/certs.d'#" /etc/containerd/config.toml
            printf 'runtime-endpoint: unix:///run/containerd/containerd.sock\n' > /etc/crictl.yaml
            {{mirrorFiles.ToString().TrimEnd()}}
            systemctl restart containerd
            systemctl enable --now kubelet iscsid > /dev/null 2>&1 || true

            echo "prepared=$(kubeadm version -o short)"
            """);
    }

    // ──────── The first control plane ────────

    /// <summary>
    /// Start the cluster on its first machine. The API server keeps Secrets encrypted with the
    /// cluster's own key, writes an audit log, and answers a stranger only what a health check
    /// or a joining machine needs.
    /// </summary>
    public static string Init(KubeadmShape shape, string address, string encryptionKey) => Wrap("init", $$"""
        {{WaitForTheRuntime}}
        {{ControlPlaneFiles(encryptionKey)}}
        {{ClusterConfiguration(shape, address)}}
        {{HoldTheSharedAddress(shape, address)}}
        kubeadm init --config /etc/kubernetes/entkube/kubeadm.yaml > /var/log/entkube-kubeadm-init.log 2>&1 || { {{LetGoOfTheSharedAddress(shape)}} tail -n 25 /var/log/entkube-kubeadm-init.log >&2; exit 1; }
        {{AnnounceTheSharedAddress(shape, address, first: true)}}
        echo "initialised=$(hostname | tr '[:upper:]' '[:lower:]')"
        """);

    /// <summary>The administrator's kubeconfig, from a control plane.</summary>
    public static string ReadKubeconfig() => Wrap("read-kubeconfig", "cat /etc/kubernetes/admin.conf");

    /// <summary>
    /// The cluster's identity, from a control plane: its certificate authorities and the key
    /// that signs service-account tokens, packed as one line. With these in the vault the
    /// control plane can be rebuilt as the same cluster; without them it would be a new one
    /// that no worker and no kubeconfig knows.
    /// </summary>
    public static string ReadIdentity() => Wrap("read-identity", """
        tar -C /etc/kubernetes -cz pki/ca.crt pki/ca.key pki/sa.key pki/sa.pub pki/front-proxy-ca.crt pki/front-proxy-ca.key pki/etcd/ca.crt pki/etcd/ca.key | base64 -w0
        """);

    /// <summary>
    /// The three files every control plane's API server is told to read. They must be the same
    /// on each of them, above all the encryption key: a control plane with another key could
    /// not read what the others wrote.
    /// </summary>
    private static string ControlPlaneFiles(string encryptionKey) => $$"""
        install -d -m 0700 /etc/kubernetes/entkube /var/log/kubernetes/audit
        umask 077

        cat > /etc/kubernetes/entkube/encryption.yaml <<'ENTKUBE_EOF'
        apiVersion: apiserver.config.k8s.io/v1
        kind: EncryptionConfiguration
        resources:
          - resources: ["secrets"]
            providers:
              - secretbox:
                  keys:
                    - name: entkube-1
                      secret: {{Base64(encryptionKey, "encryption key")}}
              - identity: {}
        ENTKUBE_EOF

        cat > /etc/kubernetes/entkube/audit-policy.yaml <<'ENTKUBE_EOF'
        apiVersion: audit.k8s.io/v1
        kind: Policy
        omitStages: ["RequestReceived"]
        rules:
          - level: None
            nonResourceURLs: ["/healthz*", "/livez*", "/readyz*", "/metrics", "/version"]
          - level: None
            verbs: ["get", "list", "watch"]
            users: ["system:kube-proxy", "system:kube-scheduler", "system:kube-controller-manager", "system:apiserver"]
          - level: None
            verbs: ["get", "list", "watch"]
            userGroups: ["system:nodes"]
          - level: Metadata
        ENTKUBE_EOF

        cat > /etc/kubernetes/entkube/authentication.yaml <<'ENTKUBE_EOF'
        apiVersion: apiserver.config.k8s.io/v1
        kind: AuthenticationConfiguration
        anonymous:
          enabled: true
          conditions:
            - path: /livez
            - path: /readyz
            - path: /healthz
            - path: /api/v1/namespaces/kube-public/configmaps/cluster-info
        ENTKUBE_EOF
        """;

    /// <summary>What kubeadm is told about the cluster and about this machine's place in it.</summary>
    private static string ClusterConfiguration(KubeadmShape shape, string address)
    {
        // Without a word about taints kubeadm keeps ordinary workloads off a control plane.
        // An empty list is how it is told not to.

        string taints = shape.WorkloadsOnControlPlanes ? "\n  taints: []" : "";

        return $$"""
            cat > /etc/kubernetes/entkube/kubeadm.yaml <<'ENTKUBE_EOF'
            apiVersion: kubeadm.k8s.io/v1beta4
            kind: InitConfiguration
            localAPIEndpoint:
              advertiseAddress: "{{Address(address)}}"
              bindPort: 6443
            nodeRegistration:
              kubeletExtraArgs:
                - name: node-ip
                  value: "{{Address(address)}}"{{taints}}
            ---
            apiVersion: kubeadm.k8s.io/v1beta4
            kind: ClusterConfiguration
            clusterName: "{{ClusterName(shape.ClusterName)}}"
            kubernetesVersion: "v{{Version(shape.KubernetesVersion)}}"
            controlPlaneEndpoint: "{{ApiAddress(shape.ApiHostAndPort)}}"
            networking:
              podSubnet: "{{PodSubnet}}"
              serviceSubnet: "{{ServiceSubnet}}"
            apiServer:
              extraArgs:
                - name: encryption-provider-config
                  value: /etc/kubernetes/entkube/encryption.yaml
                - name: authentication-config
                  value: /etc/kubernetes/entkube/authentication.yaml
                - name: audit-policy-file
                  value: /etc/kubernetes/entkube/audit-policy.yaml
                - name: audit-log-path
                  value: /var/log/kubernetes/audit/audit.log
                - name: audit-log-maxage
                  value: "30"
                - name: audit-log-maxbackup
                  value: "10"
                - name: audit-log-maxsize
                  value: "100"
                - name: profiling
                  value: "false"
              extraVolumes:
                - name: entkube
                  hostPath: /etc/kubernetes/entkube
                  mountPath: /etc/kubernetes/entkube
                  readOnly: true
                  pathType: Directory
                - name: audit
                  hostPath: /var/log/kubernetes/audit
                  mountPath: /var/log/kubernetes/audit
                  readOnly: false
                  pathType: DirectoryOrCreate
            controllerManager:
              extraArgs:
                - name: profiling
                  value: "false"
            scheduler:
              extraArgs:
                - name: profiling
                  value: "false"
            ---
            apiVersion: kubelet.config.k8s.io/v1beta1
            kind: KubeletConfiguration
            cgroupDriver: systemd
            readOnlyPort: 0
            protectKernelDefaults: true
            ENTKUBE_EOF
            """;
    }

    // ──────── Joining ────────

    /// <summary>
    /// Run on a control plane that is up: make what one machine needs to join. For a control
    /// plane the shared certificates are put where the joiner can fetch them, locked with a key
    /// made for this one join.
    /// </summary>
    public static string JoinMaterial(bool forControlPlane)
    {
        string certificates = forControlPlane
            ? """
              CERTKEY=$(kubeadm certs certificate-key)
              kubeadm init phase upload-certs --upload-certs --certificate-key "$CERTKEY" > /dev/null 2>&1
              echo "certkey=$CERTKEY"
              """
            : "";

        return Wrap("join-material", $$"""
            {{WaitForTheApi}}
            {{certificates}}
            echo "token=$(kubeadm token create --ttl 30m)"
            echo "hash=sha256:$(openssl x509 -pubkey -noout -in /etc/kubernetes/pki/ca.crt | openssl pkey -pubin -outform der | openssl dgst -sha256 -hex | awk '{print $NF}')"
            """);
    }

    /// <summary>Read what <see cref="JoinMaterial"/> printed, or null when it is not all there.</summary>
    public static KubeadmJoinMaterial? ReadJoinMaterial(string output)
    {
        Dictionary<string, string> said = ReadPairs(output);

        bool complete = said.TryGetValue("token", out string? token) && TokenShape().IsMatch(token)
            && said.TryGetValue("hash", out string? hash) && HashShape().IsMatch(hash);

        if (!complete)
        {
            return null;
        }

        string? certificateKey = said.TryGetValue("certkey", out string? key) && CertificateKeyShape().IsMatch(key) ? key : null;

        return new KubeadmJoinMaterial(said["token"], said["hash"], certificateKey);
    }

    /// <summary>
    /// Make a prepared machine join. With an encryption key it joins as a control plane, and
    /// first gets the files its API server reads; without one it joins as a worker. The file
    /// that holds the token is removed again as soon as the machine is in.
    /// </summary>
    public static string Join(KubeadmShape shape, string address, KubeadmJoinMaterial material, string? encryptionKey)
    {
        bool asControlPlane = material.CertificateKey is not null;

        if (asControlPlane && encryptionKey is null)
        {
            throw new ArgumentException("A control plane cannot join without the cluster's encryption key.", nameof(encryptionKey));
        }

        if (!TokenShape().IsMatch(material.Token) || !HashShape().IsMatch(material.CaHash)
            || (material.CertificateKey is not null && !CertificateKeyShape().IsMatch(material.CertificateKey)))
        {
            throw new ArgumentException("The join material is not what kubeadm produces.", nameof(material));
        }

        string taints = asControlPlane && shape.WorkloadsOnControlPlanes ? "\n  taints: []" : "";

        string controlPlane = asControlPlane
            ? $$"""

              controlPlane:
                localAPIEndpoint:
                  advertiseAddress: "{{Address(address)}}"
                  bindPort: 6443
                certificateKey: "{{material.CertificateKey}}"
              """
            : "";

        return Wrap("join", $$"""
            {{WaitForTheRuntime}}
            {{(asControlPlane ? ControlPlaneFiles(encryptionKey!) : "install -d -m 0700 /etc/kubernetes/entkube\numask 077")}}

            cat > /etc/kubernetes/entkube/join.yaml <<'ENTKUBE_EOF'
            apiVersion: kubeadm.k8s.io/v1beta4
            kind: JoinConfiguration
            discovery:
              bootstrapToken:
                apiServerEndpoint: "{{ApiAddress(shape.ApiHostAndPort)}}"
                token: "{{material.Token}}"
                caCertHashes: ["{{material.CaHash}}"]
            nodeRegistration:
              kubeletExtraArgs:
                - name: node-ip
                  value: "{{Address(address)}}"{{taints}}{{controlPlane}}
            ENTKUBE_EOF

            joined=yes
            kubeadm join --config /etc/kubernetes/entkube/join.yaml > /var/log/entkube-kubeadm-join.log 2>&1 || joined=no
            rm -f /etc/kubernetes/entkube/join.yaml

            if [ "$joined" = no ]; then
              tail -n 25 /var/log/entkube-kubeadm-join.log >&2
              exit 1
            fi

            {{(asControlPlane ? AnnounceTheSharedAddress(shape, address, first: false) : "")}}

            echo "joined=$(hostname | tr '[:upper:]' '[:lower:]')"
            """);
    }

    // ──────── etcd ────────

    /// <summary>
    /// Run on a control plane: who holds a seat in etcd, and which of them answer. One machine
    /// can say both, because etcd asks the others for it.
    /// </summary>
    public static string EtcdView() => Wrap("etcd-view", $$"""
        {{EtcdTool}}
        etcd_do member list -w simple
        echo ---
        etcd_do endpoint health --cluster -w json --command-timeout=5s 2> /dev/null || true
        """);

    /// <summary>
    /// Read what <see cref="EtcdView"/> printed into the members EntKube's rules work with.
    /// A member is healthy only when etcd said so in so many words: a member that is missing
    /// from the health answer, or an answer that cannot be read, counts as not answering.
    /// </summary>
    public static IReadOnlyList<EtcdMember> ReadEtcd(string output)
    {
        string[] lines = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries);
        HashSet<string> healthy = [];

        string? health = lines.SkipWhile(line => line != "---").FirstOrDefault(line => line.StartsWith('['));

        if (health is not null)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(health);

                foreach (JsonElement endpoint in document.RootElement.EnumerateArray())
                {
                    bool well = endpoint.TryGetProperty("health", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
                    string? host = endpoint.TryGetProperty("endpoint", out JsonElement url) ? HostOf(url.GetString()) : null;

                    if (well && host is not null)
                    {
                        healthy.Add(host);
                    }
                }
            }
            catch (JsonException)
            {
                // Nobody is healthy that etcd did not vouch for.
            }
        }

        List<EtcdMember> members = [];

        foreach (string line in lines.TakeWhile(line => line != "---"))
        {
            // id, status, name, peer address, client address, learner

            string[] fields = line.Split(',', StringSplitOptions.TrimEntries);

            if (fields.Length < 6 || !MemberIdShape().IsMatch(fields[0]))
            {
                continue;
            }

            string? address = HostOf(fields[3]);

            if (address is null)
            {
                continue;
            }

            string name = fields[2].Length > 0 ? fields[2] : address;
            bool learner = fields[^1] == "true";

            members.Add(new EtcdMember(fields[0], name, address, learner, healthy.Contains(address)));
        }

        return members;
    }

    /// <summary>Run on a living control plane: take a seat away from etcd.</summary>
    public static string EtcdRemoveMember(string memberId)
    {
        if (!MemberIdShape().IsMatch(memberId))
        {
            throw new ArgumentException($"“{memberId}” is not an etcd member id.", nameof(memberId));
        }

        return Wrap("etcd-remove-member", $$"""
            {{EtcdTool}}
            etcd_do member remove {{memberId}}
            """);
    }

    /// <summary>
    /// Run on a healthy control plane: have etcd write a copy of itself, and leave it where
    /// the SSH user, and nobody else, can fetch it.
    /// </summary>
    public static string Snapshot() => Wrap("snapshot", $$"""
        {{EtcdTool}}
        rm -f /var/lib/etcd/entkube-snapshot.db
        etcd_do snapshot save /var/lib/etcd/entkube-snapshot.db > /dev/null 2>&1
        install -d -m 0700 -o "${SUDO_USER:-root}" {{TransferDirectory}}
        mv -f /var/lib/etcd/entkube-snapshot.db {{TransferredSnapshot}}
        chown "${SUDO_USER:-root}" {{TransferredSnapshot}}
        chmod 0600 {{TransferredSnapshot}}
        echo "bytes=$(stat -c %s {{TransferredSnapshot}})"
        """);

    /// <summary>Make the folder a snapshot is uploaded into, before a rebuild.</summary>
    public static string OpenTransfer() => Wrap("open-transfer", $$"""
        rm -rf {{TransferDirectory}}
        install -d -m 0700 -o "${SUDO_USER:-root}" {{TransferDirectory}}
        """);

    /// <summary>Remove the snapshot from the machine once EntKube has it.</summary>
    public static string CloseTransfer() => Wrap("close-transfer", $"rm -rf {TransferDirectory}");

    /// <summary>
    /// Rebuild the control plane on one machine from a snapshot that was uploaded to it. The
    /// machine gets the cluster's identity back, etcd's data is restored from the snapshot as
    /// a cluster of one, and kubeadm starts a control plane on top of that data.
    /// </summary>
    /// <param name="identity">What <see cref="ReadIdentity"/> printed when the cluster was made.</param>
    public static string Rebuild(KubeadmShape shape, string address, string encryptionKey, string identity) => Wrap("rebuild", $$"""
        {{WaitForTheRuntime}}
        {{ControlPlaneFiles(encryptionKey)}}
        {{ClusterConfiguration(shape, address)}}

        base64 -d <<'ENTKUBE_EOF' | tar -C /etc/kubernetes -xz
        {{Base64(identity, "identity")}}
        ENTKUBE_EOF

        # etcd's own restore tool is in etcd's image, so that is where it is run.
        NODE=$(hostname | tr '[:upper:]' '[:lower:]')
        IMAGE=$(kubeadm config images list --config /etc/kubernetes/entkube/kubeadm.yaml 2> /dev/null | grep '/etcd:')
        ctr -n k8s.io images pull "$IMAGE" > /dev/null
        rm -rf /var/lib/etcd {{TransferDirectory}}/etcd
        ctr -n k8s.io run --rm --mount type=bind,src={{TransferDirectory}},dst=/work,options=rbind:rw "$IMAGE" entkube-etcd-restore \
          etcdutl snapshot restore /work/etcd.snapshot --data-dir /work/etcd --name "$NODE" \
          --initial-cluster "$NODE=https://{{Address(address)}}:2380" --initial-advertise-peer-urls "https://{{Address(address)}}:2380" \
          > /var/log/entkube-etcd-restore.log 2>&1 || { tail -n 15 /var/log/entkube-etcd-restore.log >&2; exit 1; }
        mv {{TransferDirectory}}/etcd /var/lib/etcd
        chmod 0700 /var/lib/etcd

        {{HoldTheSharedAddress(shape, address)}}
        kubeadm init --config /etc/kubernetes/entkube/kubeadm.yaml --ignore-preflight-errors=DirAvailable--var-lib-etcd > /var/log/entkube-kubeadm-init.log 2>&1 || { {{LetGoOfTheSharedAddress(shape)}} tail -n 25 /var/log/entkube-kubeadm-init.log >&2; exit 1; }
        {{AnnounceTheSharedAddress(shape, address, first: true)}}
        rm -rf {{TransferDirectory}}
        echo "rebuilt=$NODE"
        """);

    // ──────── Nodes ────────

    /// <summary>Run on a control plane: move a node's workloads elsewhere before the machine leaves.</summary>
    public static string Drain(string nodeName) => Wrap("drain", $"""
        {WaitForTheApi}
        kubectl drain {NodeName(nodeName)} --ignore-daemonsets --delete-emptydir-data --force --timeout=180s > /dev/null 2>&1
        """);

    /// <summary>Run on a control plane: take a machine that has left out of the list of nodes.</summary>
    public static string DeleteNode(string nodeName) => Wrap("delete-node", $"""
        {WaitForTheApi}
        kubectl delete node {NodeName(nodeName)} --ignore-not-found --timeout=60s > /dev/null
        """);

    /// <summary>
    /// Take the cluster off a machine: what kubeadm set up, the cluster's keys, etcd's data and
    /// the pod network's leftovers. The packages stay; the machine is the customer's. The
    /// firewall is left alone too: on a machine that drops by default, emptying it would cut
    /// EntKube off in the middle of the script.
    /// </summary>
    /// <param name="shape">The cluster the machine is leaving. When its control planes share the API address, the machine lets go of it too.</param>
    public static string Reset(KubeadmShape? shape = null) => Wrap("reset", $$"""
        kubeadm reset -f > /var/log/entkube-kubeadm-reset.log 2>&1 || true
        rm -rf /etc/cni/net.d /etc/kubernetes/entkube /var/lib/etcd {{TransferDirectory}} /root/.kube
        {{DropTheSharedAddress(shape)}}

        for link in cilium_host cilium_net cilium_vxlan flannel.1 cni0 kube-ipvs0; do
          ip link delete "$link" 2> /dev/null || true
        done

        echo "reset=yes"
        """);

    /// <summary>
    /// What announced the shared address is stopped with everything else, and may not have had
    /// the time to take the address off the machine. A machine that kept it would go on
    /// answering for a cluster it has left.
    /// </summary>
    private static string DropTheSharedAddress(KubeadmShape? shape) => shape?.SharedAddress is not { } shared ? "" : $$"""
        for card in $(ip -o -4 addr show | awk -v shared="{{Address(shared)}}" '{ split($4, parts, "/"); if (parts[1] == shared) print $2 }'); do
          ip addr del {{Address(shared)}}/32 dev "$card" 2> /dev/null || true
        done
        """;

    // ──────── Certificates ────────

    // Print one line per certificate on this control plane: what it is, its name, and the
    // second it runs out. The ones in files are read as they are; the four kubeconfigs carry
    // theirs inside. Only reads.
    private const string PrintTheCertificateDates = """
        runs_out() { date -u -d "$(openssl x509 -noout -enddate | cut -d= -f2)" +%s; }

        for file in $(find /etc/kubernetes/pki -name '*.crt' | sort); do
          case "$file" in
            */ca.crt|*/front-proxy-ca.crt) kind=authority ;;
            *) kind=certificate ;;
          esac
          echo "$kind ${file#/etc/kubernetes/} $(runs_out < "$file")"
        done

        for name in admin super-admin controller-manager scheduler; do
          [ -e "/etc/kubernetes/$name.conf" ] || continue
          echo "certificate $name.conf $(awk '/client-certificate-data:/{print $2}' "/etc/kubernetes/$name.conf" | base64 -d | runs_out)"
        done
        """;

    /// <summary>
    /// Run on a control plane: when does each of its certificates run out? kubeadm gives them
    /// a year. Nothing is changed on the machine.
    /// </summary>
    public static string CertificateDates() => Wrap("certificate-dates", PrintTheCertificateDates);

    /// <summary>
    /// Read what <see cref="CertificateDates"/> printed. A line that is not exactly a
    /// certificate and its date is left out: what could not be read is not known.
    /// </summary>
    public static IReadOnlyList<KubeadmCertificate> ReadCertificates(string output)
    {
        List<KubeadmCertificate> certificates = [];

        foreach (string line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] words = line.Split(' ');
            bool isOne = words.Length == 3 && words[0] is "certificate" or "authority";

            if (isOne && long.TryParse(words[2], out long second) && second > 0)
            {
                certificates.Add(new KubeadmCertificate(words[1], DateTimeOffset.FromUnixTimeSeconds(second).UtcDateTime, words[0] == "authority"));
            }
        }

        return certificates;
    }

    /// <summary>
    /// The day the first of these certificates runs out, or null when there is none to go by.
    /// The authorities do not count: renewing does nothing for them.
    /// </summary>
    public static DateTime? SoonestExpiry(IEnumerable<KubeadmCertificate> certificates)
    {
        List<DateTime> dates = certificates.Where(c => !c.IsAuthority).Select(c => c.ExpiresAt).ToList();
        return dates.Count == 0 ? null : dates.Min();
    }

    /// <summary>
    /// Run on a control plane: give it a new year of certificates, and have what runs the
    /// control plane on it start using them.
    ///
    /// kubeadm writes the new certificates from the authorities' keys on the machine; it does
    /// not need the cluster's API for that (tried with the API server stopped). The API
    /// server, etcd, the controller manager and the scheduler read their certificates when
    /// they start, so each is stopped, and the kubelet starts it again within seconds. On the
    /// test machines a control plane answered again about a minute after it was stopped.
    ///
    /// The script says whether this machine's own API server answered before, and whether it
    /// answers again afterwards. Whoever runs this on one control plane after the other
    /// decides from that whether to go on.
    /// </summary>
    public static string RenewCertificates(KubeadmShape shape, string address)
    {
        // What announces a shared API address signs in with the administrator's certificate.
        // It read that when it started, like the others.

        string restarted = "etcd kube-apiserver kube-controller-manager kube-scheduler" + (shape.SharedAddress is null ? "" : " kube-vip");

        return Wrap("renew-certificates", $$"""
            {{WaitForTheRuntime}}

            # Ask this machine itself, not the cluster's API address: behind that, another
            # control plane would answer for it.
            ready() { kubectl --server "https://{{Address(address)}}:6443" --request-timeout=5s get --raw /readyz > /dev/null 2>&1; }

            if ready; then echo "was-ready=yes"; else echo "was-ready=no"; fi

            kubeadm certs renew all > /var/log/entkube-kubeadm-renew.log 2>&1 || { tail -n 25 /var/log/entkube-kubeadm-renew.log >&2; exit 1; }
            echo "renewed=yes"

            # Stop them together. Each gets twenty seconds to finish what it is doing.
            for name in {{restarted}}; do
              for id in $(crictl ps --name "^$name\$" -q); do
                crictl stop --timeout 20 "$id" > /dev/null 2>&1 &
              done
            done
            wait

            all_running() {
              for name in {{restarted}}; do
                [ -n "$(crictl ps --name "^$name\$" --state Running -q)" ] || return 1
              done
            }

            came_back=no
            for attempt in $(seq 1 90); do
              if all_running && ready; then came_back=yes; break; fi
              sleep 2
            done
            echo "ready=$came_back"

            {{PrintTheCertificateDates}}
            """);
    }

    /// <summary>
    /// Read what <see cref="RenewCertificates"/> printed. Only a plain "yes" counts as one:
    /// an answer that was cut short reads as a machine that did not come back.
    /// </summary>
    public static KubeadmRenewal ReadRenewal(string output)
    {
        Dictionary<string, string> said = ReadPairs(output);

        bool Yes(string key) => said.TryGetValue(key, out string? value) && value == "yes";

        return new KubeadmRenewal(Yes("was-ready"), Yes("ready"), ReadCertificates(output));
    }

    // ──────── Restarting a machine ────────

    /// <summary>
    /// Ask a machine which start this is, and whether it is up. Every start of a Linux
    /// machine has an id of its own. A machine that was told to restart goes on answering for
    /// some seconds while it winds down, so "it answers" does not mean "it is back": another
    /// id does. A control plane is also asked whether its own API server answers.
    /// </summary>
    public static string LookAtStart(string address, bool controlPlane)
    {
        // This machine itself is asked, not the cluster's API address: behind that, another
        // control plane would answer for it.

        string api = controlPlane
            ? $$"""
              if kubectl --server "https://{{Address(address)}}:6443" --request-timeout=5s get --raw /readyz > /dev/null 2>&1; then echo "api=yes"; else echo "api=no"; fi
              """
            : "";

        return Wrap("look-at-start", $$"""
            echo "start=$(cat /proc/sys/kernel/random/boot_id)"
            if systemctl is-active --quiet kubelet; then echo "kubelet=yes"; else echo "kubelet=no"; fi
            {{api}}
            """);
    }

    /// <summary>
    /// Read what <see cref="LookAtStart"/> printed. Only a plain "yes" counts as one: an
    /// answer that was cut short reads as a machine that is not up yet.
    /// </summary>
    public static KubeadmStart ReadStart(string output)
    {
        Dictionary<string, string> said = ReadPairs(output);

        string? id = said.TryGetValue("start", out string? start) && start.Length > 0 ? start : null;
        bool kubelet = said.TryGetValue("kubelet", out string? runs) && runs == "yes";
        bool? api = said.TryGetValue("api", out string? answers) ? answers == "yes" : null;

        return new KubeadmStart(id, kubelet, api);
    }

    /// <summary>
    /// Tell a machine to restart. The order is left with the machine's own service manager,
    /// to carry out three seconds later: a machine that went down in the middle of our
    /// connection would look like one we could not reach, and we would not know whether it
    /// took the order. It shuts down in order; nothing is cut off.
    /// </summary>
    public static string Restart() => Wrap("restart", """
        systemd-run --quiet --collect --on-active=3 --timer-property=AccuracySec=1s systemctl reboot
        echo "ordered=yes"
        """);

    /// <summary>Did the machine say it took the order to restart?</summary>
    public static bool TookTheOrder(string output) =>
        ReadPairs(output).TryGetValue("ordered", out string? ordered) && ordered == "yes";

    /// <summary>
    /// Run on a control plane: ask Kubernetes whether a machine's node is ready for work. A
    /// machine is up some time before its node is: the kubelet has to report in, and the pod
    /// network has to start on it.
    /// </summary>
    public static string NodeIsReady(string nodeName) => Wrap("node-is-ready", $$"""
        {{WaitForTheApi}}
        echo "ready=$(kubectl get node {{NodeName(nodeName)}} --request-timeout=10s -o jsonpath='{.status.conditions[?(@.type=="Ready")].status}')"
        """);

    /// <summary>Read what <see cref="NodeIsReady"/> printed. Kubernetes says True, False or Unknown.</summary>
    public static bool ReadNodeIsReady(string output) =>
        ReadPairs(output).TryGetValue("ready", out string? ready) && ready == "True";

    // ──────── Upgrading Kubernetes ────────

    private const string Apt = """
        APT="apt-get -y -qq -o DPkg::Lock::Timeout=300 -o Acquire::Retries=3 -o Acquire::http::Timeout=30"
        """;

    /// <summary>
    /// Ask a machine which Kubernetes its kubelet is. The kubelet is the last thing an
    /// upgrade changes on a machine, so a machine whose kubelet is the new release has had
    /// the whole upgrade.
    /// </summary>
    public static string KubeletRuns() => Wrap("kubelet-runs", """
        echo "kubelet=$(kubelet --version | awk '{print $2}')"
        """);

    /// <summary>Read what <see cref="KubeletRuns"/> printed, as a release like 1.37.3, or null when it is not one.</summary>
    public static string? ReadKubeletRuns(string output) =>
        ReadPairs(output).TryGetValue("kubelet", out string? said) && IsVersion(said.TrimStart('v')) ? said.TrimStart('v') : null;

    /// <summary>
    /// The first half of a machine's upgrade: the new kubeadm, and what kubeadm then does.
    ///
    /// The packages of each minor release come from their own source, so the source is
    /// pointed at the new one first. Then kubeadm is installed alone; the kubelet stays as
    /// it is until the work has been moved off the machine.
    ///
    /// On a control plane kubeadm is asked what the cluster as a whole has been upgraded to.
    /// While that is not yet the new release, this machine is the first, and it upgrades the
    /// cluster: the control-plane pods on this machine, and what all machines share. Every
    /// control plane after it, and every worker, only brings itself in line with that.
    /// </summary>
    public static string UpgradeKubeadm(string kubernetesVersion, bool controlPlane)
    {
        string version = Version(kubernetesVersion);
        string minor = version[..version.LastIndexOf('.')];

        string inLine = """
            kubeadm upgrade node > /var/log/entkube-kubeadm-upgrade.log 2>&1 || { tail -n 20 /var/log/entkube-kubeadm-upgrade.log >&2; exit 1; }
            echo "upgraded=machine"
            """;

        string asAControlPlane = $$"""
            {{WaitForTheApi}}
            cluster=$(kubectl -n kube-system get configmap kubeadm-config --request-timeout=10s -o jsonpath='{.data.ClusterConfiguration}' | awk '$1 == "kubernetesVersion:" {print $2}')

            if [ "$cluster" != "v{{version}}" ]; then
              kubeadm upgrade apply "v{{version}}" --yes > /var/log/entkube-kubeadm-upgrade.log 2>&1 || { tail -n 20 /var/log/entkube-kubeadm-upgrade.log >&2; exit 1; }
              echo "upgraded=cluster"
            else
              {{inLine.ReplaceLineEndings("\n  ")}}
            fi
            """;

        return Wrap("upgrade-kubeadm", $$"""
            {{Apt}}
            curl -fsSL --retry 3 "https://pkgs.k8s.io/core:/stable:/v{{minor}}/deb/Release.key" | gpg --dearmor --yes -o /etc/apt/keyrings/entkube-kubernetes.gpg
            echo "deb [signed-by=/etc/apt/keyrings/entkube-kubernetes.gpg] https://pkgs.k8s.io/core:/stable:/v{{minor}}/deb/ /" > /etc/apt/sources.list.d/entkube-kubernetes.list
            $APT update
            apt-mark unhold kubeadm > /dev/null 2>&1 || true
            $APT install "kubeadm={{version}}-*" > /dev/null
            apt-mark hold kubeadm > /dev/null

            {{(controlPlane ? asAControlPlane : inLine)}}
            """);
    }

    /// <summary>What <see cref="UpgradeKubeadm"/> did: upgraded the cluster as a whole, or brought this machine in line. Null when it said neither.</summary>
    public static string? ReadUpgraded(string output) =>
        ReadPairs(output).TryGetValue("upgraded", out string? what) && what is "cluster" or "machine" ? what : null;

    /// <summary>
    /// The second half: the new kubelet and kubectl, and the kubelet started again. The pods
    /// on the machine keep running through a kubelet restart, but their containers are
    /// started again when the new kubelet sees them differently, which is why the work is
    /// moved off the machine before this.
    /// </summary>
    public static string UpgradeKubelet(string kubernetesVersion)
    {
        string version = Version(kubernetesVersion);

        return Wrap("upgrade-kubelet", $$"""
            {{Apt}}
            apt-mark unhold kubelet kubectl > /dev/null 2>&1 || true
            $APT install "kubelet={{version}}-*" "kubectl={{version}}-*" > /dev/null
            apt-mark hold kubelet kubectl > /dev/null
            systemctl daemon-reload
            systemctl restart kubelet
            echo "kubelet=$(kubelet --version | awk '{print $2}')"
            """);
    }

    /// <summary>
    /// Run on a control plane: ask Kubernetes whether a machine's node is ready, and which
    /// kubelet it has reported in with. After an upgrade both have to be right: a node can
    /// stay "ready" for a while on the word of the kubelet that was just stopped.
    /// </summary>
    public static string NodeRuns(string nodeName) => Wrap("node-runs", $$"""
        {{WaitForTheApi}}
        echo "ready=$(kubectl get node {{NodeName(nodeName)}} --request-timeout=10s -o jsonpath='{.status.conditions[?(@.type=="Ready")].status}')"
        echo "kubelet=$(kubectl get node {{NodeName(nodeName)}} --request-timeout=10s -o jsonpath='{.status.nodeInfo.kubeletVersion}')"
        """);

    /// <summary>Read what <see cref="NodeRuns"/> printed: is the node ready, and on this release?</summary>
    public static bool ReadNodeRuns(string output, string kubernetesVersion) =>
        ReadNodeIsReady(output) && ReadKubeletRuns(output) == kubernetesVersion;

    // ──────── Checking what goes into a script ────────

    // ──────── Patches of the operating system ────────

    /// <summary>
    /// Ask a machine which updates of its operating system wait, without changing anything
    /// on it.
    ///
    /// apt is asked to rehearse a full upgrade (<c>-s</c>): it prints one line beginning
    /// with "Inst" for each package it would install, and names where the package comes
    /// from, which is how a security patch is told from the rest. The kubelet, kubeadm and
    /// kubectl are held, so apt leaves them out: Kubernetes is upgraded from EntKube, never
    /// by a system update. The rehearsal takes no lock, so it does not hold up whoever is
    /// installing something on the machine at that moment.
    ///
    /// The machine waits for a restart when a package said so by leaving
    /// <c>/var/run/reboot-required</c>, or when a newer kernel is installed than the one
    /// that runs.
    ///
    /// The machine's package lists are not refreshed. So the answer is as new as the
    /// machine's own last look, and the script says when that was.
    /// </summary>
    public static string OsPatches() => Wrap("os-patches", """
        plan=$(apt-get -s -o Debug::NoLocking=true dist-upgrade)
        echo "waiting=$(printf '%s\n' "$plan" | grep -c '^Inst ' || true)"
        echo "security=$(printf '%s\n' "$plan" | grep '^Inst ' | grep -ci 'security' || true)"

        newest=$(ls /boot/vmlinuz-* 2> /dev/null | sed 's|^/boot/vmlinuz-||' | sort -V | tail -n 1)

        if [ -e /var/run/reboot-required ] || { [ -n "$newest" ] && [ "$newest" != "$(uname -r)" ]; }; then
          echo "restart=yes"
        else
          echo "restart=no"
        fi

        lists=/var/lib/apt/periodic/update-success-stamp
        [ -e "$lists" ] || lists=/var/lib/apt/lists/partial
        echo "lists-from=$(stat -c %Y "$lists" 2> /dev/null || echo unknown)"
        """);

    /// <summary>
    /// Read what <see cref="OsPatches"/> printed. An answer that does not say all three
    /// things plainly is no answer: a machine that was cut short has not said that nothing
    /// waits.
    /// </summary>
    public static OsPatchReport? ReadOsPatches(string output)
    {
        Dictionary<string, string> said = ReadPairs(output);

        bool counted = said.TryGetValue("waiting", out string? waitingText) && int.TryParse(waitingText, out int _)
            && said.TryGetValue("security", out string? securityText) && int.TryParse(securityText, out int _);

        if (!counted || !said.TryGetValue("restart", out string? restart) || restart is not ("yes" or "no"))
        {
            return null;
        }

        int waiting = int.Parse(said["waiting"]);
        int security = int.Parse(said["security"]);

        if (waiting < 0 || security < 0)
        {
            return null;
        }

        DateTime? listsFrom = said.TryGetValue("lists-from", out string? stamp) && long.TryParse(stamp, out long seconds) && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;

        return new OsPatchReport(waiting, security, restart == "yes", listsFrom);
    }

    private static Dictionary<string, string> ReadPairs(string output)
    {
        Dictionary<string, string> said = [];

        foreach (string line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int at = line.IndexOf('=');

            if (at > 0)
            {
                said[line[..at]] = line[(at + 1)..];
            }
        }

        return said;
    }

    private static string? HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ? parsed.Host.Trim('[', ']') : null;

    /// <summary>Is this an address a machine can have? Names are not accepted: see <see cref="WhyUnusable"/>.</summary>
    public static bool IsAddress(string text) => IPAddress.TryParse(text, out IPAddress? parsed) && parsed.ToString() == text;

    /// <summary>Is this a Kubernetes version written as 1.37.3?</summary>
    public static bool IsVersion(string text) => VersionShape().IsMatch(text);

    /// <summary>Is this a name kubeadm accepts for a cluster?</summary>
    public static bool IsClusterName(string text) => HostnameIsUsable().IsMatch(text);

    /// <summary>Is this an API address written as host:port?</summary>
    public static bool IsApiAddress(string text) => ApiAddressShape().IsMatch(text);

    /// <summary>Is this a registry mirror written as registry=https://address, with nothing a script could trip on?</summary>
    public static bool IsMirror(string text)
    {
        int at = text.IndexOf('=');

        return at > 0
            && RegistryShape().IsMatch(text[..at])
            && MirrorAddressShape().IsMatch(text[(at + 1)..])
            && Uri.TryCreate(text[(at + 1)..], UriKind.Absolute, out _);
    }

    private static string Address(string text) =>
        IsAddress(text) ? text : throw new ArgumentException($"“{text}” is not an IP address.");

    private static string Version(string text) =>
        IsVersion(text) ? text : throw new ArgumentException($"“{text}” is not a Kubernetes version like 1.37.3.");

    private static string ClusterName(string text) =>
        IsClusterName(text) ? text : throw new ArgumentException($"“{text}” cannot be a cluster's name.");

    private static string NodeName(string text) =>
        HostnameIsUsable().IsMatch(text) ? text : throw new ArgumentException($"“{text}” cannot be a node's name.");

    private static string ApiAddress(string text) =>
        IsApiAddress(text) ? text : throw new ArgumentException($"“{text}” is not an API address like 10.0.0.10:6443.");

    private static string Base64(string text, string what) =>
        Base64Shape().IsMatch(text) ? text : throw new ArgumentException($"The {what} is not base64.");

    private static (string Registry, string Through) Mirror(string text) =>
        IsMirror(text)
            ? (text[..text.IndexOf('=')], text[(text.IndexOf('=') + 1)..])
            : throw new ArgumentException($"“{text}” is not a registry mirror like docker.io=https://cache.example.com/docker.io.");

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+\z")]
    private static partial Regex VersionShape();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9.]{0,61}[a-z0-9])?\z")]
    private static partial Regex HostnameIsUsable();

    [GeneratedRegex(@"^[A-Za-z0-9]([-A-Za-z0-9.]*[A-Za-z0-9])?:[0-9]{1,5}\z")]
    private static partial Regex ApiAddressShape();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9.]*[a-z0-9])?(:[0-9]{1,5})?\z")]
    private static partial Regex RegistryShape();

    [GeneratedRegex(@"^https?://[A-Za-z0-9][-A-Za-z0-9.:/_~%]*\z")]
    private static partial Regex MirrorAddressShape();

    [GeneratedRegex(@"^[a-z0-9]{6}\.[a-z0-9]{16}\z")]
    private static partial Regex TokenShape();

    [GeneratedRegex(@"^sha256:[a-f0-9]{64}\z")]
    private static partial Regex HashShape();

    [GeneratedRegex(@"^[a-f0-9]{64}\z")]
    private static partial Regex CertificateKeyShape();

    [GeneratedRegex(@"^[a-f0-9]{1,16}\z")]
    private static partial Regex MemberIdShape();

    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}\z")]
    private static partial Regex Base64Shape();
}
