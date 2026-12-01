using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The move from <c>kyverno.io</c> policies to the CEL kinds, against a real cluster running a real
/// Kyverno — real kubectl, real admission webhooks, nothing mocked below
/// <see cref="KyvernoPolicyService"/>.
///
/// <para>These no-op unless <c>ENTKUBE_KYVERNO_TEST_KUBECONFIG</c> names a kubeconfig file. The cluster
/// needs a Kyverno that runs both generations (charts 3.7 to 3.9). They exist because every other
/// Kyverno test mocks the cluster, and the question an operator actually has — "I pressed Apply; are
/// the old policies gone, and will the upgrade now go through?" — is only answered by a cluster.</para>
/// </summary>
public sealed class KyvernoLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? KubeconfigPath => System.Environment.GetEnvironmentVariable("ENTKUBE_KYVERNO_TEST_KUBECONFIG");

    private static readonly KyvernoPolicyType[] Enabled =
    [
        KyvernoPolicyType.DisallowHostNetwork, KyvernoPolicyType.DisallowHostPath, KyvernoPolicyType.DisallowHostPID,
        KyvernoPolicyType.DisallowPrivilegeEscalation, KyvernoPolicyType.DisallowPrivilegedContainers,
        KyvernoPolicyType.DisallowRootUser, KyvernoPolicyType.RequireReadOnlyRootFilesystem,
        KyvernoPolicyType.RequireResourceLimits, KyvernoPolicyType.RequireResourceRequests,
        KyvernoPolicyType.RequireSeccompProfile, KyvernoPolicyType.RestrictRbac, KyvernoPolicyType.RestrictClusterRbac,
    ];

    private readonly InterceptingTestDb testDb = new InterceptingTestDb(Convert.FromBase64String(TestServices.TestRootKeyBase64));

    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task Applying_replaces_every_legacy_policy_and_the_upgrade_is_then_let_through()
    {
        if (string.IsNullOrWhiteSpace(KubeconfigPath))
        {
            return;
        }

        string kubeconfig = await File.ReadAllTextAsync(KubeconfigPath);
        string ns = $"kyverno-live-{Guid.NewGuid():N}"[..24];

        // An app with a footprint in one namespace, and the usual built-in policies enabled.
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), clusterId = Guid.NewGuid();
        Guid customerId = Guid.NewGuid(), appId = Guid.NewGuid(), componentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "live" });
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = envId, Name = "live", ApiServerUrl = "https://live",
            });
            db.ClusterComponents.Add(new ClusterComponent
            {
                Id = componentId, ClusterId = clusterId, Name = "kyverno", HelmChartName = "kyverno",
                HelmChartVersion = "3.10.0", ComponentType = "HelmChart", Namespace = "kyverno",
                Status = Data.ComponentStatus.Installed,
            });
            db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "live-customer" });
            db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "live-app" });
            db.AppDeployments.Add(new AppDeployment
            {
                Id = Guid.NewGuid(), AppId = appId, Name = "live-deploy", EnvironmentId = envId,
                ClusterId = clusterId, Namespace = ns, Type = Data.DeploymentType.HelmChart,
            });

            foreach (KyvernoPolicyType type in Enabled)
            {
                db.KyvernoPolicies.Add(new KyvernoPolicy
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = envId, PolicyType = type,
                    ValidationFailureAction = KyvernoValidationFailureAction.Enforce,
                });
            }

            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, kubeconfig);

        ClusterChangeGate gate = new ClusterChangeGate(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("kyverno-live-test");

        KubernetesClientFactory k8s = new KubernetesClientFactory(
            gate, new KubernetesProxyClientPool(NullLogger<KubernetesProxyClientPool>.Instance));
        ClusterClientFactory clients = new ClusterClientFactory(testDb.Factory, k8s);
        IClusterClient cluster = (await clients.ForAsync(tenantId, clusterId))!;

        KyvernoPolicyService sut = new KyvernoPolicyService(
            testDb.Factory, k8s, clients, gate,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory), NullLogger<KyvernoPolicyService>.Instance);
        KyvernoUpgradeGuard guard = new KyvernoUpgradeGuard(
            testDb.Factory, clients, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory));

        await cluster.EnsureNamespaceAsync(ns);

        try
        {
            // The cluster as an older EntKube left it: every policy in its kyverno.io form.
            List<KyvernoPolicy> policies = await sut.GetPoliciesAsync(tenantId, envId);
            await cluster.ApplyManifestInNamespaceAsync(KyvernoPolicyService.BuildManifest(policies, ns), ns, "legacy");
            await cluster.ApplyManifestAsync(KyvernoPolicyService.BuildClusterRbacPolicy([ns], "Enforce")!);

            (await guard.DescribeLegacyPolicyConflictAsync(tenantId, componentId))
                .Should().NotBeNull("the upgrade is refused while the legacy policies are there");

            // What the operator is told to do.
            List<(string Target, bool Success, string Output)> results = await sut.ApplyToEnvironmentAsync(tenantId, envId);

            foreach ((string target, bool success, string text) in results)
            {
                output.WriteLine($"[{(success ? "ok" : "FAILED")}] {target}\n{text}\n");
            }

            string? stillRefused = await guard.DescribeLegacyPolicyConflictAsync(tenantId, componentId);
            output.WriteLine($"guard afterwards: {stillRefused ?? "(lets the upgrade through)"}");

            results.Should().OnlyContain(r => r.Success);
            stillRefused.Should().BeNull("every legacy policy has been replaced, so nothing is left to refuse");
        }
        finally
        {
            await cluster.DeleteManifestAsync("clusterpolicy", KyvernoPolicyService.ClusterRbacPolicyName, "");
            await cluster.DeleteManifestAsync("validatingpolicies.policies.kyverno.io", KyvernoPolicyService.ClusterRbacPolicyName, "");
            await cluster.DeleteManifestAsync("namespace", ns, "");
        }
    }
}
