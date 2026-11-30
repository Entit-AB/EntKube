using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// Unregistering a cluster: EntKube forgets the cluster, and the cluster itself is never touched.
///
/// <para><b>The bug this covers was reported from a running instance.</b> Unregistering a cluster
/// that deployments still targeted crashed the page with "an error has occurred": the
/// deployment records hold their cluster by a Restrict key, so Postgres refused to delete the
/// cluster row (23503 on <c>FK_AppDeployments_KubernetesClusters_ClusterId</c>) and nothing caught
/// it.</para>
///
/// <para>The decision on what should happen instead: the confirmation lists the deployments that
/// still target the cluster, and the person either cancels or explicitly asks for those deployment
/// records to be removed too. Without that opt-in the unregister is refused, with the list, and
/// nothing is deleted. Some things refuse it either way — a just-in-time grant whose access is live
/// on the cluster, a VPN tunnel the cluster takes part in, an Elasticsearch cluster elsewhere that
/// searches one here — because forgetting the cluster would leave those configured with nothing
/// left to undo them.</para>
///
/// <para>Backed by relational SQLite with its foreign keys enforced, so a missed reference fails
/// here the way it failed in production.</para>
/// </summary>
public class ClusterUnregisterTests : IDisposable
{
    private readonly InterceptingTestDb db;
    private readonly TenantService tenants;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid envId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid appId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid otherClusterId = Guid.NewGuid();
    private readonly string userId = Guid.NewGuid().ToString();

