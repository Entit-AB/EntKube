namespace EntKube.Web.Data;

public class AlertRoutingRule
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Name { get; set; }
    public int Priority { get; set; }
    public Guid? ChannelId { get; set; }
    public string? MatchAlertName { get; set; }
    public string? MatchNamespace { get; set; }
    public string? MatchSeverity { get; set; }
    public string? MatchLabelKey { get; set; }
    public string? MatchLabelValue { get; set; }
    public bool IsEnabled { get; set; } = true;

    // When true, matching alerts are silently dropped — no incident is created.
    // ChannelId is not required for suppression rules.
    public bool SuppressIncident { get; set; }

    // Optional: restrict this rule to a specific cluster (null = match all clusters).
    public Guid? MatchClusterId { get; set; }

    /// <summary>
    /// Whether this rule can deliver an alert: its channel is one of
    /// <paramref name="deliverable"/>, the channels this alert may go to (the tenant's own
    /// enabled ones). ⚠️ The rule's <see cref="Channel"/> is never used in its place — a channel
    /// that is off, or that one of the tenant's customers owns, is not deliverable, and a rule
    /// naming one is passed over rather than obeyed.
    /// </summary>
    public bool CanDeliverThrough(IReadOnlyDictionary<Guid, NotificationChannel> deliverable) =>
        ChannelId is Guid channelId && deliverable.ContainsKey(channelId);

    public Tenant Tenant { get; set; } = null!;
    public NotificationChannel? Channel { get; set; }
    public KubernetesCluster? MatchCluster { get; set; }

    /// <summary>
    /// Whether this rule catches an alert: every condition the tenant filled in must hold, and
    /// a condition left empty holds for any alert. Alert sync, re-notify and the routing page's
    /// "test a match" all ask this one question, so they cannot disagree about it.
    /// </summary>
    /// <param name="labels">
    /// The alert's labels, or null when they could not be read. ⚠️ Unreadable labels meet no
    /// label condition: the check used to be skipped instead, so a rule for team=payments
    /// caught every alert whose labels could not be read — and a suppress rule dropped them.
    /// </param>
    public bool Matches(
        Guid? clusterId, string alertName, string severity, string? @namespace,
        IReadOnlyDictionary<string, string>? labels)
    {
        // A rule pinned to one cluster ignores alerts from every other.

        if (MatchClusterId.HasValue && MatchClusterId != clusterId)
        {
            return false;
        }

        // The name condition is a substring, so "Pod" catches PodCrashLooping and PodNotReady.

        if (!string.IsNullOrEmpty(MatchAlertName)
            && !alertName.Contains(MatchAlertName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(MatchSeverity)
            && !string.Equals(severity, MatchSeverity, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(MatchNamespace)
            && !string.Equals(@namespace, MatchNamespace, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A label condition needs the label to be there, and, when a value is given, to have
        // that value. Labels that could not be read have neither.

        if (!string.IsNullOrEmpty(MatchLabelKey))
        {
            if (labels is null || !labels.TryGetValue(MatchLabelKey, out string? value))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(MatchLabelValue)
                && !string.Equals(value, MatchLabelValue, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Reads the labels an incident carries, as routing rules need them.
/// </summary>
public static class AlertLabels
{
    /// <summary>
    /// The labels stored on an incident as a JSON object, or null when they are not one.
    /// A value that is not text — a number, say — is read as its text, so one odd label no
    /// longer makes all the others unreadable, which is what reading it as a string did.
    /// </summary>
    public static Dictionary<string, string>? Read(string? labelsJson)
    {
        if (string.IsNullOrWhiteSpace(labelsJson))
        {
            return null;
        }

        try
        {
            using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(labelsJson);

            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return null;
            }

            Dictionary<string, string> labels = [];

            foreach (System.Text.Json.JsonProperty label in document.RootElement.EnumerateObject())
            {
                labels[label.Name] = label.Value.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => label.Value.GetString() ?? "",
                    System.Text.Json.JsonValueKind.Null => "",
                    _ => label.Value.GetRawText(),
                };
            }

            return labels;
        }
        catch (System.Text.Json.JsonException)
        {
            // Not JSON at all: there are no labels to go by.
            return null;
        }
    }
}
