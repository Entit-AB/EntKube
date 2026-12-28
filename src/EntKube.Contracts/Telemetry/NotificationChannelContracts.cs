namespace EntKube.Contracts.Telemetry;

// The Notification Channels page, for a caller that has no page.
//
// A channel is somewhere alerts leave the platform for: a Slack or Teams channel, an e-mail
// address, or a webhook of the tenant's own. Its configuration is the secret — a Slack or Teams
// address carries its token in the path, and a webhook has a bearer token and a signing secret —
// so a channel is answered by what it is and how it sends, never by where. A secret is given when
// the channel is added and never read back. Changes answer with IncidentChange, in the same words
// as the incident and alert-rule routes.

/// <summary>
/// One of the tenant's own notification channels, as the page shows it. Never its address, its
/// token or its signing secret, nor who an e-mail channel writes to.
/// </summary>
/// <param name="Type">Slack, Teams, Email or Webhook.</param>
/// <param name="Transport">
/// How it sends: SlackWebhook, TeamsWebhook (an incoming webhook), TeamsGraph (posted through the
/// tenant's Microsoft Graph registration), Email or Webhook.
/// </param>
/// <param name="SeverityFilter">All, WarningAndAbove or CriticalOnly.</param>
/// <param name="FiringFilter">All, FiringOnly or ResolvedOnly.</param>
/// <param name="AcknowledgeFilter">All, UnacknowledgedOnly or AcknowledgedOnly.</param>
/// <param name="HasBearerToken">A webhook sends a bearer token. The token itself is never answered.</param>
/// <param name="HasSigningSecret">A webhook signs each body. The secret itself is never answered.</param>
/// <param name="RecentDeliveries">The latest five, newest first, as the page's card shows them.</param>
public sealed record NotificationChannelView(
    Guid Id,
    string Name,
    string Type,
    string Transport,
    bool IsEnabled,
    string SeverityFilter,
    string FiringFilter,
    string AcknowledgeFilter,
    bool HasBearerToken,
    bool HasSigningSecret,
    DateTime CreatedAt,
    IReadOnlyList<ChannelDeliveryView> RecentDeliveries);

/// <summary>One time an incident was sent to the channel.</summary>
/// <param name="Error">What went wrong, with anything from the channel's configuration taken out of it.</param>
public sealed record ChannelDeliveryView(
    Guid Id, Guid IncidentId, bool IsFiring, bool Success, string? Error, DateTime SentAt);

/// <summary>A channel as asked for, as the page's form sends it.</summary>
/// <param name="Type">Slack, Teams, Email or Webhook.</param>
/// <param name="WebhookUrl">Where a Slack, Teams-webhook or Webhook channel sends.</param>
/// <param name="Email">Who an Email channel writes to.</param>
/// <param name="TeamId">With <paramref name="TeamsChannelId"/>, a Teams channel posted through Microsoft Graph.</param>
/// <param name="BearerToken">A Webhook channel's token, sent as <c>Authorization: Bearer</c>.</param>
/// <param name="SigningSecret">A Webhook channel's HMAC-SHA256 secret, signing each body.</param>
/// <param name="SeverityFilter">All when not given.</param>
/// <param name="FiringFilter">All when not given.</param>
/// <param name="AcknowledgeFilter">All when not given.</param>
/// <param name="IsEnabled">True when not given.</param>
public sealed record NewNotificationChannel(
    string? Name,
    string? Type,
    string? WebhookUrl,
    string? Email,
    string? TeamId,
    string? TeamsChannelId,
    string? BearerToken,
    string? SigningSecret,
    string? SeverityFilter,
    string? FiringFilter,
    string? AcknowledgeFilter,
    bool? IsEnabled);

/// <summary>
/// What went with a deleted channel: the routing rules that sent to it, by name. What they caught
/// goes to the next rule that matches, or to every switched-on channel.
/// </summary>
public sealed record ChannelDeletedView(IReadOnlyList<string> RoutingRulesDeleted);

/// <summary>What came of a test message: whether the channel took it, and when it did not, why.</summary>
public sealed record ChannelTestView(bool Delivered, string? Problem);

/// <summary>The tenant's own notification channels, for a caller that has no page.</summary>
public interface INotificationChannelOperations
{
    /// <summary>The tenant's own channels by name — never one a customer keeps in the portal.</summary>
    Task<IReadOnlyList<NotificationChannelView>> ListAsync(Guid tenantId, CancellationToken ct = default);

    Task<NotificationChannelView?> GetAsync(Guid tenantId, Guid channelId, CancellationToken ct = default);

    Task<IncidentChange<NotificationChannelView>> CreateAsync(
        Guid tenantId, NewNotificationChannel channel, CancellationToken ct = default);

    /// <summary>Switches a channel on or off. Off, the routing rules that send to it are passed over.</summary>
    Task<IncidentChange> SetEnabledAsync(Guid tenantId, Guid channelId, bool enabled, CancellationToken ct = default);

    /// <summary>Deletes a channel and the routing rules that send to it.</summary>
    Task<IncidentChange<ChannelDeletedView>> DeleteAsync(Guid tenantId, Guid channelId, CancellationToken ct = default);

    /// <summary>Sends a test message through a channel, switched on or not, and says what came of it.</summary>
    Task<IncidentChange<ChannelTestView>> TestAsync(Guid tenantId, Guid channelId, CancellationToken ct = default);
}
