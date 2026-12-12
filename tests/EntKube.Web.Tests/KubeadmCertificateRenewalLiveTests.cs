using System.Diagnostics;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using EntKube.Web.Services.ClusterChanges;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The certificates of a kubeadm cluster on real machines, renewed by the schedule and by hand
/// while the cluster goes on working.
///
/// <para>A no-op unless these are set:</para>
/// <list type="bullet">
/// <item><c>ENTKUBE_CERTIFICATE_TEST_ADDRESS</c>: a free address on the machines' own network,
/// reachable from where this test runs. The control planes share it for the API, so the test
/// can watch the cluster's one address while each control plane is restarted in turn;</item>
/// <item>four machines, given as <c>ENTKUBE_KUBEADM_TEST_MACHINES</c>, <c>ENTKUBE_KUBEADM_TEST_KEY</c>
/// and <c>ENTKUBE_KUBEADM_TEST_USER</c>, the way <see cref="KubeadmLiveTests"/> is given them.</item>
/// </list>
///
/// <para>Nobody can wait ten months for certificates to come due. The schedule is told what
/// day it is, so the test tells it a day ten and a half months from now: the machines'
/// certificates are real, and so is everything the schedule then does to them.</para>
/// </summary>
public sealed class KubeadmCertificateRenewalLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Machines => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_MACHINES");
    private static string? KeyPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_KEY");
    private static string User => System.Environment.GetEnvironmentVariable("ENTKUBE_KUBEADM_TEST_USER") ?? "root";
    private static string? SharedAddress => System.Environment.GetEnvironmentVariable("ENTKUBE_CERTIFICATE_TEST_ADDRESS");

    private static bool Enabled =>
        !string.IsNullOrWhiteSpace(SharedAddress) && !string.IsNullOrWhiteSpace(Machines) && !string.IsNullOrWhiteSpace(KeyPath);

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly InMemorySnapshotStore store = new();
    private readonly SshMachineShell shell = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;
    private string sshKey = "";

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_kubeadm_clusters_certificates_are_renewed_while_it_goes_on_working()
    {
        if (!Enabled)
        {
            return;
        }

        string[] addresses = Machines!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        addresses.Should().HaveCount(4, "the test needs three control planes and a worker");
        string[] controlPlanes = addresses[..3];
        string shared = SharedAddress!;
        sshKey = await File.ReadAllTextAsync(KeyPath!);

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
        unattended = gate.DeclareUnattended("kubeadm-certificate-renewal-live-test");
        KubernetesClientFactory k8s = new(gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ComponentLifecycleService lifecycle = TestServices.BuildLifecycle(testDb, k8s, gate: gate);

        KubeadmClusterService kubeadm = new KubeadmClusterService(
            testDb.Factory, vault, shell, store,
            (tenant, cluster, ct) => InstallPodNetworkAsync(lifecycle, tenant, cluster),
            NodeWork.StaysWhereItIs, NodeWork.NothingToReopen, NullLogger<KubeadmClusterService>.Instance);

        KubeadmCertificateSchedule schedule = new KubeadmCertificateSchedule(testDb.Factory, kubeadm, NullLogger<KubeadmCertificateSchedule>.Instance);

        // ── A cluster of three control planes that share the API address.

        Stopwatch building = Stopwatch.StartNew();

        BareMetalOutcome created = await kubeadm.CreateAsync(tenantId, new NewKubeadmCluster(
            environmentId, "ek-certs", $"https://{shared}:6443", "1.37.3", ControlPlanes: 3,
            FirstMachineAddress: addresses[0], FirstMachineFingerprint: null, RegistryMirrors: [],
            SshUser: User, SshPort: 22, SshPrivateKey: sshKey,
            SharedApiAddress: true));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        try
        {
            foreach (string address in controlPlanes[1..])
            {
                BareMetalOutcome joined = await kubeadm.AddMachineAsync(
                    tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, fingerprint: null, withoutSnapshot: true);

                joined.Succeeded.Should().BeTrue(joined.Message);
            }

            output.WriteLine($"three control planes after {building.Elapsed:m\\:ss}");

            // ── Today the schedule looks, writes down a day about a year off, and restarts nothing.

            DateTime today = DateTime.UtcNow;
            Dictionary<string, string> runningBefore = await WhatRunsAsync(controlPlanes);
            Dictionary<string, string> certificatesBefore = await CertificateSerialsAsync(controlPlanes);
            string kubeconfigBefore = await KubeconfigAsync(vault, clusterId);

            await schedule.RunOnceAsync(today);

            BareMetalCluster looked = await StoredAsync(clusterId);
            looked.CertificatesCheckedAt.Should().Be(today);
            looked.CertificatesExpireAt.Should().BeCloseTo(today.AddYears(1), TimeSpan.FromDays(1), "kubeadm's certificates last a year");
            (await WhatRunsAsync(controlPlanes)).Should().Equal(runningBefore, "a look restarts nothing");
            output.WriteLine($"first certificate runs out on {looked.CertificatesExpireAt:yyyy-MM-dd HH:mm} UTC");

            // ── Ten and a half months on, as far as the schedule knows, it renews. All the
            // while somebody keeps asking the cluster's one address for its nodes.

            using CancellationTokenSource watching = new CancellationTokenSource();
            Task<(int Asked, int Unanswered, TimeSpan LongestSilence)> watch = WatchTheApiAsync(k8s, kubeconfigBefore, watching.Token);

            Stopwatch renewing = Stopwatch.StartNew();
            await schedule.RunOnceAsync(today.AddDays(320));
            output.WriteLine($"the schedule's pass took {renewing.Elapsed:m\\:ss}");

            await watching.CancelAsync();
            (int asked, int unanswered, TimeSpan longestSilence) = await watch;
            output.WriteLine($"while renewing: asked {asked} times, {unanswered} unanswered, longest silence {longestSilence.TotalSeconds:F0} s");

            // ── Every control plane has new certificates, and what runs it was started again.

            BareMetalCluster renewed = await StoredAsync(clusterId);
            renewed.CertificatesExpireAt.Should().BeAfter(looked.CertificatesExpireAt!.Value, "new certificates run out later than the ones they replace");
            renewed.ChangeInProgress.Should().BeNull();

            Dictionary<string, string> certificatesAfter = await CertificateSerialsAsync(controlPlanes);
            Dictionary<string, string> runningAfter = await WhatRunsAsync(controlPlanes);

            foreach (string address in controlPlanes)
            {
                certificatesAfter[address].Should().NotBe(certificatesBefore[address], $"{address} should have new certificates");
                SharedParts(runningBefore[address], runningAfter[address]).Should().BeEmpty($"every part of the control plane on {address} should have been started again");
            }

            // ── EntKube's own way in was fetched again, and works. So does the cluster: three
            // members in etcd, all answering.

            string kubeconfigAfter = await KubeconfigAsync(vault, clusterId);
            kubeconfigAfter.Should().NotBe(kubeconfigBefore, "the kubeconfig EntKube held carried a certificate from before the renewal");
            (await NodesAsync(k8s, kubeconfigAfter)).Should().NotBeNull("the new kubeconfig should open the cluster at its shared address");

            ControlPlaneView view = await kubeadm.ObserveControlPlaneAsync(tenantId, clusterId);
            view.Problem.Should().BeNull();
            view.Members.Should().HaveCount(3).And.OnlyContain(m => m.IsHealthy && !m.IsLearner);

            longestSilence.Should().BeLessThan(TimeSpan.FromMinutes(1), "with three control planes the cluster's address should be silent only for moments while they are restarted in turn");

            // ── Back on the real calendar, the new certificates have a year to run: the
            // schedule looks the next day and leaves them alone. (On the pretend day above
            // they would look due again, because the machines wrote them by the real clock.)

            DateTime? runsOut = await kubeadm.LookAtCertificatesAsync(tenantId, clusterId, today);
            runsOut.Should().BeCloseTo(today.AddYears(1), TimeSpan.FromDays(1));

            await schedule.RunOnceAsync(today.AddHours(25));
            (await StoredAsync(clusterId)).CertificatesCheckedAt.Should().Be(today.AddHours(25), "the schedule looked again");
            (await WhatRunsAsync(controlPlanes)).Should().Equal(runningAfter, "certificates that were just renewed are not renewed again");

            // ── A machine can still join a cluster whose certificates were renewed.

            BareMetalOutcome worker = await kubeadm.AddMachineAsync(tenantId, clusterId, addresses[3], BareMetalMachineRole.Worker, fingerprint: null);
            worker.Succeeded.Should().BeTrue(worker.Message);
            (await NodesAsync(k8s, kubeconfigAfter))!.Split(',').Should().HaveCount(4);

            // ── And an operator can renew whenever they like.

            BareMetalOutcome byHand = await kubeadm.RenewCertificatesAsync(tenantId, clusterId, everything: true, DateTime.UtcNow);
            byHand.Succeeded.Should().BeTrue(byHand.Message);
            output.WriteLine(byHand.Message);
            (await NodesAsync(k8s, await KubeconfigAsync(vault, clusterId)))!.Split(',').Should().HaveCount(4);
        }
        finally
        {
            BareMetalOutcome down = await kubeadm.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
            down.Succeeded.Should().BeTrue(down.Message);
        }
    }

    // ──────── Looking at the machines ────────

    /// <summary>
    /// For each control plane, the containers that run its control plane right now, as
    /// "name=id" words. A part that was started again has another id.
    /// </summary>
    private Task<Dictionary<string, string>> WhatRunsAsync(string[] controlPlanes) => OnEachAsync(controlPlanes, """
        for name in etcd kube-apiserver kube-controller-manager kube-scheduler kube-vip; do
          echo "$name=$(crictl ps --name "^$name\$" -q | head -n 1)"
        done
        """);

    /// <summary>For each control plane, the serial numbers of two of its certificates: one in a file and one inside a kubeconfig.</summary>
    private Task<Dictionary<string, string>> CertificateSerialsAsync(string[] controlPlanes) => OnEachAsync(controlPlanes, """
        openssl x509 -noout -serial -in /etc/kubernetes/pki/apiserver-etcd-client.crt
        awk '/client-certificate-data:/{print $2}' /etc/kubernetes/controller-manager.conf | base64 -d | openssl x509 -noout -serial
        """);

    private async Task<Dictionary<string, string>> OnEachAsync(string[] machines, string script)
    {
        Dictionary<string, string> said = [];

        foreach (string address in machines)
        {
            ShellAnswer answer = await shell.RunAsync(new SshMachine(address, 22, User, sshKey, null), script, TimeSpan.FromSeconds(60), CancellationToken.None);
            answer.Succeeded.Should().BeTrue(answer.Said);
            said[address] = answer.Output.Trim();
        }

        return said;
    }

    /// <summary>The "name=id" words that are the same before and after: the parts that were not started again.</summary>
    private static IEnumerable<string> SharedParts(string before, string after) =>
        before.Split('\n', StringSplitOptions.TrimEntries).Intersect(after.Split('\n', StringSplitOptions.TrimEntries));

    /// <summary>
    /// Ask the cluster's address for its nodes once a second until told to stop, and keep
    /// count: how often, how often in vain, and the longest stretch without an answer.
    /// Measured with a Stopwatch: a computer that sleeps mid-run moves the wall clock, not this.
    /// </summary>
    private static async Task<(int Asked, int Unanswered, TimeSpan LongestSilence)> WatchTheApiAsync(
        KubernetesClientFactory k8s, string kubeconfig, CancellationToken stop)
    {
        int asked = 0;
        int unanswered = 0;
        TimeSpan longest = TimeSpan.Zero;
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan lastAnswer = clock.Elapsed;

        while (!stop.IsCancellationRequested)
        {
            asked++;

            if (await NodesAsync(k8s, kubeconfig, TimeSpan.FromSeconds(3)) is not null)
            {
                lastAnswer = clock.Elapsed;
            }
            else
            {
                unanswered++;
                TimeSpan silence = clock.Elapsed - lastAnswer;
                longest = silence > longest ? silence : longest;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
        }

        return (asked, unanswered, longest);
    }

    /// <summary>The names of the cluster's nodes as its API lists them, or null when it does not answer.</summary>
    private static async Task<string?> NodesAsync(KubernetesClientFactory k8s, string kubeconfig, TimeSpan? within = null)
    {
        try
        {
            using CancellationTokenSource patience = new CancellationTokenSource(within ?? TimeSpan.FromSeconds(15));
            using JsonDocument nodes = JsonDocument.Parse(await k8s.GetJsonAsync("nodes", "default", kubeconfig, ct: patience.Token));

            return nodes.RootElement.TryGetProperty("items", out JsonElement items)
                ? string.Join(",", items.EnumerateArray().Select(n => n.GetProperty("metadata").GetProperty("name").GetString()))
                : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().SingleAsync(b => b.ClusterId == clusterId);
    }

    /// <summary>The administrator's kubeconfig as it is in the vault right now.</summary>
    private async Task<string> KubeconfigAsync(VaultService vault, Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        KubernetesCluster cluster = await db.KubernetesClusters.SingleAsync(c => c.Id == clusterId);
        KubeconfigBundle? bundle = await vault.GetKubeconfigBundleByIdAsync(tenantId, cluster.KubeconfigSecretId!.Value);

        return bundle!.ConfigYaml!;
    }

    /// <summary>Installs the catalog's pod network the way the application does for a new kubeadm cluster.</summary>
    private static async Task<string?> InstallPodNetworkAsync(ComponentLifecycleService lifecycle, Guid tenantId, Guid clusterId)
    {
        CatalogEntry entry = ComponentCatalog.GetByKey(CatalogPodNetwork.ComponentKey)!;
        ComponentRegistration registration = ComponentCatalog.ToRegistration(entry);
        registration.HelmValues = CatalogComponentRegistrar.MergeFormValues(entry, new Dictionary<string, string>(), []);

        ClusterComponent component = await lifecycle.RegisterComponentAsync(tenantId, clusterId, registration);
        HelmCommand command = await lifecycle.GetInstallCommandAsync(tenantId, component.Id);
        HelmExecutionResult result = await lifecycle.ExecuteHelmAsync(tenantId, component.Id, command);

        return result.Success ? null : result.Output;
    }
}