    public ClusterUnregisterTests()
    {
        db = new InterceptingTestDb(new byte[32]);
        tenants = new TenantService(db.Factory, db.CreateVaultService(), new EntKube.Web.Modules.Api.CatalogApi(db.Factory));

        // One tenant with an environment, an app, and two clusters: the one being unregistered
        // and a second one that stays.
        using ApplicationDbContext ctx = db.CreateContext();
        ctx.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
        ctx.Environments.Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        ctx.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Region Skåne" });
        ctx.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "journal" });
        ctx.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
                Name = "prod-a", ApiServerUrl = "https://a.example.invalid",
            },
            new KubernetesCluster
            {
                Id = otherClusterId, TenantId = tenantId, EnvironmentId = envId,
                Name = "prod-b", ApiServerUrl = "https://b.example.invalid",
            });
        ctx.Users.Add(new ApplicationUser
        {
            Id = userId, UserName = "ops@entit.se", NormalizedUserName = "OPS@ENTIT.SE",
            Email = "ops@entit.se", NormalizedEmail = "OPS@ENTIT.SE", SecurityStamp = Guid.NewGuid().ToString(),
        });
        ctx.SaveChanges();
    }

    public void Dispose()
    {
        db.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── Nothing targets it ────────────────────────────────────────────────────

    [Fact]
    public async Task UnregisterCluster_WithNoDeployments_ForgetsTheCluster()
    {
        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeFalse();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == otherClusterId)).Should().BeTrue();
    }

    /// <summary>
    /// What a real cluster carries even with no deployments: a storage link provisioned from one of
    /// its components, a just-in-time grant that ended long ago, Elasticsearch with a user bound
    /// to an app on the OTHER cluster and a remote link between two ES clusters here, a mail
    /// domain with an account, and a directory group with a member. Each is a reference that
    /// would trip a constraint, or might, depending on which cascade the database follows first.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WithEverythingAComponentCarries_ForgetsItAndKeepsTheStorageLink()
    {
        Guid storageLinkId = Guid.NewGuid();
        Guid bindingDeploymentId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ClusterComponent storage = new() { Id = Guid.NewGuid(), ClusterId = clusterId, Name = "seaweedfs", ComponentType = "storage" };
            ClusterComponent mail = new() { Id = Guid.NewGuid(), ClusterId = clusterId, Name = "stalwart", ComponentType = "mail" };
            ClusterComponent ldap = new() { Id = Guid.NewGuid(), ClusterId = clusterId, Name = "openldap", ComponentType = "directory" };
            ctx.ClusterComponents.AddRange(storage, mail, ldap);
            ctx.StorageLinks.Add(new StorageLink
            {
                Id = storageLinkId, TenantId = tenantId, EnvironmentId = envId, Name = "backups", ComponentId = storage.Id,
            });

            // A grant that was approved, expired and torn down a month ago: history, not access.
            ctx.JitGrants.Add(new JitGrant
            {
                Id = Guid.NewGuid(), TenantId = tenantId, CustomerId = customerId, AppId = appId, EnvironmentId = envId,
                KubernetesClusterId = clusterId, Namespace = "journal", UserId = userId, Reason = "Incident",
                RequestedBy = "ops@entit.se", RequestedAt = DateTime.UtcNow.AddDays(-30),
                ApprovedAt = DateTime.UtcNow.AddDays(-30), ExpiresAt = DateTime.UtcNow.AddDays(-29),
                TornDownAt = DateTime.UtcNow.AddDays(-29),
            });

            // The app runs on the OTHER cluster and writes its logs to Elasticsearch here.
            ctx.AppDeployments.Add(new AppDeployment
            {
                Id = bindingDeploymentId, AppId = appId, Name = "journal-prod", EnvironmentId = envId,
                ClusterId = otherClusterId, Namespace = "journal",
            });
            await ctx.SaveChangesAsync();

            ElasticsearchCluster logs = new() { Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId, Name = "logs", Namespace = "elastic" };
            ElasticsearchCluster search = new() { Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId, Name = "search", Namespace = "elastic" };
            ctx.ElasticsearchClusters.AddRange(logs, search);
            await ctx.SaveChangesAsync();

            ElasticsearchUser esUser = new() { Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = logs.Id, Username = "journal", IndexPattern = "journal-*" };
            ctx.ElasticsearchUsers.Add(esUser);
            await ctx.SaveChangesAsync();

            ctx.ElasticsearchBindings.Add(new ElasticsearchBinding
            {
                Id = Guid.NewGuid(), TenantId = tenantId, ElasticsearchClusterId = logs.Id, AppDeploymentId = bindingDeploymentId,
                ElasticsearchUserId = esUser.Id, KubernetesSecretName = "journal-es",
            });
            ctx.ElasticsearchRemoteLinks.Add(new ElasticsearchRemoteLink
            {
                Id = Guid.NewGuid(), TenantId = tenantId, LocalClusterId = search.Id, RemoteClusterId = logs.Id, Alias = "logs",
            });

            StalwartComponentConfig stalwart = new() { Id = Guid.NewGuid(), TenantId = tenantId, ClusterComponentId = mail.Id, Hostname = "mail.entit.invalid" };
            StalwartMailDomain domain = new() { Id = Guid.NewGuid(), ConfigId = stalwart.Id, Name = "entit.invalid" };
            ctx.StalwartComponentConfigs.Add(stalwart);
            ctx.StalwartMailDomains.Add(domain);

            OpenLdapComponentConfig directory = new() { Id = Guid.NewGuid(), TenantId = tenantId, ClusterComponentId = ldap.Id, BaseDn = "dc=entit,dc=invalid" };
            ctx.OpenLdapComponentConfigs.Add(directory);
            await ctx.SaveChangesAsync();

            ctx.StalwartMailAccounts.Add(new StalwartMailAccount { Id = Guid.NewGuid(), ConfigId = stalwart.Id, DomainId = domain.Id, LocalPart = "support" });
            OpenLdapUser ldapUser = new() { Id = Guid.NewGuid(), ConfigId = directory.Id, Uid = "jdoe", Cn = "Jane Doe" };
            OpenLdapGroup ldapGroup = new() { Id = Guid.NewGuid(), ConfigId = directory.Id, Cn = "admins" };
            ctx.OpenLdapUsers.Add(ldapUser);
            ctx.OpenLdapGroups.Add(ldapGroup);
            await ctx.SaveChangesAsync();

            ctx.OpenLdapGroupMembers.Add(new OpenLdapGroupMember { Id = Guid.NewGuid(), GroupId = ldapGroup.Id, UserId = ldapUser.Id });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeFalse();

        // The storage link belongs to the environment and lives on; only its "provisioned from
        // this component" pointer goes, because the component is gone.
        StorageLink link = await check.StorageLinks.AsNoTracking().SingleAsync(l => l.Id == storageLinkId);
        link.ComponentId.Should().BeNull();

        // The deployment on the other cluster is not EntKube's to forget here.
        (await check.AppDeployments.AnyAsync(d => d.Id == bindingDeploymentId)).Should().BeTrue();
    }

    // ── Deployments target it ─────────────────────────────────────────────────

    [Fact]
    public async Task UnregisterCluster_WhenDeploymentsTargetIt_WithoutOptingIn_RefusesAndNamesThem()
    {
        Guid deploymentId = await SeedDeploymentAsync("journal-prod", clusterId);

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId);

        // Refused — with the deployments named by app, environment and deployment name.
        result.Outcome.Should().Be(ClusterUnregisterOutcome.DeploymentsTargetIt);
        result.Plan.Deployments.Should().ContainSingle();
        DeploymentOnCluster named = result.Plan.Deployments[0];
        named.Id.Should().Be(deploymentId);
        named.AppName.Should().Be("journal");
        named.EnvironmentName.Should().Be("production");
        named.DeploymentName.Should().Be("journal-prod");
        result.Message.Should().Contain("1 deployment");

        // And nothing at all was deleted.
        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.AppDeployments.AnyAsync(d => d.Id == deploymentId)).Should().BeTrue();
    }

    /// <summary>
    /// With the opt-in, the cluster and the deployment records go — including a child deployment
    /// that the database would take along anyway (an app-of-apps child is a Cascade of its parent)
    /// even though it targets the other cluster; it is listed so nobody is surprised by it. Another
    /// tenant's cluster and deployment are not touched.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenDeploymentsTargetIt_WithTheOptIn_RemovesThemAndTheCluster()
    {
        Guid parentId = await SeedDeploymentAsync("journal-apps", clusterId);
        Guid childId = await SeedDeploymentAsync("journal-api", otherClusterId, parentId);
        Guid untouchedId = await SeedDeploymentAsync("journal-b", otherClusterId);

        // The deployment's own records: a resource tree, which the database deletes with it.
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            DeploymentResource top = new() { Id = Guid.NewGuid(), DeploymentId = parentId, Group = "apps", Version = "v1", Kind = "Deployment", Name = "journal" };
            ctx.DeploymentResources.Add(top);
            await ctx.SaveChangesAsync();
            ctx.DeploymentResources.Add(new DeploymentResource
            {
                Id = Guid.NewGuid(), DeploymentId = parentId, Group = "apps", Version = "v1", Kind = "ReplicaSet", Name = "journal-1", ParentResourceId = top.Id,
            });
            await ctx.SaveChangesAsync();
        }

        (Guid theirClusterId, Guid theirDeploymentId) = await SeedAnotherTenantWithADeploymentAsync();

        // The dialog shows the plan first; the person confirms exactly what it listed.
        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);

        plan.Should().NotBeNull();
        plan!.Deployments.Select(d => d.Id).Should().BeEquivalentTo([parentId, childId]);
        plan.Deployments.Single(d => d.Id == childId).OnOtherCluster.Should().Be("prod-b",
            "the child targets the other cluster and goes only because its parent does");

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(
            tenantId, clusterId, plan.Deployments.Select(d => d.Id).ToList());

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeFalse();
        (await check.AppDeployments.AnyAsync(d => d.Id == parentId)).Should().BeFalse();
        (await check.AppDeployments.AnyAsync(d => d.Id == childId)).Should().BeFalse();
        (await check.DeploymentResources.AnyAsync(r => r.DeploymentId == parentId)).Should().BeFalse();

        // What was not listed is still there: our other deployment, and the other tenant's things.
        (await check.AppDeployments.AnyAsync(d => d.Id == untouchedId)).Should().BeTrue();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == theirClusterId)).Should().BeTrue();
        (await check.AppDeployments.AnyAsync(d => d.Id == theirDeploymentId)).Should().BeTrue();
    }

    /// <summary>
    /// The opt-in covers the deployments the person was shown. One that appeared after the dialog
    /// opened was never confirmed, so the unregister is refused again with the fresh list.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenADeploymentAppearedAfterTheDialogOpened_RefusesWithTheFreshList()
    {
        Guid shownId = await SeedDeploymentAsync("journal-prod", clusterId);
        Guid lateId = await SeedDeploymentAsync("journal-hotfix", clusterId);

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, [shownId]);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.DeploymentsTargetIt);
        result.Plan.Deployments.Select(d => d.Id).Should().BeEquivalentTo([shownId, lateId]);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.AppDeployments.CountAsync(d => d.ClusterId == clusterId)).Should().Be(2);
    }

    // ── Refused whatever the opt-in ───────────────────────────────────────────

    /// <summary>
    /// A just-in-time grant that is active has a Role and RoleBinding live on the cluster. Once
    /// EntKube forgets the cluster nothing can revoke them, so the grant is revoked first.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WithAnActiveJitGrant_IsRefusedUntilItIsRevoked()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.JitGrants.Add(new JitGrant
            {
                Id = Guid.NewGuid(), TenantId = tenantId, CustomerId = customerId, AppId = appId, EnvironmentId = envId,
                KubernetesClusterId = clusterId, Namespace = "journal", UserId = userId, Reason = "Incident",
                RequestedBy = "ops@entit.se", ApprovedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(1),
            });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("Revoke");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.JitGrants.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task UnregisterCluster_WhileItTakesPartInAVpnTunnel_IsRefusedNamingTheTunnel()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            VpnTunnel tunnel = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "office-link" };
            ctx.VpnTunnels.Add(tunnel);
            ctx.VpnLocalEndpoints.Add(new VpnLocalEndpoint
            {
                Id = Guid.NewGuid(), VpnTunnelId = tunnel.Id, ClusterId = clusterId, Subnets = "10.0.0.0/24",
            });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("office-link");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.VpnLocalEndpoints.CountAsync()).Should().Be(1);
    }

    /// <summary>
    /// An Elasticsearch cluster on the OTHER Kubernetes cluster searches one here as a remote. That
    /// configuration lives over there, so it is removed first rather than quietly broken.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenElasticsearchElsewhereSearchesOneHere_IsRefusedNamingTheLink()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ElasticsearchCluster here = new() { Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId, Name = "logs", Namespace = "elastic" };
            ElasticsearchCluster there = new() { Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = otherClusterId, Name = "search", Namespace = "elastic" };
            ctx.ElasticsearchClusters.AddRange(here, there);
            await ctx.SaveChangesAsync();
            ctx.ElasticsearchRemoteLinks.Add(new ElasticsearchRemoteLink
            {
                Id = Guid.NewGuid(), TenantId = tenantId, LocalClusterId = there.Id, RemoteClusterId = here.Id, Alias = "prod-logs",
            });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("prod-logs");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<Guid> SeedDeploymentAsync(string name, Guid onCluster, Guid? parentId = null)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        Guid id = Guid.NewGuid();
        ctx.AppDeployments.Add(new AppDeployment
        {
            Id = id, AppId = appId, Name = name, EnvironmentId = envId, ClusterId = onCluster,
            Namespace = "journal", ParentDeploymentId = parentId,
        });
        await ctx.SaveChangesAsync();
        return id;
    }

    private async Task<(Guid ClusterId, Guid DeploymentId)> SeedAnotherTenantWithADeploymentAsync()
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        Guid theirTenant = Guid.NewGuid(), theirEnv = Guid.NewGuid(), theirCustomer = Guid.NewGuid();
        Guid theirApp = Guid.NewGuid(), theirCluster = Guid.NewGuid(), theirDeployment = Guid.NewGuid();
        ctx.Tenants.Add(new Tenant { Id = theirTenant, Name = "Annan", Slug = $"annan-{theirTenant:N}" });
        ctx.Environments.Add(new Data.Environment { Id = theirEnv, TenantId = theirTenant, Name = "production" });
        ctx.Customers.Add(new Customer { Id = theirCustomer, TenantId = theirTenant, Name = "Annan kund" });
        ctx.Apps.Add(new App { Id = theirApp, CustomerId = theirCustomer, Name = "journal" });
        ctx.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = theirCluster, TenantId = theirTenant, EnvironmentId = theirEnv, Name = "prod-a", ApiServerUrl = "https://c.example.invalid",
        });
        ctx.AppDeployments.Add(new AppDeployment
        {
            Id = theirDeployment, AppId = theirApp, Name = "journal-prod", EnvironmentId = theirEnv, ClusterId = theirCluster, Namespace = "journal",
        });
        await ctx.SaveChangesAsync();
        return (theirCluster, theirDeployment);
    }
}
