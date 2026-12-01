using EntKube.Web.Data;

namespace EntKube.Web.Services;

/// <summary>
/// The rule for which alerts go to the person on call as well as to the notification channels.
///
/// <para>Channels are a tenant's standing configuration and can be empty, disabled, or pointed
/// away by a routing rule. The on-call roster is a different promise: somebody is awake for
/// this. A critical alert is what that promise is for, so it is sent to them whatever the
/// channels are set to. Anything less than critical stays with the channels — a roster that
/// is paged for warnings is a roster that learns to ignore its pages.</para>
/// </summary>
public static class OnCallPaging
{
    public static bool Pages(AlertIncident incident)
    {
        return string.Equals(incident.Severity, "critical", StringComparison.OrdinalIgnoreCase);
    }
}
