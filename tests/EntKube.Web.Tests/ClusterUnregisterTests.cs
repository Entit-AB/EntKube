using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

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

        // The app on the other cluster loses its Elasticsearch link, so the plan lists it and the
        // person confirms it along with everything else the dialog showed.
        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);
        plan!.LinksFromElsewhere.Should().ContainSingle();

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, plan.RemovalIds.ToList());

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

    /// <summary>
    /// A request for just-in-time access that nobody has decided on yet has no access on the
    /// cluster to revoke. It is answered by an approver's Deny or the requester's withdrawal, so
    /// that is what the refusal tells the person to do.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WithAPendingJitRequest_SaysToDenyOrWithdrawIt()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.JitGrants.Add(new JitGrant
            {
                Id = Guid.NewGuid(), TenantId = tenantId, CustomerId = customerId, AppId = appId, EnvironmentId = envId,
                KubernetesClusterId = clusterId, Namespace = "journal", UserId = userId, Reason = "Incident",
                RequestedBy = "ops@entit.se", RequestedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("Deny or withdraw the request first.");
        result.Message.Should().NotContain("Revoke");
    }

    // ── Apps on other clusters that use a service here ────────────────────────

    /// <summary>
    /// Unregistering a cluster takes the data services on it with it — and with them every link an
    /// app has to one of those services, including apps that run on OTHER clusters. A cluster that
    /// only hosts shared services has no deployments of its own, so before this the dialog showed
    /// a plain "Unregister" and the links vanished unseen. The plan now names each one: the app,
    /// where it runs, and the service it loses. An app that was only allowed to use a service here
    /// loses that permission too, and is listed the same way.
    /// </summary>
    [Fact]
    public async Task UnregisterClusterPlan_ListsTheLinksOfAppsOnOtherClustersToServicesHere()
    {
        SeededLink seeded = await SeedAppElsewhereUsingRedisHereAsync();

        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);

        plan.Should().NotBeNull();
        plan!.Deployments.Should().BeEmpty("nothing targets the cluster itself");
        plan.LinksFromElsewhere.Select(l => l.Id).Should().BeEquivalentTo([seeded.BindingId, seeded.AllowanceId]);

        ServiceLinkFromElsewhere binding = plan.LinksFromElsewhere.Single(l => l.Id == seeded.BindingId);
        binding.AppName.Should().Be("journal");
        binding.EnvironmentName.Should().Be("production");
        binding.DeploymentName.Should().Be("journal-prod");
        binding.DeploymentCluster.Should().Be("prod-b");
        binding.Service.Should().Contain("Redis").And.Contain("sessions");

        ServiceLinkFromElsewhere allowance = plan.LinksFromElsewhere.Single(l => l.Id == seeded.AllowanceId);
        allowance.AppName.Should().Be("journal");
        allowance.DeploymentName.Should().BeNull("an allowance is the app's, not one deployment's");
        allowance.Service.Should().Contain("sessions");
    }

    [Fact]
    public async Task UnregisterCluster_WhenAppsElsewhereUseAServiceHere_WithoutConfirmingTheirLinks_Refuses()
    {
        SeededLink seeded = await SeedAppElsewhereUsingRedisHereAsync();

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.LinksFromElsewhere);
        result.Message.Should().Contain("2 links");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.CacheBindings.AnyAsync(b => b.Id == seeded.BindingId)).Should().BeTrue();
        (await check.AppAllowedCaches.AnyAsync(a => a.Id == seeded.AllowanceId)).Should().BeTrue();
    }

    /// <summary>The confirmation covers the links the person saw. One that appeared since refuses it again.</summary>
    [Fact]
    public async Task UnregisterCluster_WhenALinkAppearedAfterTheDialogOpened_RefusesWithTheFreshList()
    {
        SeededLink seeded = await SeedAppElsewhereUsingRedisHereAsync();

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, [seeded.BindingId]);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.LinksFromElsewhere);
        result.Plan.LinksFromElsewhere.Select(l => l.Id).Should().Contain(seeded.AllowanceId);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
    }

    /// <summary>
    /// Confirmed, the links go with the cluster — and only they: the app's deployment on the other
    /// cluster stays, and another tenant's cluster, cache and link are not touched.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WithTheLinksConfirmed_RemovesThemAndLeavesTheDeploymentsAndOtherTenantsAlone()
    {
        SeededLink seeded = await SeedAppElsewhereUsingRedisHereAsync();
        (Guid theirClusterId, Guid theirDeploymentId) = await SeedAnotherTenantWithADeploymentAsync();
        Guid theirBindingId = await SeedRedisWithBindingAsync(theirClusterId, theirDeploymentId, await TenantOfClusterAsync(theirClusterId));

        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);
        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, plan!.RemovalIds.ToList());

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeFalse();
        (await check.CacheBindings.AnyAsync(b => b.Id == seeded.BindingId)).Should().BeFalse();
        (await check.AppAllowedCaches.AnyAsync(a => a.Id == seeded.AllowanceId)).Should().BeFalse();
        (await check.AppDeployments.AnyAsync(d => d.Id == seeded.DeploymentId)).Should().BeTrue();

        (await check.KubernetesClusters.AnyAsync(c => c.Id == theirClusterId)).Should().BeTrue();
        (await check.AppDeployments.AnyAsync(d => d.Id == theirDeploymentId)).Should().BeTrue();
        (await check.CacheBindings.AnyAsync(b => b.Id == theirBindingId)).Should().BeTrue();
    }

    /// <summary>
    /// A link from ANOTHER tenant's deployment to a service here is not this tenant's to remove,
    /// nor to name: the unregister is refused, saying only that another tenant uses a service on
    /// the cluster. Nothing is deleted.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenAnotherTenantsDeploymentUsesAServiceHere_IsRefusedWithoutNamingIt()
    {
        (Guid theirClusterId, Guid theirDeploymentId) = await SeedAnotherTenantWithADeploymentAsync();
        Guid theirBindingId = await SeedRedisWithBindingAsync(clusterId, theirDeploymentId, tenantId);

        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);
        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, plan!.RemovalIds.ToList());

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("another tenant");
        result.Message.Should().NotContain("Annan");
        plan.LinksFromElsewhere.Should().BeEmpty("another tenant's app is not listed by name");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == theirClusterId)).Should().BeTrue();
        (await check.CacheBindings.AnyAsync(b => b.Id == theirBindingId)).Should().BeTrue();
    }

    // ── When the database refuses ─────────────────────────────────────────────

    /// <summary>
    /// The reported crash class: a constraint nobody mapped. Here the database itself refuses the
    /// cluster's delete (a trigger stands in for a reference nobody has cleared). The unregister
    /// comes back Failed with the database's own words, and the transaction rolls back — the
    /// deployment records removed a moment earlier are back, and nothing was recorded as done.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenTheDatabaseRefusesTheDelete_ComesBackFailedAndRollsEverythingBack()
    {
        Guid deploymentId = await SeedDeploymentAsync("journal-prod", clusterId);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            await ctx.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER refuse_cluster_delete BEFORE DELETE ON KubernetesClusters " +
                "BEGIN SELECT RAISE(ABORT, 'held by a reference nobody mapped'); END;");
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, [deploymentId], "ops@entit.se");

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Failed);
        result.Message.Should().Contain("held by a reference nobody mapped");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.AppDeployments.AnyAsync(d => d.Id == deploymentId)).Should().BeTrue();
        (await check.AuditEvents.AnyAsync(e => e.Action == "UnregisterCluster")).Should().BeFalse();
    }

    /// <summary>
    /// The unregister runs serializable, so a concurrent change to what it read makes Postgres
    /// abort it (40001). That is not a broken reference but bad timing, and the person is told to
    /// try again rather than shown a database error.
    /// </summary>
    [Fact]
    public void FromDatabaseRefusal_WithASerializationFailure_SaysTryAgain()
    {
        ClusterUnregisterResult conflict = ClusterUnregisterResult.FromDatabaseRefusal(
            ClusterUnregisterPlan.Empty, new DbUpdateException("wrapped", new FakeDbException("could not serialize access", "40001")));
        ClusterUnregisterResult broken = ClusterUnregisterResult.FromDatabaseRefusal(
            ClusterUnregisterPlan.Empty, new FakeDbException("violates foreign key constraint", "23503"));

        conflict.Outcome.Should().Be(ClusterUnregisterOutcome.Failed);
        conflict.Message.Should().Contain("try again");
        broken.Outcome.Should().Be(ClusterUnregisterOutcome.Failed);
        broken.Message.Should().Contain("violates foreign key constraint");
        broken.Message.Should().NotContain("try again");
    }

    /// <summary>
    /// SQL Server is the default provider, and it does not report a conflict as a SQLSTATE: a
    /// serializable transaction that loses comes back as the deadlock victim (error 1205), and a
    /// snapshot transaction as an update conflict (3960). Both are timing, not a fault.
    /// </summary>
    [Fact]
    public void FromDatabaseRefusal_WithASqlServerDeadlock_SaysTryAgain()
    {
        ClusterUnregisterResult conflict = ClusterUnregisterResult.FromDatabaseRefusal(
            ClusterUnregisterPlan.Empty, new DbUpdateException("wrapped", new SqlException("Transaction (Process ID 61) was deadlocked", 1205)));

        conflict.Outcome.Should().Be(ClusterUnregisterOutcome.Failed);
        conflict.Message.Should().Contain("try again");
        conflict.Message.Should().NotContain("deadlocked");
    }

    [Theory]
    [InlineData(1205, true)]
    [InlineData(3960, true)]
    [InlineData(547, false)]
    public void IsConcurrencyConflict_WithASqlServerError_RecognisesDeadlocksAndSnapshotConflicts(int number, bool conflict)
    {
        ClusterUnregisterResult.IsConcurrencyConflict(new SqlException("SQL Server said no", number)).Should().Be(conflict);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(19, false)]
    public void IsConcurrencyConflict_WithASqliteError_RecognisesBusyAndLocked(int code, bool conflict)
    {
        ClusterUnregisterResult.IsConcurrencyConflict(new Microsoft.Data.Sqlite.SqliteException("SQLite said no", code)).Should().Be(conflict);
    }

    [Theory]
    [InlineData("40001", true)]
    [InlineData("40P01", true)]
    [InlineData("23503", false)]
    public void IsConcurrencyConflict_WithASqlState_RecognisesSerializationFailuresAndDeadlocks(string sqlState, bool conflict)
    {
        ClusterUnregisterResult.IsConcurrencyConflict(
            new DbUpdateException("wrapped", new FakeDbException("Postgres said no", sqlState))).Should().Be(conflict);
    }

    /// <summary>
    /// Reading the plan happens inside the serializable transaction too, and on Postgres a
    /// conflict can surface at any statement — so a failure while reading it comes back as an
    /// answer like any other, not as an exception the page has to catch. Here a table the plan
    /// reads has gone from under it.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenReadingThePlanFails_ComesBackFailedInsteadOfThrowing()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            await ctx.Database.ExecuteSqlRawAsync("DROP TABLE VpnLocalEndpoints;");
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Failed);
        result.Message.Should().Contain("VpnLocalEndpoints");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
    }

    /// <summary>
    /// The components are Catalog's, read before the transaction opens; a component added in
    /// between would take its Keycloak realms, and every app's binding to them, along unseen. So
    /// once the plan is read the components are asked for again, and if the set changed the
    /// unregister is refused with "try again" rather than deleting what nobody listed.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenTheClustersComponentsChangedSinceThePlan_RefusesAndChangesNothing()
    {
        Mock<EntKube.Contracts.Catalog.ICatalogApi> catalog = new();
        catalog.Setup(c => c.GetComponentsForTenantAsync(tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<EntKube.Contracts.Catalog.InstalledComponent>());
        catalog.Setup(c => c.GetComponentsForClusterAsync(tenantId, clusterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new EntKube.Contracts.Catalog.InstalledComponent(
                    Guid.NewGuid(), tenantId, clusterId, "prod-a", envId, "keycloak", "keycloak",
                    EntKube.Contracts.Catalog.ComponentStatus.Installed, "keycloak", "keycloak", null, null, null, null, null, DateTime.UtcNow),
            ]);
        TenantService sut = new(db.Factory, db.CreateVaultService(), catalog.Object);

        ClusterUnregisterResult result = await sut.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Failed);
        result.Message.Should().Contain("try again");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
    }

    // ── The cluster's own settings ────────────────────────────────────────────

    /// <summary>
    /// A maintenance window and an alert routing rule can be scoped to one cluster, and "no
    /// cluster" means "every cluster" to everything that reads them. The database would set their
    /// cluster to null when the cluster goes — turning a window for this cluster into one that
    /// silences incidents on every cluster, and a rule matching it into a rule matching all. So
    /// they are the cluster's own settings and go with it; the plan says which.
    /// </summary>
    [Fact]
    public async Task UnregisterClusterPlan_WithAMaintenanceWindowAndARoutingRuleForIt_ListsThem()
    {
        await SeedWindowAndRuleAsync(clusterId, "Patch night", "Silence dev");
        await SeedWindowAndRuleAsync(otherClusterId, "Patch night on b", "Silence b");

        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);

        plan!.ClusterSettings.Should().BeEquivalentTo(
            ["maintenance window \"Patch night\"", "alert routing rule \"Silence dev\""]);
    }

    [Fact]
    public async Task UnregisterCluster_WithAMaintenanceWindowAndARoutingRuleForIt_RemovesThemRatherThanWideningThemToEveryCluster()
    {
        (Guid windowHere, Guid ruleHere) = await SeedWindowAndRuleAsync(clusterId, "Patch night", "Silence dev");
        (Guid windowThere, Guid ruleThere) = await SeedWindowAndRuleAsync(otherClusterId, "Patch night on b", "Silence b");

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, [], "ops@entit.se");

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.MaintenanceWindows.AnyAsync(w => w.Id == windowHere)).Should().BeFalse();
        (await check.AlertRoutingRules.AnyAsync(r => r.Id == ruleHere)).Should().BeFalse();
        (await check.MaintenanceWindows.AnyAsync(w => w.ClusterId == null)).Should().BeFalse("a window with no cluster is a window for every cluster");
        (await check.AlertRoutingRules.AnyAsync(r => r.MatchClusterId == null)).Should().BeFalse("a rule with no cluster matches every cluster");

        // The other cluster's are exactly as they were.
        (await check.MaintenanceWindows.SingleAsync(w => w.Id == windowThere)).ClusterId.Should().Be(otherClusterId);
        (await check.AlertRoutingRules.SingleAsync(r => r.Id == ruleThere)).MatchClusterId.Should().Be(otherClusterId);

        // And the audit trail says they went.
        AuditEvent unregistered = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == "UnregisterCluster");
        unregistered.Details.Should().Contain("Patch night").And.Contain("Silence dev");
    }

    // ── Components elsewhere that use a database here ─────────────────────────

    /// <summary>
    /// A Keycloak on ANOTHER cluster can keep its own data in a PostgreSQL database here. The
    /// database goes with this cluster, and the database would quietly clear Keycloak's pointer
    /// to it — after which EntKube stops writing Keycloak's database settings. That is not a
    /// link to remove but a dependency to move, so it refuses the unregister, naming both.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WhenKeycloakOnAnotherClusterUsesADatabaseHere_IsRefusedNamingBoth()
    {
        Guid databaseId = await SeedCnpgDatabaseAsync(clusterId, tenantId, "keycloak-db");
        Guid configId = await SeedKeycloakAsync(otherClusterId, tenantId, databaseId);

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("Keycloak on prod-b uses the database \"keycloak-db\" on this cluster").And.Contain("Move it");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KubernetesClusters.AnyAsync(c => c.Id == clusterId)).Should().BeTrue();
        (await check.KeycloakComponentConfigs.SingleAsync(k => k.Id == configId)).CnpgDatabaseId.Should().Be(databaseId);
    }

    [Fact]
    public async Task UnregisterCluster_WhenHarborOnAnotherClusterUsesADatabaseHere_IsRefusedNamingBoth()
    {
        Guid databaseId = await SeedCnpgDatabaseAsync(clusterId, tenantId, "harbor-db");
        Guid configId;

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ClusterComponent harbor = new() { Id = Guid.NewGuid(), ClusterId = otherClusterId, Name = "harbor", ComponentType = "harbor" };
            ctx.ClusterComponents.Add(harbor);
            await ctx.SaveChangesAsync();

            HarborComponentConfig config = new() { Id = Guid.NewGuid(), TenantId = tenantId, ClusterComponentId = harbor.Id, CnpgDatabaseId = databaseId };
            ctx.HarborComponentConfigs.Add(config);
            await ctx.SaveChangesAsync();
            configId = config.Id;
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("Harbor on prod-b uses the database \"harbor-db\" on this cluster");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.HarborComponentConfigs.SingleAsync(h => h.Id == configId)).CnpgDatabaseId.Should().Be(databaseId);
    }

    /// <summary>Another tenant's Keycloak on a database here refuses it too — without naming anything of theirs.</summary>
    [Fact]
    public async Task UnregisterCluster_WhenAnotherTenantsKeycloakUsesADatabaseHere_IsRefusedWithoutNamingIt()
    {
        (Guid theirClusterId, _) = await SeedAnotherTenantWithADeploymentAsync();
        Guid theirTenant = await TenantOfClusterAsync(theirClusterId);
        Guid databaseId = await SeedCnpgDatabaseAsync(clusterId, tenantId, "shared-db");
        await SeedKeycloakAsync(theirClusterId, theirTenant, databaseId);

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Blocked);
        result.Message.Should().Contain("another tenant");
        result.Message.Should().NotContain("Keycloak on");
    }

    /// <summary>
    /// A Keycloak realm or a Harbor project on this cluster can be linked to an app. The realm
    /// and the project go with the cluster, and with them the app's link — wherever the app runs.
    /// They are listed like any other link, and go only when confirmed.
    /// </summary>
    [Fact]
    public async Task UnregisterClusterPlan_WithARealmAndARegistryProjectHereLinkedToAnApp_ListsBothLinks()
    {
        (Guid realmId, Guid projectId) = await SeedRealmAndRegistryProjectLinkedToTheAppAsync();

        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);

        plan!.LinksFromElsewhere.Select(l => l.Id).Should().BeEquivalentTo([realmId, projectId]);

        ServiceLinkFromElsewhere realm = plan.LinksFromElsewhere.Single(l => l.Id == realmId);
        realm.AppName.Should().Be("journal");
        realm.DeploymentName.Should().BeNull("a realm is linked to the app, not to one deployment");
        realm.Service.Should().Contain("Keycloak realm").And.Contain("patients");

        ServiceLinkFromElsewhere project = plan.LinksFromElsewhere.Single(l => l.Id == projectId);
        project.Service.Should().Contain("Harbor project").And.Contain("journal-images");
    }

    [Fact]
    public async Task UnregisterCluster_WithARealmLinkedToAnApp_GoesOnlyWhenTheLinkIsConfirmed()
    {
        (Guid realmId, _) = await SeedRealmAndRegistryProjectLinkedToTheAppAsync();

        ClusterUnregisterResult refused = await tenants.UnregisterClusterAsync(tenantId, clusterId, []);

        refused.Outcome.Should().Be(ClusterUnregisterOutcome.LinksFromElsewhere);

        await using (ApplicationDbContext between = db.CreateContext())
        {
            (await between.KeycloakRealms.AnyAsync(r => r.Id == realmId)).Should().BeTrue();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, refused.Plan.RemovalIds.ToList());

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.KeycloakRealms.AnyAsync(r => r.Id == realmId)).Should().BeFalse();
        (await check.Apps.AnyAsync(a => a.Id == appId)).Should().BeTrue();
    }

    /// <summary>
    /// An app's allowance to use a cache here goes with the cache even when every deployment of
    /// that app in the environment goes with the cluster too. The app stays, and loses the
    /// permission, so the plan lists it and the audit trail names it.
    /// </summary>
    [Fact]
    public async Task UnregisterClusterPlan_WhenTheAppsDeploymentsAllGoWithTheCluster_StillListsItsAllowance()
    {
        Guid deploymentId = await SeedDeploymentAsync("journal-prod", clusterId);
        Guid bindingId = await SeedRedisWithBindingAsync(clusterId, deploymentId, tenantId);
        Guid allowanceId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid redisId = await ctx.CacheBindings.Where(b => b.Id == bindingId).Select(b => b.RedisClusterId).SingleAsync();
            ctx.AppAllowedCaches.Add(new AppAllowedCache { Id = allowanceId, AppId = appId, EnvironmentId = envId, RedisClusterId = redisId });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterPlan? plan = await tenants.GetClusterUnregisterPlanAsync(tenantId, clusterId);

        plan!.LinksFromElsewhere.Select(l => l.Id).Should().Equal(allowanceId);

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, plan.RemovalIds.ToList(), "ops@entit.se");

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        AuditEvent unregistered = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == "UnregisterCluster");
        unregistered.Details.Should().Contain(allowanceId.ToString());
    }

    // ── The audit trail ───────────────────────────────────────────────────────

    /// <summary>
    /// Unregistering leaves a trace: who did it, which cluster, and which deployment records went
    /// with it. And the history of those deployments is kept — their audit events used to go with
    /// them by cascade; now they stay, no longer attached to a deployment that does not exist.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_RecordsWhoDidItAndKeepsTheRemovedDeploymentsHistory()
    {
        Guid deploymentId = await SeedDeploymentAsync("journal-prod", clusterId);
        Guid earlierEventId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AuditEvents.Add(new AuditEvent
            {
                Id = earlierEventId, DeploymentId = deploymentId, Action = "RestartWorkload", ResourceKind = "Deployment",
                ResourceName = "journal", PerformedBy = "someone@entit.se", Details = "Restarted by hand.",
            });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, [deploymentId], "ops@entit.se");

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();

        AuditEvent unregistered = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == "UnregisterCluster");
        unregistered.PerformedBy.Should().Be("ops@entit.se");
        unregistered.ResourceKind.Should().Be("KubernetesCluster");
        unregistered.ResourceName.Should().Be("prod-a");
        unregistered.Details.Should().Contain(clusterId.ToString()).And.Contain(deploymentId.ToString()).And.Contain("journal-prod");

        AuditEvent earlier = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.Id == earlierEventId);
        earlier.DeploymentId.Should().BeNull();
        earlier.Action.Should().Be("RestartWorkload");

        // Let go of its deployment, the event still says which one it was about — by id, and by
        // app, environment and name — and what it said before.
        earlier.Details.Should().Contain(deploymentId.ToString())
            .And.Contain("journal/production/journal-prod")
            .And.Contain("Restarted by hand.");
    }

    /// <summary>
    /// The audit text has a column of 1000 characters, and Postgres and SQL Server refuse a value
    /// that does not fit — which would fail the whole unregister. A cluster with many deployments,
    /// and history that already fills its column, still unregisters, with the text cut to fit.
    /// </summary>
    [Fact]
    public async Task UnregisterCluster_WithManyDeploymentsAndFullHistory_KeepsTheAuditTextWithinItsColumn()
    {
        List<Guid> deploymentIds = [];

        for (int i = 0; i < 30; i++)
        {
            deploymentIds.Add(await SeedDeploymentAsync($"journal-deployment-with-a-long-name-{i:D2}", clusterId));
        }

        Guid fullEventId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AuditEvents.Add(new AuditEvent
            {
                Id = fullEventId, DeploymentId = deploymentIds[0], Action = "RestartWorkload", ResourceKind = "Deployment",
                Details = new string('x', 1000),
            });
            await ctx.SaveChangesAsync();
        }

        ClusterUnregisterResult result = await tenants.UnregisterClusterAsync(tenantId, clusterId, deploymentIds, "ops@entit.se");

        result.Outcome.Should().Be(ClusterUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        AuditEvent unregistered = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.Action == "UnregisterCluster");
        unregistered.Details!.Length.Should().BeLessThanOrEqualTo(1000);

        AuditEvent full = await check.AuditEvents.AsNoTracking().SingleAsync(e => e.Id == fullEventId);
        full.Details!.Length.Should().BeLessThanOrEqualTo(1000);
        full.Details.Should().Contain(deploymentIds[0].ToString());
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private sealed record SeededLink(Guid DeploymentId, Guid BindingId, Guid AllowanceId);

    /// <summary>
    /// Redis "sessions" on the cluster being unregistered, used by the app's deployment on the
    /// OTHER cluster (a cache binding), and the app allowed to use it in production.
    /// </summary>
    private async Task<SeededLink> SeedAppElsewhereUsingRedisHereAsync()
    {
        Guid deploymentId = await SeedDeploymentAsync("journal-prod", otherClusterId);
        Guid bindingId = await SeedRedisWithBindingAsync(clusterId, deploymentId, tenantId);
        Guid allowanceId = Guid.NewGuid();

        await using ApplicationDbContext ctx = db.CreateContext();
        Guid redisId = await ctx.CacheBindings.Where(b => b.Id == bindingId).Select(b => b.RedisClusterId).SingleAsync();
        ctx.AppAllowedCaches.Add(new AppAllowedCache { Id = allowanceId, AppId = appId, EnvironmentId = envId, RedisClusterId = redisId });
        await ctx.SaveChangesAsync();

        return new SeededLink(deploymentId, bindingId, allowanceId);
    }

    private async Task<Guid> SeedRedisWithBindingAsync(Guid onCluster, Guid deploymentId, Guid owner)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        RedisCluster redis = new()
        {
            Id = Guid.NewGuid(), TenantId = owner, KubernetesClusterId = onCluster, Name = "sessions",
            Namespace = "redis", RedisVersion = "7.2", StorageSize = "1Gi",
        };
        ctx.RedisClusters.Add(redis);
        await ctx.SaveChangesAsync();

        Guid bindingId = Guid.NewGuid();
        ctx.CacheBindings.Add(new CacheBinding
        {
            Id = bindingId, TenantId = owner, RedisClusterId = redis.Id, AppDeploymentId = deploymentId, KubernetesSecretName = "journal-redis",
        });
        await ctx.SaveChangesAsync();
        return bindingId;
    }

    private async Task<Guid> TenantOfClusterAsync(Guid id)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        return await ctx.KubernetesClusters.Where(c => c.Id == id).Select(c => c.TenantId).SingleAsync();
    }

    /// <summary>A maintenance window and a suppressing alert routing rule scoped to one cluster.</summary>
    private async Task<(Guid WindowId, Guid RuleId)> SeedWindowAndRuleAsync(Guid onCluster, string window, string rule)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        MaintenanceWindow maintenance = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ClusterId = onCluster, Title = window,
            StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddHours(2), CreatedBy = "ops@entit.se",
        };
        AlertRoutingRule routing = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = rule, MatchClusterId = onCluster, SuppressIncident = true };
        ctx.MaintenanceWindows.Add(maintenance);
        ctx.AlertRoutingRules.Add(routing);
        await ctx.SaveChangesAsync();
        return (maintenance.Id, routing.Id);
    }

    /// <summary>A CloudNativePG cluster on a Kubernetes cluster, with one database in it.</summary>
    private async Task<Guid> SeedCnpgDatabaseAsync(Guid onCluster, Guid owner, string name)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        CnpgCluster postgres = new()
        {
            Id = Guid.NewGuid(), TenantId = owner, KubernetesClusterId = onCluster, Name = "pg", Namespace = "pg",
            PostgresVersion = "16", StorageSize = "1Gi",
        };
        ctx.CnpgClusters.Add(postgres);
        await ctx.SaveChangesAsync();

        CnpgDatabase database = new() { Id = Guid.NewGuid(), CnpgClusterId = postgres.Id, Name = name, Owner = name };
        ctx.CnpgDatabases.Add(database);
        await ctx.SaveChangesAsync();
        return database.Id;
    }

    /// <summary>A Keycloak component on a cluster, keeping its own data in the given database.</summary>
    private async Task<Guid> SeedKeycloakAsync(Guid onCluster, Guid owner, Guid cnpgDatabaseId)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        ClusterComponent keycloak = new() { Id = Guid.NewGuid(), ClusterId = onCluster, Name = "keycloak", ComponentType = "keycloak" };
        ctx.ClusterComponents.Add(keycloak);
        await ctx.SaveChangesAsync();

        KeycloakComponentConfig config = new() { Id = Guid.NewGuid(), TenantId = owner, ClusterComponentId = keycloak.Id, CnpgDatabaseId = cnpgDatabaseId };
        ctx.KeycloakComponentConfigs.Add(config);
        await ctx.SaveChangesAsync();
        return config.Id;
    }

    /// <summary>A Keycloak realm and a Harbor project on this cluster, both linked to the app.</summary>
    private async Task<(Guid RealmId, Guid ProjectId)> SeedRealmAndRegistryProjectLinkedToTheAppAsync()
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        ClusterComponent keycloak = new() { Id = Guid.NewGuid(), ClusterId = clusterId, Name = "keycloak", ComponentType = "keycloak" };
        ClusterComponent harbor = new() { Id = Guid.NewGuid(), ClusterId = clusterId, Name = "harbor", ComponentType = "harbor" };
        ctx.ClusterComponents.AddRange(keycloak, harbor);
        await ctx.SaveChangesAsync();

        KeycloakComponentConfig keycloakConfig = new() { Id = Guid.NewGuid(), TenantId = tenantId, ClusterComponentId = keycloak.Id };
        HarborComponentConfig harborConfig = new() { Id = Guid.NewGuid(), TenantId = tenantId, ClusterComponentId = harbor.Id };
        ctx.KeycloakComponentConfigs.Add(keycloakConfig);
        ctx.HarborComponentConfigs.Add(harborConfig);
        await ctx.SaveChangesAsync();

        KeycloakRealm realm = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, KeycloakComponentConfigId = keycloakConfig.Id,
            RealmName = "patients", DisplayName = "Patients", LinkedAppId = appId,
        };
        HarborProject project = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, HarborComponentConfigId = harborConfig.Id,
            ProjectName = "journal-images", LinkedAppId = appId,
        };
        ctx.KeycloakRealms.Add(realm);
        ctx.HarborProjects.Add(project);
        await ctx.SaveChangesAsync();
        return (realm.Id, project.Id);
    }

    /// <summary>
    /// A SQL Server error, the way Microsoft.Data.SqlClient reports one: no SQLSTATE, an error
    /// number instead. The real one cannot be constructed outside its library, so this stands in
    /// for it under the same type name.
    /// </summary>
    private sealed class SqlException(string message, int number) : System.Data.Common.DbException(message)
    {
        public int Number { get; } = number;
    }

    /// <summary>A database error with a SQLSTATE, the way Npgsql reports one.</summary>
    private sealed class FakeDbException(string message, string sqlState) : System.Data.Common.DbException(message)
    {
        public override string SqlState { get; } = sqlState;
    }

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
