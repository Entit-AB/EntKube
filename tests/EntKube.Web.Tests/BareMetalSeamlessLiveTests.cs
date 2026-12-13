using System.Diagnostics;
using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using EntKube.Web.Services.ClusterChanges;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// A cluster on real machines that is usable without anybody coming back for it: the operator
/// gives addresses for Services and asks for replicated volumes when the cluster is created,
/// and after the first worker joins a Service has an address that answers and a claim has a volume.
///
/// <para>The same story is told on both kinds of machine. It is a no-op unless
/// <c>ENTKUBE_SEAMLESS_TEST_ADDRESSES</c> gives a free range on the machines' network as
/// <c>first-last</c>, reachable from where this test runs, and one of these is set:</para>
/// <list type="bullet">
/// <item>the three <c>ENTKUBE_KUBEADM_TEST_*</c> variables of <see cref="KubeadmLiveTests"/>:
/// four Ubuntu or Debian machines that belong to no cluster;</item>
/// <item><c>ENTKUBE_TALOS_TEST_MACHINES</c>: four machines that booted Talos and wait for a
/// configuration, with a real disk at <c>ENTKUBE_TALOS_TEST_DISK</c> (default <c>/dev/vda</c>),
/// and <c>ENTKUBE_TALOSCTL</c> when the tool is not on the path.</item>
/// </list>
///
/// <para>It leaves the machines as it found them.</para>
/// </summary>
public sealed class BareMetalSeamlessLiveTests : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static string? Addresses => System.Environment.GetEnvironmentVariable("ENTKUBE_SEAMLESS_TEST_ADDRESSES");

    private static string? TalosMachines => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_TEST_MACHINES");
    private static string TalosDisk => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_TEST_DISK") ?? "/dev/vda";

    private static bool KubeadmEnabled =>
        !string.IsNullOrWhiteSpace(Machines) && !string.IsNullOrWhiteSpace(KeyPath) && !string.IsNullOrWhiteSpace(Addresses);

    private static bool TalosEnabled => !string.IsNullOrWhiteSpace(TalosMachines) && !string.IsNullOrWhiteSpace(Addresses);

    // Longhorn pulls a dozen images onto every machine before its first volume attaches.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(20);

    private const string WorkNamespace = "entkube-seamless-test";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly InMemorySnapshotStore store = new();
    private readonly SshMachineShell shell = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_new_kubeadm_cluster_has_addresses_and_replicated_volumes_once_its_first_worker_has_joined()
    {
        if (!KubeadmEnabled)
        {
            return;
        }

        string[] addresses = Machines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string sshKey = await File.ReadAllTextAsync(KeyPath!);

        await TheStoryAsync(addresses, (environmentId, first) => door => door.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-seamless", $"https://{first}:6443", "1.37.3", ControlPlanes: 1,
            FirstMachineAddress: first, FirstMachineFingerprint: null, RegistryMirrors: [],
            SshUser: User, SshPort: 22, SshPrivateKey: sshKey,
            ServiceAddresses: Addresses, Volumes: BareMetalStorage.Replicated)));
    }

    [Fact]
    public async Task A_new_Talos_cluster_has_addresses_and_replicated_volumes_once_its_first_worker_has_joined()
    {
        if (!TalosEnabled)
        {
            return;
        }

        string[] addresses = TalosMachines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        // No installer image is named: choosing one that can carry replicated volumes is
        // EntKube's job, and whether the volume then attaches is what this test finds out.

        await TheStoryAsync(addresses, (environmentId, first) => door => door.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-seamless", $"https://{first}:6443", "1.37.1", ControlPlanes: 1,
            InstallDisk: TalosDisk, FirstMachineAddress: first, FirstMachineFingerprint: null, RegistryMirrors: [],
            ServiceAddresses: Addresses, Volumes: BareMetalStorage.Replicated)));
    }

    /// <summary>
    /// The story both kinds of machine tell: asked once, installed when the first worker has
    /// joined, usable, and complete when two more workers have joined.
    /// </summary>
    private async Task TheStoryAsync(
        string[] addresses, Func<Guid, string, Func<BareMetalClusters, Task<BareMetalOutcome>>> create)
    {
        addresses.Should().HaveCount(4, "the test needs a control plane and three workers");
        string first = addresses[0];
        string[] workers = addresses[1..];

        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "live" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("bare-metal-seamless-live-test");
        KubernetesClientFactory k8s = new(gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ComponentLifecycleService lifecycle = TestServices.BuildLifecycle(testDb, k8s, gate: gate);

        // The door the pages use, with both real services behind it: kubeadm over real SSH,
        // Talos through the real talosctl. Each test reaches one of them.

        KubeadmClusterService kubeadm = new KubeadmClusterService(
            testDb.Factory, vault, shell, store,
            (tenant, cluster, ct) => InstallAsync(lifecycle, tenant, cluster, CatalogPodNetwork.ComponentKey, []),
            NodeWork.StaysWhereItIs, NodeWork.NothingToReopen, NullLogger<KubeadmClusterService>.Instance);

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, store,
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        BareMetalClusters door = new BareMetalClusters(
            talos, kubeadm, new BareMetalEssentialsInstaller(testDb.Factory, new ClusterBlueprintService(testDb.Factory)),
            new RollingRestart(testDb.Factory, talos, kubeadm, NullLogger<RollingRestart>.Instance));

        // ── Asked once: the addresses and the volumes go in with the request for the cluster.

        BareMetalOutcome created = await create(environmentId, first)(door);

        created.Succeeded.Should().BeTrue(created.Message);
        created.Message.Should().Contain("first worker", "the control plane keeps ordinary pods off, so nothing can be installed yet");
        Guid clusterId = created.ClusterId!.Value;
        (await QueuedStepsAsync(clusterId)).Should().BeEmpty();

        try
        {
            // ── The first worker joins, and that is what starts the install.

            BareMetalOutcome joined = await door.AddMachineAsync(tenantId, clusterId, workers[0], BareMetalMachineRole.Worker, fingerprint: null);
            joined.Succeeded.Should().BeTrue(joined.Message);
            joined.Message.Should().Contain("are being installed");

            List<BootstrapStepRun> steps = await QueuedStepsAsync(clusterId);
            steps.Select(s => s.Key).Should().Equal("metallb", "metallb-address-pool", "longhorn");

            // In the application a background runner picks the run up. Here the test does what
            // the runner does with each step: install the catalog component with the step's values.

            foreach (BootstrapStepRun step in steps)
            {
                string? failure = await InstallAsync(
                    lifecycle, tenantId, clusterId, step.Key, ClusterBlueprintService.DeserializeParams(step.ResolvedParametersJson));

                failure.Should().BeNull($"installing {step.Key} should succeed");
            }

            // ── Usable: a web server that keeps a file on a claimed volume, behind a
            // LoadBalancer Service. The claim names no storage class: it binds only if there is a default.

            string kubeconfig = await KubeconfigAsync(vault, clusterId);
            await k8s.ApplyManifestAsync(Workload, kubeconfig);

            string address = await WaitForAsync("the Service to be given an address", async () =>
            {
                using JsonDocument service = JsonDocument.Parse(await k8s.GetJsonAsync("service/web", WorkNamespace, kubeconfig));

                bool given = service.RootElement.GetProperty("status").GetProperty("loadBalancer")
                    .TryGetProperty("ingress", out JsonElement ingress) && ingress.GetArrayLength() > 0;

                return given ? ingress[0].GetProperty("ip").GetString() : null;
            });

            IsInRange(address, Addresses!).Should().BeTrue($"{address} should come from {Addresses}");

            await WaitForAsync("the claim to be bound", async () =>
            {
                using JsonDocument claim = JsonDocument.Parse(await k8s.GetJsonAsync("persistentvolumeclaim/data", WorkNamespace, kubeconfig));

                return claim.RootElement.GetProperty("status").GetProperty("phase").GetString() == "Bound" ? "bound" : null;
            });

            // The address is worth something only if it answers from outside the cluster, which
            // is where this test runs. The pod answers only once its volume is attached.

            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };

            string body = await WaitForAsync("the address to answer", async () =>
            {
                try
                {
                    HttpResponseMessage response = await http.GetAsync($"http://{address}/hostname");
                    return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync() : null;
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                {
                    return null;
                }
            });

            body.Should().StartWith("web-");

            // One machine holds volumes so far, and three copies were asked for: the volume works
            // and says it is short of copies.

            string alone = await RobustnessAsync(k8s, kubeconfig);
            alone.Should().Be("degraded", "three copies cannot be kept on one machine");

            // ── Two more workers join. Nothing is installed a second time, and the volume
            // fills up its copies by itself.

            foreach (string worker in workers[1..])
            {
                BareMetalOutcome more = await door.AddMachineAsync(tenantId, clusterId, worker, BareMetalMachineRole.Worker, fingerprint: null);
                more.Succeeded.Should().BeTrue(more.Message);
                more.Message.Should().NotContain("are being installed");
            }

            using (ApplicationDbContext db = testDb.CreateContext())
            {
                (await db.BootstrapRuns.CountAsync(r => r.ClusterId == clusterId)).Should().Be(1);
            }

            await WaitForAsync("the volume to have its three copies", async () =>
                await RobustnessAsync(k8s, kubeconfig) == "healthy" ? "healthy" : null);
        }
        finally
        {
            // ── Taken down, whatever happened above: the machines are left as they were found.

            BareMetalOutcome down = await door.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
            down.Succeeded.Should().BeTrue(down.Message);
        }
    }

    /// <summary>How well the test's one volume is doing, in Longhorn's own word.</summary>
    private static async Task<string> RobustnessAsync(KubernetesClientFactory k8s, string kubeconfig)
    {
        using JsonDocument volumes = JsonDocument.Parse(await k8s.GetJsonAsync("volumes.longhorn.io", "longhorn-system", kubeconfig));
        JsonElement items = volumes.RootElement.GetProperty("items");

        return items.GetArrayLength() == 0
            ? ""
            : items[0].GetProperty("status").TryGetProperty("robustness", out JsonElement word) ? word.GetString() ?? "" : "";
    }

    /// <summary>The administrator's kubeconfig the cluster's service put in the vault when it built the cluster.</summary>
    private async Task<string> KubeconfigAsync(VaultService vault, Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        KubernetesCluster cluster = await db.KubernetesClusters.SingleAsync(c => c.Id == clusterId);
        KubeconfigBundle? bundle = await vault.GetKubeconfigBundleByIdAsync(tenantId, cluster.KubeconfigSecretId!.Value);

        return bundle!.ConfigYaml!;
    }

    /// <summary>
    /// Registers a catalog component with the given form values and installs it, the way a
    /// blueprint step does. Returns null when it is installed, and otherwise what helm said.
    /// </summary>
    private static async Task<string?> InstallAsync(
        ComponentLifecycleService lifecycle, Guid tenantId, Guid clusterId, string key, Dictionary<string, string> formValues)
    {
        CatalogEntry entry = ComponentCatalog.GetByKey(key)!;
        ComponentRegistration registration = ComponentCatalog.ToRegistration(entry);
        registration.HelmValues = CatalogComponentRegistrar.MergeFormValues(entry, formValues, []);

        ClusterComponent component = await lifecycle.RegisterComponentAsync(tenantId, clusterId, registration);
        HelmCommand command = await lifecycle.GetInstallCommandAsync(tenantId, component.Id);
        HelmExecutionResult result = await lifecycle.ExecuteHelmAsync(tenantId, component.Id, command);

        return result.Success ? null : result.Output;
    }

    private async Task<List<BootstrapStepRun>> QueuedStepsAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        List<Guid> runs = await db.BootstrapRuns.Where(r => r.ClusterId == clusterId).Select(r => r.Id).ToListAsync();

        return await db.BootstrapStepRuns.Where(s => runs.Contains(s.BootstrapRunId)).OrderBy(s => s.Order).ToListAsync();
    }

    private static bool IsInRange(string address, string range)
    {
        return BareMetalBaseline.TryReadRange(range, out IPAddress? first, out IPAddress? last)
            && Number(IPAddress.Parse(address)) >= Number(first!)
            && Number(IPAddress.Parse(address)) <= Number(last!);
    }

    private static uint Number(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();

        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    /// <summary>
    /// Asks until there is an answer. Measured with a Stopwatch: a machine that sleeps mid-run
    /// moves the wall clock, not this.
    /// </summary>
    private static async Task<string> WaitForAsync(string what, Func<Task<string?>> ask)
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (waited.Elapsed < Patience)
        {
            string? answer = await ask();

            if (answer is not null)
            {
                return answer;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"Waited {Patience} for {what}.");
    }

    private const string Workload = $$"""
        apiVersion: v1
        kind: Namespace
        metadata:
          name: {{WorkNamespace}}
        ---
        apiVersion: v1
        kind: PersistentVolumeClaim
        metadata:
          name: data
          namespace: {{WorkNamespace}}
        spec:
          accessModes: [ReadWriteOnce]
          resources:
            requests:
              storage: 64Mi
        ---
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: web
          namespace: {{WorkNamespace}}
        spec:
          replicas: 1
          selector:
            matchLabels:
              app: web
          template:
            metadata:
              labels:
                app: web
            spec:
              containers:
                - name: web
                  image: registry.k8s.io/e2e-test-images/agnhost:2.53
                  args: [netexec, --http-port=8080]
                  ports:
                    - containerPort: 8080
                  volumeMounts:
                    - name: data
                      mountPath: /data
              volumes:
                - name: data
                  persistentVolumeClaim:
                    claimName: data
        ---
        apiVersion: v1
        kind: Service
        metadata:
          name: web
          namespace: {{WorkNamespace}}
        spec:
          type: LoadBalancer
          selector:
            app: web
          ports:
            - port: 80
              targetPort: 8080
        """;
}
