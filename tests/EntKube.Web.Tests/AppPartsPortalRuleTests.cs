using System.Text.RegularExpressions;
using EntKube.Web.Components.Pages.Portal;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The customer portal reaches some of the application page's parts — the connectivity tab with
/// its two mTLS panels, an app's TCP/UDP ports, and the realm a customer manages. Until now any
/// portal role could change them there, a Viewer included: the connectivity tab hid only its
/// Apply button, and the realm page was never told the person's role at all.
///
/// <para>These tests hold the portal role rule itself, and the wiring that carries the role from
/// the portal down to every part that writes: a part that is not told the role falls back to
/// Viewer, which writes nothing.</para>
/// </summary>
public class AppPartsPortalRuleTests
{
    // ───────────────────────────── The rule ─────────────────────────────

    [Theory]
    [InlineData(CustomerAccessRole.Viewer, CustomerAccessRole.Operator, true)]
    [InlineData(CustomerAccessRole.Viewer, CustomerAccessRole.Admin, true)]
    [InlineData(CustomerAccessRole.Operator, CustomerAccessRole.Admin, true)]
    [InlineData(CustomerAccessRole.Operator, CustomerAccessRole.Operator, false)]
    [InlineData(CustomerAccessRole.Admin, CustomerAccessRole.Operator, false)]
    [InlineData(CustomerAccessRole.Admin, CustomerAccessRole.Admin, false)]
    public void A_portal_role_does_what_its_level_allows_and_no_more(CustomerAccessRole held, CustomerAccessRole needs, bool refused)
    {
        PortalRoleGuard.Refuses(held, needs).Should().Be(refused);
    }

    [Fact]
    public void A_refused_customer_is_told_which_role_it_needs()
    {
        ToastService toasts = new();

        PortalRoleGuard.Refuses(CustomerAccessRole.Viewer, CustomerAccessRole.Admin, toasts).Should().BeTrue();

        toasts.Toasts.Should().ContainSingle().Which.Message.Should().Contain("Admin");
    }

    [Fact]
    public void An_allowed_customer_is_told_nothing()
    {
        ToastService toasts = new();

        PortalRoleGuard.Refuses(CustomerAccessRole.Admin, CustomerAccessRole.Admin, toasts).Should().BeFalse();

        toasts.Toasts.Should().BeEmpty();
    }

    // ───────────────────────────── A part not told the role writes nothing ─────────────────────────────

    [Fact]
    public void A_part_that_was_not_told_the_portal_role_counts_as_a_viewer()
    {
        new ConnectivityTab { TenantId = Guid.NewGuid() }.AccessRole.Should().Be(CustomerAccessRole.Viewer);
        new MeshMtlsPanel().AccessRole.Should().Be(CustomerAccessRole.Viewer);
        new OutboundMtlsPanel().AccessRole.Should().Be(CustomerAccessRole.Viewer);
        new AppL4RoutesPanel { App = new App { Name = "x" }, TenantId = Guid.NewGuid() }.AccessRole.Should().Be(CustomerAccessRole.Viewer);
        new PortalIdentityDetail { Realm = new KeycloakRealm { RealmName = "r", DisplayName = "R" } }.AccessRole.Should().Be(CustomerAccessRole.Viewer);
    }

    // ───────────────────────────── The role reaches every part ─────────────────────────────

    /// <summary>The attributes of the one place <paramref name="file"/> renders <paramref name="component"/>.</summary>
    private static string Tag(string file, string component)
    {
        string source = WriteGuardSource.Read(file);
        MatchCollection tags = Regex.Matches(source, $@"<{component}\b[^>]*>", RegexOptions.Singleline);

        tags.Should().ContainSingle($"{file} renders {component} once");
        return tags[0].Value;
    }

    [Fact]
    public void The_app_page_tells_the_connectivity_tab_whether_it_is_the_portal_and_which_role()
    {
        string tag = Tag("Tenants/AppEnvironmentDetail.razor", "ConnectivityTab");

        tag.Should().Contain("IsPortalView=\"IsPortalView\"").And.Contain("AccessRole=\"AccessRole\"");
    }

    [Theory]
    [InlineData("MeshMtlsPanel")]
    [InlineData("OutboundMtlsPanel")]
    public void The_connectivity_tab_passes_both_on_to_its_mtls_panels(string panel)
    {
        string tag = Tag("Tenants/ConnectivityTab.razor", panel);

        tag.Should().Contain("IsPortalView=\"IsPortalView\"").And.Contain("AccessRole=\"AccessRole\"");
    }

    [Fact]
    public void The_app_page_tells_the_ports_panel_which_role()
    {
        string tag = Tag("Tenants/AppEnvironmentDetail.razor", "AppL4RoutesPanel");

        tag.Should().Contain("IsPortalView=\"IsPortalView\"").And.Contain("AccessRole=\"AccessRole\"");
    }

    [Fact]
    public void The_portal_tells_the_realm_page_the_customers_role()
    {
        string tag = Tag("Portal/CustomerPortal.razor", "PortalIdentityDetail");

        tag.Should().Contain("AccessRole=\"currentAccessRole\"");
    }
}
