using System.Security.Claims;
using Bunit;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// An API token acts for whoever minted it, so it can carry no more than they hold. The ticket
/// scopes reach the same writes the support desk guards — notes, tags, merges — and a role that
/// the desk refuses must not be able to mint its way around that.
/// </summary>
public class ApiTokenScopeGrantTests : BunitContext, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly Guid tenantId = Guid.NewGuid();

    public ApiTokenScopeGrantTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = "entit" });
        db.SaveChanges();

        TestDbContextFactory factory = new(connection);
        Services.AddSingleton(new ApiTokenService(factory, NullLogger<ApiTokenService>.Instance));
        Services.AddSingleton(new TenantRoleService(factory));
        Services.AddSingleton(new ToastService());

        // Minting a token first asks the tenant page's permissions for API tokens: Manage, and these
        // tests hand down everything so that question is always answered yes. What they are about is
        // the rule after it - a token carries no more than its minter's role, which the tab reads
        // from the signed-in person's own role, not from what the page hands down - so the role
        // each test seeds still decides whether the token is minted.
        Services.AddCascadingValue(_ => EffectivePermissions.Everything);
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class SignedInAs(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "bob"), new Claim(ClaimTypes.NameIdentifier, userId)], "test"))));
    }

    private void SignedInHolding(AccessLevel tickets)
    {
        Guid role = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = "user-bob", UserName = "bob" });
        db.TenantRoles.Add(new TenantRole
        {
            Id = role, TenantId = tenantId, Name = "Agent",
            PermissionsJson = TenantRoleService.EncodePermissions(new Dictionary<TenantFeature, AccessLevel> { [TenantFeature.SupportTickets] = tickets }),
        });
        db.TenantMemberships.Add(new TenantMembership { UserId = "user-bob", TenantId = tenantId, RoleId = role });
        db.SaveChanges();
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs("user-bob"));
    }

    [Fact]
    public void The_ticket_scopes_need_what_the_desk_needs_for_the_same_writes()
    {
        // tickets:write can merge, which the desk keeps at Manage.
        ApiScopes.RolesNeededFor(ApiScopes.TicketsRead).Should().Equal((TenantFeature.SupportTickets, AccessLevel.View));
        ApiScopes.RolesNeededFor(ApiScopes.TicketsWrite).Should().Equal((TenantFeature.SupportTickets, AccessLevel.Manage));
        ApiScopes.RolesNeededFor(ApiScopes.ScimProvision).Should().BeEmpty("SCIM provisioning is the installation's, not a tenant role's");
    }

    /// <summary>
    /// Every scope a tenant token can carry reaches something a role guards, and needs that role.
    /// A scope with no rule would let any member mint it.
    /// </summary>
    [Theory]
    [InlineData(ApiScopes.FleetRead, TenantFeature.Clusters, AccessLevel.View)]
    [InlineData(ApiScopes.AppsRead, TenantFeature.Apps, AccessLevel.View)]
    [InlineData(ApiScopes.AppsWrite, TenantFeature.Deployments, AccessLevel.Edit)]
    [InlineData(ApiScopes.VmsWrite, TenantFeature.VirtualMachines, AccessLevel.Edit)]
    [InlineData(ApiScopes.OpsRead, TenantFeature.Monitoring, AccessLevel.View)]
    [InlineData(ApiScopes.LogsRead, TenantFeature.Monitoring, AccessLevel.View)]
    [InlineData(ApiScopes.OpsWrite, TenantFeature.Monitoring, AccessLevel.Edit)]
    [InlineData(ApiScopes.ConfigRead, TenantFeature.Cost, AccessLevel.View)]
    [InlineData(ApiScopes.ConfigWrite, TenantFeature.Cost, AccessLevel.Manage)]
    public void Each_platform_scope_needs_the_role_that_reaches_the_same_things(string scope, TenantFeature feature, AccessLevel level)
    {
        ApiScopes.RolesNeededFor(scope).Should().Contain((feature, level));
    }

    [Fact]
    public void Every_scope_but_scim_has_a_rule()
    {
        ApiScopes.All.Where(s => s != ApiScopes.ScimProvision).Should().OnlyContain(s => ApiScopes.RolesNeededFor(s).Count > 0);
    }

    /// <summary>fleet:read also lists virtual machines, which the page keeps behind their own permission.</summary>
    [Fact]
    public void Reading_the_fleet_needs_the_virtual_machines_too()
    {
        ApiScopes.RolesNeededFor(ApiScopes.FleetRead).Should().BeEquivalentTo(
            [(TenantFeature.Clusters, AccessLevel.View), (TenantFeature.VirtualMachines, AccessLevel.View)]);
    }

    [Fact]
    public void A_scope_the_role_does_not_hold_is_named_as_not_grantable()
    {
        EffectivePermissions agent = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.SupportTickets] = AccessLevel.Edit,
        });

        // fleet:read reaches the clusters, which an agent's role does not.
        ApiScopes.NotGrantableBy(agent, [ApiScopes.TicketsRead, ApiScopes.TicketsWrite, ApiScopes.FleetRead])
            .Should().Equal(ApiScopes.TicketsWrite, ApiScopes.FleetRead);
        ApiScopes.NotGrantableBy(EffectivePermissions.Everything, ApiScopes.All).Should().BeEmpty();
    }

    private async Task MintAsync(string scope)
    {
        IRenderedComponent<ApiTokensTab> tab = Render<ApiTokensTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.FindAll("button").Should().Contain(b => b.TextContent.Contains("New token")));

        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Contains("New token")).Click());
        tab.Find("input[placeholder='e.g. CI pipeline']").Change("CI");
        await tab.InvokeAsync(() => tab.Find($"#scope-{scope.Replace(":", "\\:")}").Change(true));
        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Contains("Create token")).Click());
    }

    [Fact]
    public async Task A_role_that_may_only_work_tickets_cannot_mint_a_token_that_merges_them()
    {
        SignedInHolding(AccessLevel.Edit);

        await MintAsync(ApiScopes.TicketsWrite);

        db.ApiTokens.AsNoTracking().Where(t => t.TenantId == tenantId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_role_that_runs_tickets_mints_one()
    {
        SignedInHolding(AccessLevel.Manage);

        await MintAsync(ApiScopes.TicketsWrite);

        db.ApiTokens.AsNoTracking().Where(t => t.TenantId == tenantId).Should().ContainSingle();
    }
}
