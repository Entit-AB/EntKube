using EntKube.Web.Data;
using EntKube.Web.Services;

namespace EntKube.Web.Components.Pages.Shared;

/// <summary>
/// The check a write makes when it is reached from the customer portal.
///
/// <para>People in the portal are a customer's people, not members of the tenant: the page
/// hands them no tenant permissions, only the role their customer access gives them. A Viewer
/// looks; an Operator also does the day-to-day work (sync, restart, reset a user's password); an
/// Admin also changes how things are set up — network and mTLS rules, a realm's users and
/// clients, credentials. A component the portal shares with the tenant page asks here when it
/// is in portal mode, and asks <see cref="PermissionGuard"/> otherwise.</para>
///
/// <para>Like the permission guard it is asked in the handler, not only where a button is drawn:
/// a Blazor event reaches the server whatever the page showed.</para>
/// </summary>
public static class PortalRoleGuard
{
    /// <summary>
    /// Whether the write is refused to somebody holding <paramref name="held"/>. When it is, and a
    /// toast service was given, they are told which role it needs.
    /// </summary>
    public static bool Refuses(CustomerAccessRole held, CustomerAccessRole needs, ToastService? toasts = null)
    {
        if (held >= needs)
        {
            return false;
        }

        toasts?.Error(RefusalFor(needs));
        return true;
    }

    /// <summary>What a refused person is told: the portal role the action needs.</summary>
    public static string RefusalFor(CustomerAccessRole needs) =>
        $"Your role for this customer does not allow that. It needs {needs}.";
}
