using EntKube.Web.Data;
using EntKube.Web.Services;

namespace EntKube.Web.Components.Pages.Shared;

/// <summary>
/// The check a write makes when it is shown in the customer portal rather than on the tenant page.
///
/// <para>Portal users are a customer's people, not members of the tenant, so there are no tenant
/// permissions to ask. Their portal role decides instead, in three steps: a Viewer looks and
/// changes nothing; an Operator also runs what is already there — syncs, applies, restarts,
/// retries, runs a job or deletes a pod that comes straight back; an Admin also changes what is
/// there — creates and deletes, edits settings, values and manifests, and scales.</para>
///
/// <para>A component shown in both places asks one or the other, in the same condition:
/// <c>IsPortalView ? PortalRoleRules.Refuses(AccessRole, CustomerAccessRole.Operator, Toasts)
/// : PermissionGuard.Refuses(Permissions, TenantFeature.Deployments, AccessLevel.Edit, Toasts)</c>.
/// Like <see cref="PermissionGuard"/>, it is asked in the handler, because a Blazor event reaches
/// the server whatever the page drew.</para>
/// </summary>
public static class PortalRoleRules
{
    /// <summary>
    /// Whether a customer holding <paramref name="held"/> is refused something that needs
    /// <paramref name="needs"/>. When they are, and a toast service was given, they are told which
    /// role it needed.
    /// </summary>
    public static bool Refuses(CustomerAccessRole held, CustomerAccessRole needs, ToastService? toasts = null)
    {
        // The roles are ordered Viewer, Operator, Admin: holding a higher one includes the lower.

        if (held >= needs)
        {
            return false;
        }

        toasts?.Error(RefusalFor(needs));
        return true;
    }

    /// <summary>What a refused customer is told: the portal role the change needs.</summary>
    public static string RefusalFor(CustomerAccessRole needs) =>
        $"Your role in this portal does not allow that. It needs the {needs} role.";
}
