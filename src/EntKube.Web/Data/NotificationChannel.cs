using System.Linq.Expressions;

namespace EntKube.Web.Data;

public enum NotificationChannelType { Slack, Teams, Email, Webhook }
public enum AlertSeverityFilter { All, WarningAndAbove, CriticalOnly }
public enum AlertAcknowledgeFilter { All, UnacknowledgedOnly, AcknowledgedOnly }
public enum AlertFiringFilter { All, FiringOnly, ResolvedOnly }

public class NotificationChannel
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }

    /// <summary>
    /// When set, this channel is owned and managed by a customer (via the portal) and
    /// only receives that customer's notifications (e.g. expiring-secret notices for
    /// their apps). When null, it's a tenant/ops-level channel managed by tenant admins
    /// and used for cluster alerts. Not a foreign key so the column is provider-portable
    /// and avoids multiple-cascade-path constraints.
    /// </summary>
    public Guid? CustomerId { get; set; }

    public required string Name { get; set; }
    public NotificationChannelType Type { get; set; }
    public required string ConfigurationJson { get; set; }
    public bool IsEnabled { get; set; } = true;
    public AlertSeverityFilter SeverityFilter { get; set; } = AlertSeverityFilter.All;
    public AlertAcknowledgeFilter AcknowledgeFilter { get; set; } = AlertAcknowledgeFilter.All;
    public AlertFiringFilter FiringFilter { get; set; } = AlertFiringFilter.All;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Tenant Tenant { get; set; } = null!;
    public List<NotificationDelivery> Deliveries { get; set; } = [];

    /// <summary>
    /// The tenant's own channel called <paramref name="name"/>, whatever its case. Routing
    /// rules and the Incidents page tell channels apart by name, so the tenant keeps one of
    /// each. A customer's portal channel is not counted: it is the customer's, managed in the
    /// portal, and never offered to a rule.
    ///
    /// <para>Asked in the application, not left to the unique index on (TenantId, CustomerId,
    /// Name): that index treats the empty CustomerId of two tenant channels as equal on SQL
    /// Server and as different on Postgres and SQLite, so it refused there and let the
    /// duplicate through here.</para>
    /// </summary>
    public static Expression<Func<NotificationChannel, bool>> TenantChannelNamed(Guid tenantId, string name)
    {
        string lowered = name.ToLowerInvariant();

        return c => c.TenantId == tenantId && c.CustomerId == null && c.Name.ToLower() == lowered;
    }

    /// <summary>What to tell someone who picked a name <see cref="TenantChannelNamed"/> finds.</summary>
    public static string NameTaken(string name) =>
        $"The tenant already has a notification channel called \"{name}\".";

    /// <summary>
    /// What to ask before this channel is deleted. Deleting it deletes the routing rules that
    /// send to it too, and the alerts those rules caught go to the next rule that matches, or to
    /// every channel the tenant has. When rules send here, the question names them and says so.
    /// </summary>
    public string DeletionQuestion(IReadOnlyList<string> rulesSendingHere)
    {
        if (rulesSendingHere.Count == 0)
        {
            return $"Delete the notification channel \"{Name}\"? It will stop receiving alerts. This cannot be undone.";
        }

        string rules = rulesSendingHere.Count == 1 ? "routing rule" : "routing rules";
        string names = string.Join(", ", rulesSendingHere.Select(n => $"\"{n}\""));

        return $"Delete the notification channel \"{Name}\"? The {rulesSendingHere.Count} {rules} that send to it "
            + $"({names}) will be deleted with it, and the alerts they catch will go to the next rule that "
            + "matches, or to every channel. This cannot be undone.";
    }
}
