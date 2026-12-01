using EntKube.Contracts.Delivery;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace EntKube.Web.Tests;

/// <summary>
/// Where on a cluster a tenant's Policy Enforcement reaches: which namespaces each environment
/// applies to, and which of EntKube's policies are enabled there.
///
/// <para>This is the question behind "I pressed Apply and the old policies are still there". Apply
/// writes to these namespaces and these policies and to nothing else, so anything outside this
/// answer is something no Apply will ever touch.</para>
/// </summary>
public class PolicyEnforcementScopeTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory factory;
    private readonly ApplicationDbContext db;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid production = Guid.NewGuid();
    private readonly Guid staging = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();

    public PolicyEnforcementScopeTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        factory = new TestDbContextFactory(connection);
        db = factory.CreateDbContext();
        db.Database.EnsureCreated();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "T", Slug = $"t-{tenantId:N}" });
        db.Environments.Add(new Data.Environment { Id = production, TenantId = tenantId, Name = "production" });
        db.Environments.Add(new Data.Environment { Id = staging, TenantId = tenantId, Name = "staging" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = production, Name = "prod", ApiServerUrl = "https://k",
        });
        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "customer" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private Guid Deploy(string ns, Guid environmentId, Guid? onCluster = null, Guid? forCustomer = null)
    {
        Guid appId = Guid.NewGuid();
        db.Apps.Add(new App { Id = appId, CustomerId = forCustomer ?? customerId, Name = $"app-{appId:N}"[..12] });
        db.AppDeployments.Add(new AppDeployment
        {
            Id = Guid.NewGuid(), AppId = appId, Name = "deploy", EnvironmentId = environmentId,
            ClusterId = onCluster ?? clusterId, Namespace = ns, Type = Data.DeploymentType.HelmChart,
        });
        db.SaveChanges();
        return appId;
    }

    private void Enable(Guid environmentId, params KyvernoPolicyType[] types)
    {
        foreach (KyvernoPolicyType type in types)
        {
            db.KyvernoPolicies.Add(new KyvernoPolicy
            {
                Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = environmentId, PolicyType = type,
            });
        }

        db.SaveChanges();
    }

    private Task<IReadOnlyList<PolicyEnforcementScope>> ScopesAsync() =>
        new DeliveryApi(factory).GetPolicyEnforcementScopesAsync(tenantId, clusterId);

    [Fact]
    public async Task Each_namespace_is_named_with_the_environment_that_applies_to_it()
    {
        Deploy("flow", production);
        Deploy("flow-staging", staging);

        IReadOnlyList<PolicyEnforcementScope> scopes = await ScopesAsync();

        scopes.Select(s => (s.EnvironmentName, s.Namespace)).Should().BeEquivalentTo(new[]
        {
            ("production", "flow"),
            ("staging", "flow-staging"),
        });
    }

    [Fact]
    public async Task The_policies_enabled_in_an_environment_are_named_as_the_cluster_names_them()
    {
        Deploy("flow", production);
        Deploy("flow-staging", staging);
        Enable(production, KyvernoPolicyType.DisallowHostPath, KyvernoPolicyType.RestrictRbac, KyvernoPolicyType.RestrictClusterRbac);

        IReadOnlyList<PolicyEnforcementScope> scopes = await ScopesAsync();

        scopes.Single(s => s.Namespace == "flow").EnabledPolicyNames
            .Should().BeEquivalentTo("disallow-host-path", "restrict-rbac", "restrict-cluster-rbac");
        scopes.Single(s => s.Namespace == "flow-staging").EnabledPolicyNames.Should().BeEmpty();
    }

    [Fact]
    public async Task A_namespace_locked_by_governance_is_the_one_that_counts()
    {
        // Apply writes to the locked namespace, not to the one the deployment row still carries.
        Guid appId = Deploy("entit", production);
        db.AppEnvironments.Add(new AppEnvironment
        {
            AppId = appId, EnvironmentId = production, Namespace = "ns-entit",
        });
        db.SaveChanges();

        (await ScopesAsync()).Select(s => s.Namespace).Should().Equal("ns-entit");
    }

    [Fact]
    public async Task Another_tenants_deployments_and_other_clusters_are_not_part_of_the_answer()
    {
        Guid stranger = Guid.NewGuid(), strangerCustomer = Guid.NewGuid(), otherCluster = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = stranger, Name = "S", Slug = $"s-{stranger:N}" });
        db.Customers.Add(new Customer { Id = strangerCustomer, TenantId = stranger, Name = "theirs" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = otherCluster, TenantId = tenantId, EnvironmentId = production, Name = "other", ApiServerUrl = "https://o",
        });
        db.SaveChanges();

        Deploy("theirs", production, forCustomer: strangerCustomer);
        Deploy("elsewhere", production, onCluster: otherCluster);
        Deploy("flow", production);

        (await ScopesAsync()).Select(s => s.Namespace).Should().Equal("flow");
    }
}
