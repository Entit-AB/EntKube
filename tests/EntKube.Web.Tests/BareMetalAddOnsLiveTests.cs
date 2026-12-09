using System.Diagnostics;
using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// MetalLB, its address pool and a volume provider installed on a real cluster through the same
/// path the Components tab and a blueprint use, then put to work: a Service must get an address that
/// answers, and a claim that names no storage class must get a volume.
///
/// <para>No-op unless <c>ENTKUBE_ADDONS_TEST_KUBECONFIG</c> names a kubeconfig file and
/// <c>ENTKUBE_ADDONS_TEST_ADDRESSES</c> gives a free range (first-last) on the cluster's own
/// network, reachable from where the test runs. <c>ENTKUBE_ADDONS_TEST_STORAGE</c> picks the volume
/// provider: <c>local-path-provisioner</c> (default) or <c>longhorn</c>.</para>
///
/// <para>The cluster worth pointing this at is a Talos one: it enforces the baseline pod security
/// level and has no storage of its own, which is exactly what the unit tests cannot show.</para>
/// </summary>
public sealed class BareMetalAddOnsLiveTests : IDisposable
{
    private const string WorkNamespace = "entkube-addons-test";

    private static string? KubeconfigPath => System.Environment.GetEnvironmentVariable("ENTKUBE_ADDONS_TEST_KUBECONFIG");
    private static string? Addresses => System.Environment.GetEnvironmentVariable("ENTKUBE_ADDONS_TEST_ADDRESSES");
    private static bool Enabled => !string.IsNullOrWhiteSpace(KubeconfigPath) && !string.IsNullOrWhiteSpace(Addresses);

    private static string StorageKey =>
        System.Environment.GetEnvironmentVariable("ENTKUBE_ADDONS_TEST_STORAGE") ?? "local-path-provisioner";

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_service_gets_an_address_that_answers_and_a_claim_gets_a_volume()
    {
        if (!Enabled)
        {
            return;
        }

        string kubeconfig = await File.ReadAllTextAsync(KubeconfigPath!);
        (ComponentLifecycleService lifecycle, KubernetesClientFactory k8s, Guid tenantId, Guid clusterId) =
            await BuildAsync(kubeconfig);

        // The load balancer first, then the addresses it may hand out, then somewhere for volumes.

        await InstallAsync(lifecycle, tenantId, clusterId, "metallb", []);

        using (JsonDocument ns = JsonDocument.Parse(await k8s.GetJsonAsync("namespace/metallb-system", "", kubeconfig)))
        {
            ns.RootElement.GetProperty("metadata").GetProperty("labels")
                .GetProperty("pod-security.kubernetes.io/enforce").GetString().Should().Be("privileged");
        }

        await InstallAsync(lifecycle, tenantId, clusterId, "metallb-address-pool",
            new Dictionary<string, string> { ["addresses"] = Addresses! });
        await InstallAsync(lifecycle, tenantId, clusterId, StorageKey, []);

        // A small web server that keeps a file on a claimed volume, behind a LoadBalancer Service.
        // The claim names no storage class on purpose: it only binds if there is a default one.

        await k8s.ApplyManifestAsync(Workload, kubeconfig);

        try
        {
            string address = await WaitForAsync("the Service to be given an address", async () =>
            {
                using JsonDocument service = JsonDocument.Parse(
                    await k8s.GetJsonAsync("service/web", WorkNamespace, kubeconfig));

                bool given = service.RootElement.GetProperty("status").GetProperty("loadBalancer")
                    .TryGetProperty("ingress", out JsonElement ingress) && ingress.GetArrayLength() > 0;

                return given ? ingress[0].GetProperty("ip").GetString() : null;
            });

            IsInRange(address, Addresses!).Should().BeTrue($"{address} should come from {Addresses}");

            await WaitForAsync("the claim to be bound", async () =>
            {
                using JsonDocument claim = JsonDocument.Parse(
                    await k8s.GetJsonAsync("persistentvolumeclaim/data", WorkNamespace, kubeconfig));

                return claim.RootElement.GetProperty("status").GetProperty("phase").GetString() == "Bound" ? "bound" : null;
            });

            // The address is only worth anything if it answers from outside the cluster, which is
            // where this test runs. The pod serves the hostname it was given.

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
        }
        finally
        {
            await k8s.DeleteManifestAsync("namespace", WorkNamespace, "", kubeconfig);
        }
    }

    [Theory]
    [InlineData("10.5.0.200", "10.5.0.200-10.5.0.210", true)]
    [InlineData("10.5.0.210", "10.5.0.200-10.5.0.210", true)]
    [InlineData("10.5.0.211", "10.5.0.200-10.5.0.210", false)]
    [InlineData("10.5.1.205", "10.5.0.200-10.5.0.210", false)]
    public void The_range_check_this_test_relies_on_is_right(string address, string range, bool expected)
    {
        IsInRange(address, range).Should().Be(expected);
    }

    /// <summary>
    /// Registers a catalog component with the given form values and installs it, the way a
    /// blueprint step does.
    /// </summary>
    private static async Task InstallAsync(
        ComponentLifecycleService lifecycle, Guid tenantId, Guid clusterId, string key,
        Dictionary<string, string> formValues)
    {
        CatalogEntry entry = ComponentCatalog.GetByKey(key)!;
        ComponentRegistration registration = ComponentCatalog.ToRegistration(entry);
        registration.HelmValues = CatalogComponentRegistrar.MergeFormValues(entry, formValues, []);

        ClusterComponent component = await lifecycle.RegisterComponentAsync(tenantId, clusterId, registration);
        HelmCommand command = await lifecycle.GetInstallCommandAsync(tenantId, component.Id);
        HelmExecutionResult result = await lifecycle.ExecuteHelmAsync(tenantId, component.Id, command);

        result.Success.Should().BeTrue($"installing {key} should succeed: {result.Output}");
    }

    private static bool IsInRange(string address, string range)
    {
        string[] ends = range.Split('-', StringSplitOptions.TrimEntries);

        return ends.Length == 2
            && Number(IPAddress.Parse(address)) >= Number(IPAddress.Parse(ends[0]))
            && Number(IPAddress.Parse(address)) <= Number(IPAddress.Parse(ends[1]));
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

            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        throw new TimeoutException($"Waited {Patience} for {what}.");
    }

    private async Task<(ComponentLifecycleService, KubernetesClientFactory, Guid, Guid)> BuildAsync(string kubeconfig)
    {
        Guid tenantId = Guid.NewGuid(), clusterId = Guid.NewGuid(), envId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "live" });
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = envId, Name = "live", ApiServerUrl = "https://live"
            });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, kubeconfig);

        // Nobody is here to acknowledge each change, so the test declares itself unattended, as
        // the bootstrap runner does.
        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("bare-metal-addons-live-test");

        KubernetesClientFactory k8s = new(gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));

        return (TestServices.BuildLifecycle(testDb, k8s, gate: gate), k8s, tenantId, clusterId);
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
