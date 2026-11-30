using AngleSharp.Dom;
using Bunit;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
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

    public ClusterUnregisterConfirmRenderTests()
    {
        testDb = new InterceptingTestDb(new byte[32]);

        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            Guid customerId = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            ctx.Environments.Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
            ctx.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Region Skåne" });
            ctx.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "journal" });
            ctx.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = envId, Name = "prod-a", ApiServerUrl = "https://a.example.invalid",
            });
            ctx.SaveChanges();
        }

        Services.AddSingleton(new TenantService(
            testDb.Factory, testDb.CreateVaultService(), new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory)));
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

        // Each deployment by app, environment and name.
        cut.Markup.Should().Contain("journal-prod");
        cut.Markup.Should().Contain("journal");
        cut.Markup.Should().Contain("production");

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

    private IRenderedComponent<ClusterUnregisterConfirm> RenderConfirm(EffectivePermissions permissions, Action onUnregistered) =>
        Render<ClusterUnregisterConfirm>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.ClusterId, clusterId)
            .Add(c => c.ClusterName, "prod-a")
            .Add(c => c.OnUnregistered, onUnregistered)
            .Add(c => c.OnCancel, () => { })
            .AddCascadingValue(permissions));

    private void SeedDeployment(string name)
    {
        using ApplicationDbContext ctx = testDb.CreateContext();
        ctx.AppDeployments.Add(new AppDeployment
        {
            Id = Guid.NewGuid(), AppId = appId, Name = name, EnvironmentId = envId, ClusterId = clusterId, Namespace = "journal",
        });
        ctx.SaveChanges();
    }
}
