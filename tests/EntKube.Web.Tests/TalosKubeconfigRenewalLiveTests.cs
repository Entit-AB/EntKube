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
/// The kubeconfig EntKube holds for a Talos cluster, renewed on real machines by the schedule
/// and by hand, with the real <c>talosctl</c>.
///
/// <para>A no-op unless <c>ENTKUBE_TALOS_KUBECONFIG_TEST_MACHINES</c> lists three addresses of
/// machines that are waiting for a configuration; all three become control planes.
/// <c>ENTKUBE_TALOSCTL</c> names the binary when it is not on the path. The first address
/// doubles as the API address. When <c>ENTKUBE_TALOS_KUBECONFIG_TEST_KILL</c> holds a command
/// that destroys the first machine (on the container rig: <c>docker kill ek-m1</c>), the test
/// ends by renewing with that machine gone.</para>
///
/// <para>Nobody can wait ten months for a kubeconfig to come due. The schedule is told what
/// day it is, so the test tells it a day ten and a half months from now: the kubeconfigs are
/// real ones made by real machines, and so is everything the schedule then does.</para>
/// </summary>
public sealed class TalosKubeconfigRenewalLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string[] Machines =>
        (System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_KUBECONFIG_TEST_MACHINES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Kill => System.Environment.GetEnvironmentVariable("ENTKUBE_TALOS_KUBECONFIG_TEST_KILL") ?? "";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task EntKubes_kubeconfig_for_a_Talos_cluster_is_renewed_before_it_runs_out()
    {
        if (Machines.Length < 3)
        {
            return;
        }

        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "rig" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("talos-kubeconfig-renewal-live-test");
        KubernetesClientFactory k8s = new(gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, new InMemorySnapshotStore(),
            (_, _, _, _) => Task.FromResult<string?>(null), NodeWork.StaysWhereItIs, NodeWork.NothingToReopen,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        TalosKubeconfigSchedule schedule = new TalosKubeconfigSchedule(testDb.Factory, talos, NullLogger<TalosKubeconfigSchedule>.Instance);

        // ── A cluster of three control planes.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-kubeconfig", $"https://{Machines[0]}:6443", "1.37.1", ControlPlanes: 3,
            InstallDisk: null, FirstMachineAddress: Machines[0], FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        foreach (string address in Machines[1..3])
        {
            BareMetalOutcome joined = await talos.AddMachineAsync(tenantId, clusterId, address, BareMetalMachineRole.ControlPlane, null, withoutSnapshot: true);
            joined.Succeeded.Should().BeTrue(joined.Message);
        }

        // ── What EntKube was handed at creation really does last a year, and opens the cluster.

        DateTime today = DateTime.UtcNow;
        KubeconfigBundle born = await OursAsync(vault, clusterId);
        DateTime? bornUntil = CertificateWatch.KubeconfigRunsOut(born.ConfigYaml);
        bornUntil.Should().BeCloseTo(today.AddYears(1), TimeSpan.FromDays(1), "Talos hands out a kubeconfig whose certificate lasts a year");
        born.ExpiresAt.Should().Be(bornUntil, "the day is written on the vault entry when the cluster is made");
        (await NodesAsync(k8s, born.ConfigYaml!)).Should().NotBeNull();
        output.WriteLine($"the kubeconfig from creation runs out on {bornUntil:yyyy-MM-dd HH:mm:ss} UTC");

        // ── Today the schedule looks, writes the day down, and fetches nothing.

        await schedule.RunOnceAsync(today);

        BareMetalCluster looked = await StoredAsync(clusterId);
        looked.CertificatesCheckedAt.Should().Be(today);
        looked.CertificatesExpireAt.Should().Be(bornUntil);
        (await OursAsync(vault, clusterId)).ConfigYaml.Should().Be(born.ConfigYaml, "a kubeconfig with a year to run is left alone");

        // ── Ten and a half months on, as far as the schedule knows, it fetches a new one.

        await schedule.RunOnceAsync(today.AddDays(320));

        KubeconfigBundle renewed = await OursAsync(vault, clusterId);
        DateTime? renewedUntil = CertificateWatch.KubeconfigRunsOut(renewed.ConfigYaml);
        renewed.ConfigYaml.Should().NotBe(born.ConfigYaml);
        renewedUntil.Should().BeAfter(bornUntil!.Value, "the new certificate was made later, so it runs out later");
        renewed.ExpiresAt.Should().Be(renewedUntil);
        (await StoredAsync(clusterId)).CertificatesExpireAt.Should().Be(renewedUntil);
        (await NodesAsync(k8s, renewed.ConfigYaml!))!.Split(',').Should().HaveCount(3, "the new kubeconfig should open the cluster");
        output.WriteLine($"the renewed kubeconfig runs out on {renewedUntil:yyyy-MM-dd HH:mm:ss} UTC");

        // The one from before is not taken away: a copy somebody downloaded works until its own year is up.

        (await NodesAsync(k8s, born.ConfigYaml!)).Should().NotBeNull("renewing makes a new certificate and cancels none");

        // ── Back on the real calendar, the new kubeconfig has a year to run: the schedule
        // looks the next day and leaves it alone. (The look in between puts the day of the
        // last look back on the real calendar too; the pretend pass left it ten months ahead.)

        (await talos.LookAtKubeconfigAsync(tenantId, clusterId, today)).Should().Be(renewedUntil);

        await schedule.RunOnceAsync(today.AddHours(25));

        (await StoredAsync(clusterId)).CertificatesCheckedAt.Should().Be(today.AddHours(25), "the schedule looked again");
        (await OursAsync(vault, clusterId)).ConfigYaml.Should().Be(renewed.ConfigYaml, "a kubeconfig that was just renewed is not renewed again");

        // ── An operator can renew whenever they like, and a control plane that is gone does
        // not stand in the way: the next one is asked.

        if (Kill.Length == 0)
        {
            return;
        }

        string[] command = Kill.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        using (System.Diagnostics.Process destroyer = System.Diagnostics.Process.Start(command[0], command[1..]))
        {
            await destroyer.WaitForExitAsync();
            destroyer.ExitCode.Should().Be(0, "the rig must be able to destroy the machine");
        }

        BareMetalOutcome byHand = await talos.RenewKubeconfigAsync(tenantId, clusterId, DateTime.UtcNow);
        output.WriteLine(byHand.Message);
        byHand.Succeeded.Should().BeTrue(byHand.Message);
        byHand.Message.Should().Contain($"from {Machines[1]}");

        // The cluster's API address was the machine that is gone, so the new kubeconfig is
        // tried against the second control plane's own address.

        KubeconfigBundle last = await OursAsync(vault, clusterId);
        last.ConfigYaml.Should().NotBe(renewed.ConfigYaml);
        string atTheSecond = last.ConfigYaml!.Replace($"https://{Machines[0]}:6443", $"https://{Machines[1]}:6443");
        atTheSecond.Should().NotBe(last.ConfigYaml);
        (await NodesAsync(k8s, atTheSecond)).Should().NotBeNull("a kubeconfig made by the second control plane should be accepted by the cluster");
    }

    /// <summary>The names of the cluster's nodes as its API lists them, or null when it does not answer.</summary>
    private static async Task<string?> NodesAsync(KubernetesClientFactory k8s, string kubeconfig)
    {
        try
        {
            using CancellationTokenSource patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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

    /// <summary>The kubeconfig EntKube holds for the cluster right now, as the vault has it.</summary>
    private async Task<KubeconfigBundle> OursAsync(VaultService vault, Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        KubernetesCluster cluster = await db.KubernetesClusters.SingleAsync(c => c.Id == clusterId);
        KubeconfigBundle? bundle = await vault.GetKubeconfigBundleByIdAsync(tenantId, cluster.KubeconfigSecretId!.Value);

        return bundle!;
    }
}
