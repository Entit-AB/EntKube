using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EntKube.Web.Tests;

/// <summary>
/// The cluster page's "Unregister" confirmation, rendered.
///
/// <para><b>Why the confirmation is its own component.</b> <c>ClusterDetail</c> injects some
/// twenty-five services and cannot be rendered in a test without standing all of them up. The
/// unregister decision itself lives in <see cref="TenantService.UnregisterClusterAsync"/>; the
/// confirmation that shows it and reports what came back is small enough to render here, and
/// <c>ClusterDetail</c> only mounts it.</para>
///
/// <para>What a person must see: the deployments that still target the cluster (app,
/// environment, deployment name), a Cancel, and a second button that says exactly what it
/// removes. A refusal or a failure is shown on the page. Before this, the page called the delete
/// and let the database's refusal escape as "an error has occurred".</para>
/// </summary>
public class ClusterUnregisterConfirmRenderTests : BunitContext, IDisposable
{
    private readonly InterceptingTestDb testDb;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid envId = Guid.NewGuid();
    private readonly Guid appId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid otherClusterId = Guid.NewGuid();
    private readonly ToastService toasts = new();

    public ClusterUnregisterConfirmRenderTests()
    {
        testDb = new InterceptingTestDb(new byte[32]);

        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            Guid customerId = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            ctx.Environments.Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
            ctx.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Region Skåne" });
            // The app is named unlike any of its deployments, so a cell that shows the app is
            // told apart from one that shows a deployment.
            ctx.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "Patientportal" });
            ctx.KubernetesClusters.AddRange(
                new KubernetesCluster
                {
                    Id = clusterId, TenantId = tenantId, EnvironmentId = envId, Name = "prod-a", ApiServerUrl = "https://a.example.invalid",
                },
                new KubernetesCluster
                {
                    Id = otherClusterId, TenantId = tenantId, EnvironmentId = envId, Name = "prod-b", ApiServerUrl = "https://b.example.invalid",
                });
            ctx.SaveChanges();
        }

        Services.AddSingleton(new TenantService(
            testDb.Factory, testDb.CreateVaultService(), new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory)));
        Services.AddSingleton(toasts);
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs("ops@entit.se"));
        Services.AddScoped<CurrentActor>();
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void The_confirmation_lists_the_deployments_and_offers_to_remove_them()
    {
        SeedDeployment("journal-prod");
        SeedDeployment("journal-worker");

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("journal-worker"));

        // Each deployment by app, environment and name — row by row, cell by cell.
        Rows(cut, "unregister-deployments").Should().BeEquivalentTo(
            new List<string[]>
            {
                new[] { "Patientportal", "production", "journal-prod" },
                new[] { "Patientportal", "production", "journal-worker" },
            },
            options => options.WithStrictOrdering());

        // Cancel, and the second button saying exactly what it removes. No plain "Unregister".
        cut.Find("[data-test=unregister-cancel]").Should().NotBeNull();
        cut.Find("[data-test=unregister-with-deployments]").TextContent.Trim()
            .Should().Be("Unregister and remove these 2 deployment records");
        cut.FindAll("[data-test=unregister-plain]").Should().BeEmpty();
    }

    [Fact]
    public void Confirming_the_removal_unregisters_the_cluster_and_tells_the_page()
    {
        SeedDeployment("journal-prod");
        bool unregistered = false;

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => unregistered = true);
        cut.WaitForElement("[data-test=unregister-with-deployments]").Click();

        cut.WaitForAssertion(() => unregistered.Should().BeTrue());

        using ApplicationDbContext check = testDb.CreateContext();
        check.KubernetesClusters.Any(c => c.Id == clusterId).Should().BeFalse();
        check.AppDeployments.Any(d => d.ClusterId == clusterId).Should().BeFalse();

        // Recorded under the signed-in person's name.
        check.AuditEvents.Single(e => e.Action == "UnregisterCluster").PerformedBy.Should().Be("ops@entit.se");
    }

    /// <summary>
    /// Removing deployment records needs Deployments: Manage as well as Clusters: Manage. Somebody
    /// with only the cluster permission is told so, and the button does not offer it.
    /// </summary>
    [Fact]
    public void Without_Deployments_Manage_the_removal_is_not_offered()
    {
        SeedDeployment("journal-prod");
        EffectivePermissions clustersOnly = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Clusters] = AccessLevel.Manage,
            [TenantFeature.Deployments] = AccessLevel.Edit,
        });

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(clustersOnly, () => { });

        IElement button = cut.WaitForElement("[data-test=unregister-with-deployments]");
        button.HasAttribute("disabled").Should().BeTrue();
        cut.Markup.Should().Contain("Deployments: Manage");
    }

    /// <summary>
    /// The page opened with nothing targeting the cluster; a deployment arrived before the click.
    /// The refusal comes back from the service and is shown — with the deployment now listed —
    /// instead of escaping as an unhandled exception.
    /// </summary>
    [Fact]
    public void A_refusal_is_shown_on_the_page_not_thrown()
    {
        bool unregistered = false;
        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => unregistered = true);
        IElement plain = cut.WaitForElement("[data-test=unregister-plain]");

        SeedDeployment("journal-late");
        plain.Click();

        cut.WaitForAssertion(() => cut.Find("[data-test=unregister-error]").TextContent.Should().Contain("deployment"));
        cut.Markup.Should().Contain("journal-late");
        unregistered.Should().BeFalse();

        using ApplicationDbContext check = testDb.CreateContext();
        check.KubernetesClusters.Any(c => c.Id == clusterId).Should().BeTrue();
    }

    [Fact]
    public void A_cluster_in_a_vpn_tunnel_shows_why_it_cannot_be_unregistered()
    {
        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            VpnTunnel tunnel = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "office-link" };
            ctx.VpnTunnels.Add(tunnel);
            ctx.VpnLocalEndpoints.Add(new VpnLocalEndpoint { Id = Guid.NewGuid(), VpnTunnelId = tunnel.Id, ClusterId = clusterId, Subnets = "10.0.0.0/24" });
            ctx.SaveChanges();
        }

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("office-link"));
        cut.FindAll("[data-test=unregister-plain]").Should().BeEmpty();
        cut.FindAll("[data-test=unregister-with-deployments]").Should().BeEmpty();
    }

    /// <summary>
    /// The real guard is in the handler: a Blazor event runs on the server whatever the page
    /// showed. Fired anyway — a stale page, or an event sent by hand — with Deployments only at
    /// Edit, nothing is removed and the person is told which permission it needed.
    /// </summary>
    [Fact]
    public async Task Removing_deployment_records_is_refused_in_the_handler_without_Deployments_Manage()
    {
        Guid deploymentId = SeedDeployment("journal-prod");
        EffectivePermissions deploymentsEditOnly = Holding(clusters: AccessLevel.Manage, deployments: AccessLevel.Edit);

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(deploymentsEditOnly, () => { });
        await ClickAnywayAsync(cut, "[data-test=unregister-with-deployments]");

        toasts.Toasts.Select(t => t.Message).Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Deployments, AccessLevel.Manage));
        StillThere(deploymentId);
    }

    /// <summary>The mirror case: the deployments' permission without the cluster's.</summary>
    [Fact]
    public async Task Removing_deployment_records_is_refused_in_the_handler_without_Clusters_Manage()
    {
        Guid deploymentId = SeedDeployment("journal-prod");
        EffectivePermissions clustersEditOnly = Holding(clusters: AccessLevel.Edit, deployments: AccessLevel.Manage);

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(clustersEditOnly, () => { });
        await ClickAnywayAsync(cut, "[data-test=unregister-with-deployments]");

        toasts.Toasts.Select(t => t.Message).Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Clusters, AccessLevel.Manage));
        StillThere(deploymentId);
    }

    /// <summary>
    /// Even with nothing targeting it, unregistering a cluster makes EntKube forget its kubeconfig
    /// and components: Clusters: Manage. Below it the button is not offered, and the handler
    /// refuses if it is fired anyway.
    /// </summary>
    [Fact]
    public async Task A_plain_unregister_is_refused_below_Clusters_Manage()
    {
        EffectivePermissions clustersEdit = Holding(clusters: AccessLevel.Edit, deployments: AccessLevel.Manage);

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(clustersEdit, () => { });

        cut.WaitForElement("[data-test=unregister-plain]").HasAttribute("disabled").Should().BeTrue();
        cut.Markup.Should().Contain("Clusters: Manage");

        await ClickAnywayAsync(cut, "[data-test=unregister-plain]");

        toasts.Toasts.Select(t => t.Message).Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Clusters, AccessLevel.Manage));
        using ApplicationDbContext check = testDb.CreateContext();
        check.KubernetesClusters.Any(c => c.Id == clusterId).Should().BeTrue();
    }

    /// <summary>
    /// The reported crash: the unregister threw and the page died with "an error has occurred".
    /// Whatever the service throws — here a table it reads has gone from under it — is shown in
    /// the dialog, and the page is not told the cluster went.
    /// </summary>
    [Fact]
    public void An_exception_from_the_unregister_is_shown_in_the_dialog_not_thrown()
    {
        bool unregistered = false;
        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => unregistered = true);
        IElement plain = cut.WaitForElement("[data-test=unregister-plain]");

        // Catalog's table: the components are asked of Catalog before the unregister's own
        // transaction, so this one escapes the service rather than coming back as Failed.
        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            ctx.Database.ExecuteSqlRaw("DROP TABLE ClusterComponents;");
        }

        plain.Click();

        cut.WaitForAssertion(() => cut.Find("[data-test=unregister-error]").TextContent.Should().Contain("ClusterComponents"));
        unregistered.Should().BeFalse();
    }

    /// <summary>
    /// The cluster was unregistered and committed; it is the page's refresh afterwards that
    /// failed. The person is told exactly that — not that unregistering failed, which would send
    /// them to retry something already done.
    /// </summary>
    [Fact]
    public void A_failed_refresh_after_unregistering_says_the_cluster_was_unregistered()
    {
        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(
            EffectivePermissions.Everything, () => throw new InvalidOperationException("the list is unavailable"));

        cut.WaitForElement("[data-test=unregister-plain]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-test=unregister-error]").TextContent
            .Should().Contain("The cluster was unregistered, but the list could not be refreshed: the list is unavailable"));
        cut.FindAll("[data-test=unregister-plain]").Should().BeEmpty();

        using ApplicationDbContext check = testDb.CreateContext();
        check.KubernetesClusters.Any(c => c.Id == clusterId).Should().BeFalse();
    }

    /// <summary>
    /// Somebody else unregistered the cluster while the dialog was open. The dialog says so and
    /// closes down to its "cannot be unregistered from here" state, instead of offering the same
    /// button again for a cluster that is no longer there.
    /// </summary>
    [Fact]
    public async Task A_cluster_unregistered_elsewhere_closes_the_dialog_down()
    {
        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });
        IElement plain = cut.WaitForElement("[data-test=unregister-plain]");

        await Services.GetRequiredService<TenantService>().UnregisterClusterAsync(tenantId, clusterId);
        plain.Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("cannot be unregistered from here"));
        cut.Find("[data-test=unregister-error]").TextContent.Should().Contain("not registered in this tenant any more");
        cut.FindAll("[data-test=unregister-plain]").Should().BeEmpty();
    }

    /// <summary>
    /// A cluster that only hosts a service used by an app on another cluster: the dialog names
    /// that app, where it runs and the service it loses, and asks for the removal to be confirmed.
    /// </summary>
    [Fact]
    public void Apps_on_other_clusters_that_lose_a_service_here_are_listed_and_confirmed()
    {
        Guid elsewhere = SeedDeployment("journal-prod", otherClusterId);

        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            RedisCluster redis = new()
            {
                Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId, Name = "sessions",
                Namespace = "redis", RedisVersion = "7.2", StorageSize = "1Gi",
            };
            ctx.RedisClusters.Add(redis);
            ctx.SaveChanges();
            ctx.CacheBindings.Add(new CacheBinding
            {
                Id = Guid.NewGuid(), TenantId = tenantId, RedisClusterId = redis.Id, AppDeploymentId = elsewhere, KubernetesSecretName = "journal-redis",
            });
            ctx.SaveChanges();
        }

        bool unregistered = false;
        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => unregistered = true);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("These apps lose their link to a service on this cluster"));
        string[] row = Rows(cut, "unregister-links").Should().ContainSingle().Subject;
        row[0].Should().Be("Patientportal");
        row[1].Should().Be("production");
        row[2].Should().Contain("journal-prod").And.Contain("prod-b");
        row[3].Should().Contain("Redis").And.Contain("sessions");

        IElement remove = cut.Find("[data-test=unregister-with-deployments]");
        remove.TextContent.Trim().Should().Be("Unregister and remove this link");
        remove.Click();

        cut.WaitForAssertion(() => unregistered.Should().BeTrue());
        using ApplicationDbContext check = testDb.CreateContext();
        check.CacheBindings.Any().Should().BeFalse();
        check.AppDeployments.Any(d => d.Id == elsewhere).Should().BeTrue();
    }

    /// <summary>
    /// When the plan lists only links — no deployment record goes — the person without both
    /// permissions is told what removing THESE needs, not to "move the deployments first": there
    /// are none to move.
    /// </summary>
    [Fact]
    public void ClusterUnregisterConfirm_WithOnlyLinksAndWithoutDeploymentsManage_SaysRemovingTheseLinksNeedsBoth()
    {
        Guid elsewhere = SeedDeployment("journal-prod", otherClusterId);
        SeedRedisBinding(elsewhere);

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(
            Holding(clusters: AccessLevel.Manage, deployments: AccessLevel.Edit), () => { });

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Removing these links needs Clusters: Manage and Deployments: Manage."));
        cut.Markup.Should().NotContain("move the deployments first");
    }

    /// <summary>
    /// A maintenance window or alert routing rule for this cluster goes with it — left behind,
    /// it would apply to every cluster. The dialog says so before anyone confirms, even when
    /// nothing else stands in the way.
    /// </summary>
    [Fact]
    public void ClusterUnregisterConfirm_WithAMaintenanceWindowForTheCluster_SaysItGoesWithTheCluster()
    {
        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            ctx.MaintenanceWindows.Add(new MaintenanceWindow
            {
                Id = Guid.NewGuid(), TenantId = tenantId, ClusterId = clusterId, Title = "Patch night",
                StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddHours(2), CreatedBy = "ops@entit.se",
            });
            ctx.SaveChanges();
        }

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        IElement settings = cut.WaitForElement("[data-test=unregister-cluster-settings]");
        settings.TextContent.Should().Contain("Settings filed against this cluster are removed with it")
            .And.Contain("Patch night");
        cut.Find("[data-test=unregister-plain]").Should().NotBeNull();
    }

    /// <summary>
    /// Another tenant's settings for this cluster go too, and the dialog says how many without
    /// naming them. A vault secret that synced to the cluster stops syncing, and the dialog
    /// says how many of those there are as well.
    /// </summary>
    [Fact]
    public void ClusterUnregisterConfirm_WithAnotherTenantsWindowAndASyncingVaultSecret_CountsThem()
    {
        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            Guid theirTenant = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = theirTenant, Name = "Annan", Slug = $"annan-{theirTenant:N}" });
            ctx.MaintenanceWindows.Add(new MaintenanceWindow
            {
                Id = Guid.NewGuid(), TenantId = theirTenant, ClusterId = clusterId, Title = "Their patch night",
                StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddHours(2), CreatedBy = "them",
            });
            SecretVault vault = new() { Id = Guid.NewGuid(), TenantId = tenantId, EncryptedDataKey = [1, 2, 3], Nonce = new byte[12] };
            ctx.SecretVaults.Add(vault);
            ctx.SaveChanges();

            ctx.VaultSecrets.Add(new VaultSecret
            {
                Id = Guid.NewGuid(), VaultId = vault.Id, Name = "journal-db", EncryptedValue = [4, 5, 6], Nonce = new byte[12],
                SyncToKubernetes = true, KubernetesClusterId = clusterId, KubernetesSecretName = "journal-db", KubernetesNamespace = "journal",
            });
            ctx.SaveChanges();
        }

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        IElement settings = cut.WaitForElement("[data-test=unregister-cluster-settings]");
        settings.TextContent.Should().Contain("1 of another tenant").And.NotContain("Their patch night");
        cut.Find("[data-test=unregister-vault-secrets]").TextContent.Should().Contain("1 vault secret stops syncing to Kubernetes");
    }

    /// <summary>
    /// Another tenant's RUM site is not removed, so it is not counted with what is: the dialog
    /// says how many of theirs go and how many of their RUM sites stay, unlinked. And another
    /// tenant's vault secret that synced to the cluster stops syncing too, which the vault note
    /// counts — even when none of this tenant's do.
    /// </summary>
    [Fact]
    public void ClusterUnregisterConfirm_WithAnotherTenantsRumSiteAndVaultSecret_CountsWhatHappensToThem()
    {
        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            Guid theirTenant = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = theirTenant, Name = "Annan", Slug = $"annan-{theirTenant:N}" });
            ctx.MaintenanceWindows.Add(new MaintenanceWindow
            {
                Id = Guid.NewGuid(), TenantId = theirTenant, ClusterId = clusterId, Title = "Their patch night",
                StartsAt = DateTime.UtcNow, EndsAt = DateTime.UtcNow.AddHours(2), CreatedBy = "them",
            });
            ctx.RumSites.Add(new RumSite { Id = Guid.NewGuid(), TenantId = theirTenant, ClusterId = clusterId, Name = "Their shop", PublicKey = Guid.NewGuid().ToString("N") });
            SecretVault vault = new() { Id = Guid.NewGuid(), TenantId = theirTenant, EncryptedDataKey = [1, 2, 3], Nonce = new byte[12] };
            ctx.SecretVaults.Add(vault);
            ctx.SaveChanges();

            ctx.VaultSecrets.Add(new VaultSecret
            {
                Id = Guid.NewGuid(), VaultId = vault.Id, Name = "their-db", EncryptedValue = [4, 5, 6], Nonce = new byte[12],
                SyncToKubernetes = true, KubernetesClusterId = clusterId, KubernetesSecretName = "their-db", KubernetesNamespace = "theirs",
            });
            ctx.SaveChanges();
        }

        IRenderedComponent<ClusterUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        IElement settings = cut.WaitForElement("[data-test=unregister-cluster-settings]");
        settings.TextContent.Should().Contain("1 of another tenant removed; 1 of their RUM sites stays, unlinked")
            .And.NotContain("Their shop");
        cut.Find("[data-test=unregister-vault-secrets]").TextContent
            .Should().Contain("1 vault secret of another tenant stops syncing to Kubernetes");
    }

    private sealed class SignedInAs(string name) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "test"))));
    }

    private static EffectivePermissions Holding(AccessLevel clusters, AccessLevel deployments) =>
        EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Clusters] = clusters,
            [TenantFeature.Deployments] = deployments,
        });

    /// <summary>Each row of a table in the dialog, as the text of its cells.</summary>
    private static List<string[]> Rows(IRenderedComponent<ClusterUnregisterConfirm> cut, string table) =>
        cut.FindAll($"[data-test={table}] tbody tr")
            .Select(tr => tr.QuerySelectorAll("td").Select(td => string.Join(" ", td.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).ToArray())
            .ToList();

    /// <summary>Fires a button's handler although the page drew it disabled.</summary>
    private static async Task ClickAnywayAsync(IRenderedComponent<ClusterUnregisterConfirm> cut, string selector)
    {
        IElement button = cut.WaitForElement(selector);
        button.HasAttribute("disabled").Should().BeTrue("the page does not offer it");
        button.RemoveAttribute("disabled");

        await cut.InvokeAsync(() => button.Click());
    }

    private void StillThere(Guid deploymentId)
    {
        using ApplicationDbContext check = testDb.CreateContext();
        check.KubernetesClusters.Any(c => c.Id == clusterId).Should().BeTrue();
        check.AppDeployments.Any(d => d.Id == deploymentId).Should().BeTrue();
    }

    private IRenderedComponent<ClusterUnregisterConfirm> RenderConfirm(EffectivePermissions permissions, Action onUnregistered) =>
        Render<ClusterUnregisterConfirm>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.ClusterId, clusterId)
            .Add(c => c.ClusterName, "prod-a")
            .Add(c => c.OnUnregistered, onUnregistered)
            .Add(c => c.OnCancel, () => { })
            .AddCascadingValue(permissions));

    /// <summary>Redis "sessions" on the cluster being unregistered, bound to the given deployment.</summary>
    private void SeedRedisBinding(Guid deploymentId)
    {
        using ApplicationDbContext ctx = testDb.CreateContext();
        RedisCluster redis = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId, Name = "sessions",
            Namespace = "redis", RedisVersion = "7.2", StorageSize = "1Gi",
        };
        ctx.RedisClusters.Add(redis);
        ctx.SaveChanges();
        ctx.CacheBindings.Add(new CacheBinding
        {
            Id = Guid.NewGuid(), TenantId = tenantId, RedisClusterId = redis.Id, AppDeploymentId = deploymentId, KubernetesSecretName = "journal-redis",
        });
        ctx.SaveChanges();
    }

    private Guid SeedDeployment(string name, Guid? onCluster = null)
    {
        using ApplicationDbContext ctx = testDb.CreateContext();
        Guid id = Guid.NewGuid();
        ctx.AppDeployments.Add(new AppDeployment
        {
            Id = id, AppId = appId, Name = name, EnvironmentId = envId, ClusterId = onCluster ?? clusterId, Namespace = "journal",
        });
        ctx.SaveChanges();
        return id;
    }
}
