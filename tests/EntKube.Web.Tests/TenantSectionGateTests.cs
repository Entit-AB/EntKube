using System.Security.Claims;
using Bunit;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace EntKube.Web.Tests;

/// <summary>
/// The tenant page, rendered for roles that hold only part of the platform: what its tree offers,
/// and what it refuses when a section, an app or a cluster is opened by its address.
///
/// <para>Only refusals are rendered here — the sections themselves are the existing components,
/// each with tests of its own. What is new is the page deciding whether to show one at all.</para>
/// </summary>
public class TenantSectionGateTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly string slug;

    public TenantSectionGateTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        slug = $"entit-{tenantId:N}";

        Guid envId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = slug });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId, Name = "primary", ApiServerUrl = "https://c:6443",
        });
        db.SaveChanges();

        Services.AddSingleton(new TenantService(
            testDb.Factory, testDb.CreateVaultService(), new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory)));
        Services.AddSingleton(new UserAccessService(testDb.Factory));
        Services.AddSingleton(new TenantRoleService(testDb.Factory));
        Services.AddSingleton(new ToastService());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class SignedInAs(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "anna"), new Claim(ClaimTypes.NameIdentifier, userId)], "test"))));
    }

    private void SignedInHolding(params (TenantFeature Feature, AccessLevel Level)[] grants)
    {
        string userId = $"user-{Guid.NewGuid():N}";
        Guid role = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = userId, UserName = "anna" });
        db.TenantRoles.Add(new TenantRole
        {
            Id = role, TenantId = tenantId, Name = "Operator",
            PermissionsJson = TenantRoleService.EncodePermissions(grants.ToDictionary(g => g.Feature, g => g.Level)),
        });
        db.TenantMemberships.Add(new TenantMembership { UserId = userId, TenantId = tenantId, RoleId = role });
        db.SaveChanges();
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs(userId));
    }

    private IRenderedComponent<TenantExplorer> Open(string query = "")
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/tenants/{slug}{query}");
        IRenderedComponent<TenantExplorer> page = Render<TenantExplorer>(p => p.Add(c => c.Slug, slug));
        page.WaitForAssertion(() => page.Markup.Should().Contain("production"));
        return page;
    }

    [Fact]
    public void The_tree_offers_only_the_sections_the_role_opens()
    {
        SignedInHolding((TenantFeature.Groups, AccessLevel.View), (TenantFeature.Monitoring, AccessLevel.View));

        IRenderedComponent<TenantExplorer> page = Open();

        page.FindAll("[data-section=groups]").Should().NotBeEmpty();
        page.FindAll("[data-section=vault]").Should().BeEmpty("the role has nothing on secrets");
        page.FindAll("[data-section=api-tokens]").Should().BeEmpty();

        // A heading whose every section is closed to the role is not shown at all.
        List<string> headings = [.. page.FindAll("button.node.group").Select(b => b.TextContent)];
        headings.Should().Contain(h => h.Contains("Monitoring"));
        headings.Should().NotContain(h => h.Contains("Disaster recovery"));
    }

    [Fact]
    public void A_section_opened_by_its_address_without_the_permission_is_refused()
    {
        SignedInHolding((TenantFeature.Databases, AccessLevel.View));

        IRenderedComponent<TenantExplorer> page = Open("?section=vault");

        page.WaitForAssertion(() => page.Find("[data-test=tenant-refused]").TextContent.Should().Contain("Secrets & certificates: View"));
    }

    [Fact]
    public void A_cluster_opened_by_its_address_without_the_permission_is_refused()
    {
        SignedInHolding((TenantFeature.Databases, AccessLevel.View));

        IRenderedComponent<TenantExplorer> page = Open($"?cluster={clusterId}");

        page.WaitForAssertion(() => page.Find("[data-test=tenant-refused]").TextContent.Should().Contain("Clusters: View"));
    }

    [Fact]
    public void Adding_an_environment_is_offered_only_at_Manage()
    {
        SignedInHolding((TenantFeature.Environments, AccessLevel.Edit));

        IRenderedComponent<TenantExplorer> page = Open();

        page.FindAll("button[aria-label='Add environment']").Should().BeEmpty();
    }

    [Fact]
    public void Whoever_runs_environments_is_offered_a_new_one()
    {
        SignedInHolding((TenantFeature.Environments, AccessLevel.Manage));

        IRenderedComponent<TenantExplorer> page = Open();

        page.FindAll("button[aria-label='Add environment']").Should().ContainSingle();
    }

    [Fact]
    public void Clusters_are_not_listed_to_a_role_that_cannot_open_them()
    {
        SignedInHolding((TenantFeature.Monitoring, AccessLevel.View));

        IRenderedComponent<TenantExplorer> page = Open();

        page.FindAll(".tree-section-label").Select(l => l.TextContent).Should().NotContain(["Clusters", "Platform", "Manage"],
            "a heading with nothing this role may open under it is not shown");
        page.FindAll("button[aria-label='New cluster']").Should().BeEmpty();
    }

    [Fact]
    public void A_new_cluster_is_offered_only_at_Manage()
    {
        SignedInHolding((TenantFeature.Clusters, AccessLevel.Edit));

        IRenderedComponent<TenantExplorer> page = Open();

        page.FindAll(".tree-section-label").Select(l => l.TextContent).Should().Contain("Clusters");
        page.FindAll("button[aria-label='New cluster']").Should().BeEmpty("creating a cluster is Clusters: Manage");
    }
}
