using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// What a customer's portal role lets them do on the app page. A Viewer looks; an Operator also
/// runs what is there; an Admin also changes it. Before this, the portal's deployments tab let
/// every role — a Viewer included — create, delete, apply and edit, because nothing asked.
/// </summary>
public class AppPagePortalRoleTests
{
    [Theory]
    [InlineData(CustomerAccessRole.Viewer, CustomerAccessRole.Operator)]
    [InlineData(CustomerAccessRole.Viewer, CustomerAccessRole.Admin)]
    [InlineData(CustomerAccessRole.Operator, CustomerAccessRole.Admin)]
    public void A_role_below_what_the_change_needs_is_refused(CustomerAccessRole held, CustomerAccessRole needs)
    {
        PortalRoleRules.Refuses(held, needs).Should().BeTrue();
    }

    [Theory]
    [InlineData(CustomerAccessRole.Operator, CustomerAccessRole.Operator)]
    [InlineData(CustomerAccessRole.Admin, CustomerAccessRole.Operator)]
    [InlineData(CustomerAccessRole.Admin, CustomerAccessRole.Admin)]
    [InlineData(CustomerAccessRole.Viewer, CustomerAccessRole.Viewer)]
    public void A_role_at_or_above_what_the_change_needs_is_let_through(CustomerAccessRole held, CustomerAccessRole needs)
    {
        PortalRoleRules.Refuses(held, needs).Should().BeFalse();
    }

    [Fact]
    public void A_refused_customer_is_told_which_role_it_needs()
    {
        ToastService toasts = new();

        PortalRoleRules.Refuses(CustomerAccessRole.Viewer, CustomerAccessRole.Operator, toasts);

        toasts.Toasts.Should().ContainSingle()
            .Which.Message.Should().Be(PortalRoleRules.RefusalFor(CustomerAccessRole.Operator))
            .And.Contain("Operator");
    }

    [Fact]
    public void A_customer_who_is_let_through_is_told_nothing()
    {
        ToastService toasts = new();

        PortalRoleRules.Refuses(CustomerAccessRole.Admin, CustomerAccessRole.Operator, toasts);

        toasts.Toasts.Should().BeEmpty();
    }
}

/// <summary>
/// Linking a realm to an app on the app page asks Keycloak: Edit when the realm is free, and the
/// top level when it is taken from another app — whose portal users then lose it.
/// </summary>
public class AppPageRealmLinkTests
{
    private static readonly Guid ThisApp = Guid.NewGuid();

    [Fact]
    public void A_realm_linked_to_nothing_is_not_taken_from_anyone() =>
        EntKube.Web.Components.Pages.Tenants.AppEnvironmentDetail.TakesRealmFromAnotherApp(null, ThisApp).Should().BeFalse();

    [Fact]
    public void A_realm_already_linked_to_this_app_is_not_taken_from_anyone() =>
        EntKube.Web.Components.Pages.Tenants.AppEnvironmentDetail.TakesRealmFromAnotherApp(ThisApp, ThisApp).Should().BeFalse();

    [Fact]
    public void A_realm_linked_to_another_app_is_taken_from_it() =>
        EntKube.Web.Components.Pages.Tenants.AppEnvironmentDetail.TakesRealmFromAnotherApp(Guid.NewGuid(), ThisApp).Should().BeTrue();
}
