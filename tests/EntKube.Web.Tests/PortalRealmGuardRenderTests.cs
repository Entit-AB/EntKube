using System.Reflection;
using Bunit;
using EntKube.Web.Components.Pages.Portal;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EntKube.Web.Tests;

/// <summary>
/// The realm a customer manages in the portal. It was never told the customer's role, so a
/// Viewer could create and delete accounts, clients and identity providers, and read a client's
/// secret. Now every change asks the role: the realm is an Admin's to change, and resetting a
/// user's password is the day-to-day help an Operator gives.
///
/// <para>No Keycloak answers here, so a write that is let through fails at Keycloak instead —
/// what tells a refusal apart is the message: a refused customer is told the role it needs.</para>
/// </summary>
public class PortalRealmGuardRenderTests : BunitContext, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ToastService toasts = new();

    public PortalRealmGuardRenderTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        using (ApplicationDbContext db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options))
        {
            db.Database.EnsureCreated();
        }

        TestDbContextFactory factory = new(connection);
        VaultService vault = new(factory, new VaultEncryptionService(Convert.FromBase64String(TestServices.TestRootKeyBase64)),
            TestServices.NoClusterAccess);

        Services.AddSingleton(TestServices.BuildKeycloak(factory, vault));
        Services.AddSingleton(toasts);
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private IRenderedComponent<PortalIdentityDetail> RenderRealm(CustomerAccessRole role) =>
        Render<PortalIdentityDetail>(p => p
            .Add(c => c.Realm, new KeycloakRealm { Id = Guid.NewGuid(), RealmName = "acme", DisplayName = "Acme" })
            .Add(c => c.TenantId, Guid.NewGuid())
            .Add(c => c.AccessRole, role));

    private static Task Handle(IRenderedComponent<PortalIdentityDetail> realm, string handler, params object[] args) =>
        realm.InvokeAsync(() => (Task)typeof(PortalIdentityDetail)
            .GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(realm.Instance, args)!);

    private IEnumerable<string> Told => toasts.Toasts.Select(t => t.Message);

    [Fact]
    public async Task A_viewer_cannot_create_a_group_in_the_realm()
    {
        IRenderedComponent<PortalIdentityDetail> realm = RenderRealm(CustomerAccessRole.Viewer);

        await Handle(realm, "AddGroup");

        Told.Should().Contain(PortalRoleGuard.RefusalFor(CustomerAccessRole.Admin));
    }

    [Fact]
    public async Task An_operator_cannot_delete_an_account()
    {
        IRenderedComponent<PortalIdentityDetail> realm = RenderRealm(CustomerAccessRole.Operator);

        await Handle(realm, "DeleteUser", "user-1");

        Told.Should().Contain(PortalRoleGuard.RefusalFor(CustomerAccessRole.Admin));
    }

    [Fact]
    public async Task A_viewer_cannot_reset_a_password()
    {
        IRenderedComponent<PortalIdentityDetail> realm = RenderRealm(CustomerAccessRole.Viewer);

        await Handle(realm, "ResetPortalUserPassword", "user-1");

        Told.Should().Contain(PortalRoleGuard.RefusalFor(CustomerAccessRole.Operator));
    }

    [Fact]
    public async Task An_operator_resets_a_password()
    {
        IRenderedComponent<PortalIdentityDetail> realm = RenderRealm(CustomerAccessRole.Operator);

        await Handle(realm, "ResetPortalUserPassword", "user-1");

        Told.Should().NotContain(m => m.Contains("does not allow that"), "an Operator is let through to Keycloak");
    }

    [Fact]
    public async Task An_operator_cannot_mint_a_new_client_secret()
    {
        IRenderedComponent<PortalIdentityDetail> realm = RenderRealm(CustomerAccessRole.Operator);
        typeof(PortalIdentityDetail).GetField("pSelectedClientUuid", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(realm.Instance, "client-1");

        await Handle(realm, "RegeneratePortalSecret");

        Told.Should().Contain(PortalRoleGuard.RefusalFor(CustomerAccessRole.Admin));
    }

    /// <summary>
    /// Opening a client's Credentials tab loads its secret into the page. For somebody who may
    /// not hold it, Keycloak must never be asked: refusing after the secret has been loaded
    /// would leave it in the page's state. With no Keycloak here, being asked shows as the
    /// failure it hands back.
    /// </summary>
    [Fact]
    public async Task An_operator_never_has_a_client_secret_fetched_into_the_page()
    {
        IRenderedComponent<PortalIdentityDetail> realm = RenderRealm(CustomerAccessRole.Operator);
        typeof(PortalIdentityDetail).GetField("pSelectedClientUuid", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(realm.Instance, "client-1");

        await Handle(realm, "SwitchPortalClientTab", "secret");

        Told.Should().Contain(PortalRoleGuard.RefusalFor(CustomerAccessRole.Admin));
        typeof(PortalIdentityDetail).GetField("pClientEditError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(realm.Instance).Should().BeNull("Keycloak was never asked for the secret");
        typeof(PortalIdentityDetail).GetField("pClientSecret", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(realm.Instance).Should().BeNull();
    }
}
