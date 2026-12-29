using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;

using EntKube.Web.Services.Outbound;
namespace EntKube.Web.Services;

public class NotificationService(
    IHttpClientFactory httpClientFactory,
    IDbContextFactory<TelemetryDbContext> dbFactory,
    IConfiguration configuration,
    ILogger<NotificationService> logger)
{
    /// <summary>
    /// Refuses to dial a destination a tenant user should not be able to reach through us.
    ///
    /// EntKube's management plane can reach every managed cluster, its own loopback and —
    /// on a cloud instance — the link-local metadata service that hands out credentials.
    /// Notification URLs are supplied by tenant users, who are not trusted with that
    /// network position, so every operator-supplied destination is validated before the
    /// request is made. Set Notifications:AllowPrivateWebhookTargets to allow an internal
    /// receiver; it is instance-wide on purpose, because the tenant is not the party who
    /// gets to make that call.
    /// </summary>
    private async Task<ChannelDelivery?> RefusedDestinationAsync(string? url, string channelType, CancellationToken ct)
    {
        bool allowPrivate = configuration.GetValue("Notifications:AllowPrivateWebhookTargets", false);

        OutboundUrlVerdict verdict = await OutboundUrlGuard.ValidateAsync(url, allowPrivate, ct);
        if (verdict.IsAllowed)
        {
            return null;
        }

        logger.LogWarning(
            "Refused to deliver a {ChannelType} notification: {Reason}", channelType, verdict.Reason);

        // The reason names the host at most, never the path: for Slack and Teams the path is
        // the secret, and this text is shown to the operator and stored on the delivery.
        return ChannelDelivery.Failed($"The destination was refused: {verdict.Reason}");
    }

    /// <summary>
    /// Sends one incident to one channel and records the attempt. Answers true only when the
    /// channel actually took the message: a switched-off channel, one whose filters skip this
    /// incident, and a delivery that failed all answer false, so a caller that counts can count
    /// people told rather than channels tried.
    /// </summary>
    public async Task<bool> SendAsync(
        AlertIncident incident,
        NotificationChannel channel,
        bool isFiring,
        CancellationToken ct = default)
    {
        if (!channel.IsEnabled)
        {
            return false;
        }

        if (!MeetsFilters(channel, incident.Severity, isFiring, incident.Status))
        {
            return false;
        }

        NotificationMessage message = FromIncident(incident, isFiring);

        bool success = false;
        string? error = null;

        try
        {
            // A channel that did not take the message says why, and the why is kept on the
            // delivery: it is what the Incidents page and the API show about this attempt.
            ChannelDelivery delivery = await DispatchToChannelAsync(message, channel, isFiring, ct);
            success = delivery.Delivered;
            error = delivery.Problem;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            logger.LogWarning(ex, "Notification failed for channel {Channel} ({Type})", channel.Name, channel.Type);
        }

        using TelemetryDbContext db = dbFactory.CreateDbContext();
        db.NotificationDeliveries.Add(new NotificationDelivery
        {
            IncidentId = incident.Id,
            ChannelId = channel.Id,
            IsFiring = isFiring,
            Success = success,
            Error = Truncate(error)
        });
        await db.SaveChangesAsync(ct);

        return success;
    }

    /// <summary>
    /// Sends an expiring-secret notification. For the tenant/ops scope
    /// (<paramref name="customerId"/> null) it targets tenant-level channels and honors
    /// alert routing rules (a rule matching by name/severity routes or suppresses the
    /// notice; cluster/namespace/label-scoped rules never match a secret event). For a
    /// customer scope it targets that customer's own channels and ignores tenant routing
    /// rules (customers don't manage them). Returns the number of channels notified plus
    /// an aggregate success/error for the caller to record. Writes no NotificationDelivery
    /// — the SecretExpiryNotification row is the record of this send.
    /// </summary>
    public async Task<(int Notified, bool Success, string? Error)> DispatchSecretExpiryAsync(
        Guid tenantId, ExpiringSecretInfo secret, int thresholdDays, Guid? customerId = null, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();

        List<NotificationChannel> channels = await db.NotificationChannels
            .Where(c => c.TenantId == tenantId && c.CustomerId == customerId && c.IsEnabled)
            .ToListAsync(ct);
        if (channels.Count == 0)
            return (0, false, customerId is null
                ? "No enabled notification channels are configured for this tenant"
                : "No enabled notification channels are configured");

        NotificationMessage message = BuildSecretExpiryMessage(secret, thresholdDays);

        List<NotificationChannel> targets;
        if (customerId is null)
        {
            List<AlertRoutingRule> routingRules = await db.AlertRoutingRules
                .Include(r => r.Channel)
                .Where(r => r.TenantId == tenantId && r.IsEnabled)
                .OrderBy(r => r.Priority)
                .ToListAsync(ct);
            targets = ResolveSecretExpiryTargets(channels, routingRules, message.Title, message.Severity);
            if (targets.Count == 0)
                return (0, false, "Suppressed by an alert routing rule");
        }
        else
        {
            // Customer-owned channels: no tenant routing rules apply.
            targets = channels;
        }

        int notified = 0;
        List<string> errors = [];

        foreach (NotificationChannel channel in targets)
        {
            if (!MeetsFilters(channel, message.Severity, isFiring: true, IncidentStatus.Active))
                continue;

            try
            {
                ChannelDelivery delivery = await DispatchToChannelAsync(message, channel, isFiring: true, ct);

                if (delivery.Delivered)
                {
                    notified++;
                }
                else
                {
                    errors.Add($"{channel.Name}: {delivery.Problem}");
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Secret-expiry notification failed for channel {Channel} ({Type})", channel.Name, channel.Type);
                errors.Add($"{channel.Name}: {ex.Message}");
            }
        }

        bool success = notified > 0;
        string? error = errors.Count == 0 ? null : string.Join("; ", errors);
        return (notified, success, Truncate(error));
    }

    /// <summary>
    /// Sends a generic, non-incident digest (title + body) to a tenant's enabled ops
    /// channels. Used by the Operations Advisor's daily/weekly summary. Honors each
    /// channel's severity/firing filters but not incident routing rules.
    /// </summary>
    public async Task<(int Notified, bool Success, string? Error)> DispatchDigestAsync(
        Guid tenantId, string title, string body, string severity = "info", CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();

        List<NotificationChannel> channels = await db.NotificationChannels
            .Where(c => c.TenantId == tenantId && c.CustomerId == null && c.IsEnabled)
            .ToListAsync(ct);
        if (channels.Count == 0)
            return (0, false, "No enabled notification channels are configured for this tenant");

        var message = new NotificationMessage
        {
            Title = title,
            Severity = severity,
            ScopeFieldName = "Scope",
            ScopeLabel = "Operations Advisor",
            Timestamp = DateTime.UtcNow,
            Summary = body,
            StatusLabel = "Digest",
            Status = IncidentStatus.Active,
        };

        int notified = 0;
        List<string> errors = [];
        foreach (NotificationChannel channel in channels)
        {
            if (!MeetsFilters(channel, severity, isFiring: true, IncidentStatus.Active))
                continue;
            try
            {
                ChannelDelivery delivery = await DispatchToChannelAsync(message, channel, isFiring: true, ct);

                if (delivery.Delivered)
                {
                    notified++;
                }
                else
                {
                    errors.Add($"{channel.Name}: {delivery.Problem}");
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Advisor digest failed for channel {Channel} ({Type})", channel.Name, channel.Type);
                errors.Add($"{channel.Name}: {ex.Message}");
            }
        }

        return (notified, notified > 0, Truncate(errors.Count == 0 ? null : string.Join("; ", errors)));
    }

    /// <summary>
    /// Hands a prepared message to a single channel's transport. May throw; answers whether the
    /// channel took it and, when it did not, why.
    /// </summary>
    private async Task<ChannelDelivery> DispatchToChannelAsync(
        NotificationMessage message, NotificationChannel channel, bool isFiring, CancellationToken ct)
        => channel.Type switch
        {
            NotificationChannelType.Slack   => await SendSlackAsync(message, channel, isFiring, ct),
            NotificationChannelType.Teams   => await SendTeamsAsync(message, channel, isFiring, ct),
            NotificationChannelType.Email   => await SendEmailAsync(message, channel, isFiring),
            NotificationChannelType.Webhook => await SendWebhookAsync(message, channel, isFiring, ct),
            _ => ChannelDelivery.Failed($"A {channel.Type} channel has no way to send.")
        };

    /// <summary>
    /// Sends a critical alert straight to the people on call, by e-mail, whatever the tenant's
    /// notification channels are set to. Returns the names of those it reached.
    ///
    /// <para>This is the path that does not depend on configuration having been done: no channel
    /// has to exist, and no routing rule can point it elsewhere. It uses the tenant's own SMTP
    /// settings, the same ones an e-mail channel would.</para>
    /// </summary>
    public async Task<IReadOnlyList<string>> PageOnCallAsync(
        AlertIncident incident,
        Guid tenantId,
        IReadOnlyList<EntKube.Contracts.Support.OnCallContact> onCall,
        CancellationToken ct = default)
    {
        List<string> reached = new List<string>();
        NotificationMessage message = FromIncident(incident, isFiring: true);

        foreach (EntKube.Contracts.Support.OnCallContact contact in onCall)
        {
            ct.ThrowIfCancellationRequested();

            // An e-mail channel that exists only for this one message: it carries the tenant,
            // so the tenant's SMTP settings apply, and the address to send to.

            NotificationChannel direct = new NotificationChannel
            {
                TenantId = tenantId,
                Name = $"on-call ({contact.Name})",
                Type = NotificationChannelType.Email,
                ConfigurationJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["to"] = contact.Email }),
            };

            try
            {
                ChannelDelivery delivery = await SendEmailAsync(message, direct, isFiring: true);

                if (delivery.Delivered)
                {
                    reached.Add(contact.Name);
                }
                else
                {
                    logger.LogWarning(
                        "Could not page {OnCall} about critical alert {Alert}: {Problem}",
                        contact.Name, incident.AlertName, delivery.Problem);
                }
            }
            catch (Exception ex)
            {
                // One unreachable mailbox must not cost the next person their page.
                logger.LogError(ex,
                    "Could not page {OnCall} about critical alert {Alert}", contact.Name, incident.AlertName);
            }
        }

        return reached;
    }

    private static NotificationMessage FromIncident(AlertIncident incident, bool isFiring) => new()
    {
        Title = incident.AlertName,
        Severity = incident.Severity,
        ScopeFieldName = "Cluster",
        ScopeLabel = incident.Cluster?.Name ?? incident.ClusterId.ToString(),
        Timestamp = incident.StartsAt,
        EndsAt = incident.EndsAt,
        Summary = incident.Summary,
        Description = incident.Description,
        StatusLabel = incident.Status.ToString(),
        Status = incident.Status
    };

    private static NotificationMessage BuildSecretExpiryMessage(ExpiringSecretInfo secret, int thresholdDays)
    {
        int? days = secret.DaysUntilExpiry;
        bool critical = secret.IsExpired || (days.HasValue && days.Value <= 7);
        string when = secret.ExpiresAt.HasValue ? secret.ExpiresAt.Value.ToString("u") : "an unknown date";
        string title = secret.IsExpired ? $"Secret expired: {secret.Name}" : $"Secret expiring: {secret.Name}";
        string summary = secret.IsExpired
            ? $"{secret.TypeLabel} \"{secret.Name}\" ({secret.ScopeLabel}) expired on {when}."
            : $"{secret.TypeLabel} \"{secret.Name}\" ({secret.ScopeLabel}) expires on {when}"
              + (days.HasValue ? $" — in {days.Value} day(s)." : ".");

        return new NotificationMessage
        {
            Title = title,
            Severity = critical ? "critical" : "warning",
            ScopeFieldName = "Scope",
            ScopeLabel = secret.ScopeLabel,
            Timestamp = DateTime.UtcNow,
            Summary = summary,
            Description = secret.Detail ?? "",
            StatusLabel = "Active",
            Status = IncidentStatus.Active
        };
    }

    /// <summary>
    /// Resolves the channels a secret-expiry notice should reach, applying routing
    /// rules with the same precedence as alert dispatch: the first matching rule wins
    /// (suppress → none; channel → just that channel); no match → all enabled channels.
    ///
    /// <para>⚠️ A rule only wins if its channel can carry the notice: one of the tenant's own
    /// enabled channels, which is exactly what <paramref name="channels"/> holds. A rule naming
    /// a switched-off channel used to win anyway, the send then skipped that channel, and the
    /// notice reached nobody; a rule naming a customer's channel sent the tenant's notice to
    /// the customer. Such a rule is now passed over, as alert sync and re-notify do.</para>
    /// </summary>
    private static List<NotificationChannel> ResolveSecretExpiryTargets(
        List<NotificationChannel> channels, List<AlertRoutingRule> rules, string title, string severity)
    {
        Dictionary<Guid, NotificationChannel> byId = channels.ToDictionary(c => c.Id);

        foreach (AlertRoutingRule rule in rules)
        {
            // Rules scoped to a cluster/namespace/label can never match a secret event.
            if (rule.MatchClusterId.HasValue) continue;
            if (!string.IsNullOrEmpty(rule.MatchNamespace)) continue;
            if (!string.IsNullOrEmpty(rule.MatchLabelKey)) continue;
            if (!string.IsNullOrEmpty(rule.MatchAlertName)
                && !title.Contains(rule.MatchAlertName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(rule.MatchSeverity)
                && !string.Equals(severity, rule.MatchSeverity, StringComparison.OrdinalIgnoreCase))
                continue;

            if (rule.SuppressIncident) return [];

            // The rule's channel is looked up among the channels that can carry this notice,
            // never taken from the rule itself: a channel that is off, or that a customer owns,
            // is not among them, and the search goes on to the next rule.

            if (rule.ChannelId is Guid channelId && byId.TryGetValue(channelId, out NotificationChannel? ruleChannel))
            {
                return [ruleChannel];
            }

            // Matched, but has no channel that can carry the notice and isn't a suppress
            // rule — fall through.
        }

        return channels;
    }

    private static string? Truncate(string? value) => value is { Length: > 1000 } ? value[..1000] : value;

    private static bool MeetsFilters(NotificationChannel channel, string severity, bool isFiring, IncidentStatus status)
        => channel.IsEnabled
           && MeetsSeverityFilter(severity, channel.SeverityFilter)
           && MeetsFiringFilter(isFiring, channel.FiringFilter)
           && MeetsAcknowledgeFilter(status, channel.AcknowledgeFilter);

    /// <summary>
    /// Re-dispatches an existing incident to channels, respecting routing rules, and answers
    /// how many channels actually received it — not the number tried. The escalation sweep
    /// and the API ask this; the Incidents page asks <see cref="ReNotifyWithOutcomeAsync"/>.
    /// </summary>
    public async Task<int> ReNotifyAsync(Guid incidentId, Guid tenantId, CancellationToken ct = default) =>
        (await ReNotifyWithOutcomeAsync(incidentId, tenantId, ct)).Told;

    /// <summary>
    /// Re-dispatches an existing incident to channels, respecting routing rules, and answers
    /// both how many channels were tried and how many really took it. ⚠️ The Incidents page
    /// needs both: with only the second it said "✓ No channels to notify" when every delivery
    /// had failed, which is the day the operator most needs to know.
    /// </summary>
    public async Task<ReNotifyOutcome> ReNotifyWithOutcomeAsync(Guid incidentId, Guid tenantId, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();

        AlertIncident? incident = await db.AlertIncidents
            .Include(i => i.Cluster)
            // ⚠️ AlertIncident has no TenantId, so the scope runs through its cluster. Without
            // it this method read a stranger's incident and then notified OUR channels about it
            // — the channel and route queries below are already tenant-scoped, which is what
            // made the leak outbound rather than inbound: their alert text, our Teams webhook.
            .FirstOrDefaultAsync(i => i.Id == incidentId && i.Cluster.TenantId == tenantId, ct);
        if (incident is null) return new ReNotifyOutcome(Told: 0, Tried: 0);

        List<NotificationChannel> channels = await db.NotificationChannels
            .Where(c => c.TenantId == tenantId && c.CustomerId == null && c.IsEnabled)
            .ToListAsync(ct);
        if (channels.Count == 0) return new ReNotifyOutcome(Told: 0, Tried: 0);

        // Only rules that can deliver are worth matching, as in alert sync: a rule whose channel
        // is switched off, or that names no channel at all, would "win" and then tell nobody.
        // Leaving it out lets the incident fall through to the next rule or to every channel.
        // ⚠️ Without this the Incidents page said "Notified 1 channel" when nothing was sent.
        // "Can deliver" means its channel is one of the tenant's own enabled channels above — a
        // channel one of the tenant's customers owns is not, and was told about our incident.

        List<AlertRoutingRule> routingRules = await db.AlertRoutingRules
            .Where(r => r.TenantId == tenantId && r.IsEnabled)
            .OrderBy(r => r.Priority)
            .ToListAsync(ct);

        return await RouteAsync(incident, channels, routingRules, isFiring: true, ct);
    }

    /// <summary>
    /// Delivers one incident where the tenant's routing rules say it goes, and answers how many
    /// channels were tried and how many really took it. Every incident takes this road — the ones
    /// Alertmanager raised, the ones EntKube raised itself from a telemetry rule, a synthetic check
    /// or an objective, and a re-notify from the Incidents page — so a rule means the same thing
    /// whichever of them it meets. ⚠️ The ones EntKube raised itself used to go to every channel
    /// whatever the rules said.
    /// </summary>
    /// <param name="channels">The tenant's own enabled channels.</param>
    /// <param name="rules">The tenant's enabled routing rules, in priority order.</param>
    public async Task<ReNotifyOutcome> RouteAsync(
        AlertIncident incident,
        IReadOnlyList<NotificationChannel> channels,
        IReadOnlyList<AlertRoutingRule> rules,
        bool isFiring,
        CancellationToken ct = default)
    {
        // Only a rule that can deliver is worth matching: a rule whose channel is switched off, or
        // that names no channel at all, would "win" and then tell nobody. Leaving it out lets the
        // incident fall through to the next rule or to every channel. ⚠️ Without this the Incidents
        // page said "Notified 1 channel" when nothing was sent. "Can deliver" means its channel is
        // one of the tenant's own enabled channels handed in — a channel one of the tenant's
        // customers owns is not, and was told about our incident.

        Dictionary<Guid, NotificationChannel> deliverable = channels.ToDictionary(c => c.Id);

        // The rules look at the incident's labels and its namespace, which is one of them.
        // Labels that cannot be read come back as null and meet no label condition.

        Dictionary<string, string>? labels = AlertLabels.Read(incident.LabelsJson);
        string? ns = labels?.GetValueOrDefault("namespace");

        foreach (AlertRoutingRule rule in rules)
        {
            // A suppress rule is not a route: it drops an alert before it becomes an incident,
            // which is decided where incidents are raised, not here.
            if (!rule.IsEnabled || rule.SuppressIncident || !rule.CanDeliverThrough(deliverable))
            {
                continue;
            }

            if (!rule.Matches(incident.ClusterId, incident.AlertName, incident.Severity, ns, labels))
            {
                continue;
            }

            // The first rule that matches decides where the incident goes, and it goes only
            // there — its all-clear too. It counts as one channel told only if that channel
            // really took it.

            NotificationChannel ruleChannel = deliverable[rule.ChannelId!.Value];
            bool delivered = await SendAsync(incident, ruleChannel, isFiring, ct);

            return new ReNotifyOutcome(Told: delivered ? 1 : 0, Tried: 1);
        }

        // No rule claimed the incident, so every enabled channel gets it. A channel whose
        // filters skip this incident, or whose delivery failed, was not told and is not counted.

        int sent = 0;

        foreach (NotificationChannel channel in channels)
        {
            if (await SendAsync(incident, channel, isFiring, ct))
            {
                sent++;
            }
        }

        return new ReNotifyOutcome(Told: sent, Tried: channels.Count);
    }

    public async Task SendTestAsync(NotificationChannel channel, CancellationToken ct = default)
    {
        NotificationMessage message = new()
        {
            Title = "TestAlert",
            Severity = "info",
            ScopeFieldName = "Cluster",
            ScopeLabel = "test-cluster",
            Timestamp = DateTime.UtcNow,
            Summary = "This is a test notification from EntKube.",
            StatusLabel = "Active",
            Status = IncidentStatus.Active
        };

        // The operator pressed "Test" to find out whether this channel works, so a channel that
        // did not take the message says why: what the receiver answered, why the destination
        // was refused, or that no mail server is set up.

        bool success = false;
        string? error = null;
        try
        {
            ChannelDelivery delivery = await DispatchToChannelAsync(message, channel, isFiring: true, ct);
            success = delivery.Delivered;
            error = delivery.Problem;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (!success)
        {
            throw new InvalidOperationException(error ?? "Test notification failed");
        }
    }

    private async Task<ChannelDelivery> SendSlackAsync(
        NotificationMessage message, NotificationChannel channel, bool isFiring, CancellationToken ct)
    {
        using JsonDocument config = JsonDocument.Parse(channel.ConfigurationJson);
        string webhookUrl = config.RootElement.GetProperty("webhookUrl").GetString()
            ?? throw new InvalidOperationException("Slack webhookUrl missing");

        string emoji = message.Severity switch
        {
            "critical" => ":red_circle:",
            "warning"  => ":warning:",
            _          => ":information_source:"
        };
        string state = isFiring ? "FIRING" : "RESOLVED";
        string text = $"{emoji} *[{state}] {message.Title}*\n" +
                      $"Severity: {message.Severity} | {message.ScopeFieldName}: {message.ScopeLabel}\n" +
                      $"Time: {message.Timestamp:u}\n" +
                      $"{(string.IsNullOrEmpty(message.Summary) ? "" : message.Summary)}";

        if (await RefusedDestinationAsync(webhookUrl, "Slack", ct) is ChannelDelivery refused)
        {
            return refused;
        }

        string body = JsonSerializer.Serialize(new { text });
        using HttpClient http = httpClientFactory.CreateClient("Notifications");
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync(webhookUrl, content, ct);
        return ChannelDelivery.From(response);
    }

    private async Task<ChannelDelivery> SendTeamsAsync(
        NotificationMessage message, NotificationChannel channel, bool isFiring, CancellationToken ct)
    {
        using JsonDocument config = JsonDocument.Parse(channel.ConfigurationJson);

        if (config.RootElement.TryGetProperty("teamId", out JsonElement teamIdEl)
            && config.RootElement.TryGetProperty("channelId", out JsonElement channelIdEl))
        {
            string teamId = teamIdEl.GetString() ?? throw new InvalidOperationException("teamId is empty");
            string channelId = channelIdEl.GetString() ?? throw new InvalidOperationException("channelId is empty");
            return await SendTeamsViaGraphAsync(message, channel.TenantId, teamId, channelId, isFiring, ct);
        }

        string webhookUrl = config.RootElement.GetProperty("webhookUrl").GetString()
            ?? throw new InvalidOperationException("Teams webhookUrl missing");
        return await SendTeamsViaWebhookAsync(message, webhookUrl, isFiring, ct);
    }

    /// <param name="ownerTenantId">
    /// The <em>EntKube</em> tenant owning the channel — whose Graph app registration to post
    /// with. Not to be confused with the Entra directory id inside that registration, which
    /// this method also reads and calls <c>tenantId</c>; they are different tenancies and
    /// swapping them posts into the wrong directory.
    /// </param>
    private async Task<ChannelDelivery> SendTeamsViaGraphAsync(
        NotificationMessage message, Guid ownerTenantId, string teamId, string channelId,
        bool isFiring, CancellationToken ct)
    {
        NotificationProviderConfig? providerConfig;
        using (TelemetryDbContext db = dbFactory.CreateDbContext())
        {
            // The app registration belongs to the tenant that owns the channel. Posting with
            // another tenant's Graph credentials would be a cross-tenant leak, not a fallback.
            providerConfig = await db.NotificationProviderConfigs
                .FirstOrDefaultAsync(
                    c => c.TenantId == ownerTenantId
                      && c.ProviderType == NotificationProviderType.MsTeamsGraph, ct);
        }

        if (providerConfig is null || !providerConfig.IsEnabled)
            throw new InvalidOperationException(
                "MS Teams Graph provider is not configured or disabled for this tenant");

        using JsonDocument graphConfig = JsonDocument.Parse(providerConfig.ConfigurationJson);
        string tenantId = graphConfig.RootElement.GetProperty("tenantId").GetString()
            ?? throw new InvalidOperationException("tenantId missing in Teams Graph config");
        string clientId = graphConfig.RootElement.GetProperty("clientId").GetString()
            ?? throw new InvalidOperationException("clientId missing in Teams Graph config");
        string clientSecret = graphConfig.RootElement.GetProperty("clientSecret").GetString()
            ?? throw new InvalidOperationException("clientSecret missing in Teams Graph config");

        string token = await NotificationProviderConfigService.AcquireGraphTokenAsync(tenantId, clientId, clientSecret, ct);

        string state = isFiring ? "FIRING" : "RESOLVED";
        string color = message.Severity switch
        {
            "critical" => "#FF0000",
            "warning"  => "#FFA500",
            _          => "#0078D4"
        };

        object messageBody = new
        {
            body = new
            {
                contentType = "html",
                content = $"<h3 style=\"color:{color}\">[{state}] {message.Title}</h3>" +
                          $"<p><b>Severity:</b> {message.Severity} | <b>{message.ScopeFieldName}:</b> {message.ScopeLabel}</p>" +
                          $"<p><b>Time:</b> {message.Timestamp:u}</p>" +
                          (string.IsNullOrEmpty(message.Summary) ? "" : $"<p>{message.Summary}</p>")
            }
        };

        using HttpClient http = httpClientFactory.CreateClient("Notifications");
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        string url = $"https://graph.microsoft.com/v1.0/teams/{teamId}/channels/{channelId}/messages";
        using StringContent content = new(JsonSerializer.Serialize(messageBody), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync(url, content, ct);
        return ChannelDelivery.From(response);
    }

    private async Task<ChannelDelivery> SendTeamsViaWebhookAsync(
        NotificationMessage message, string webhookUrl, bool isFiring, CancellationToken ct)
    {
        string color = message.Severity switch
        {
            "critical" => "attention",
            "warning"  => "warning",
            _          => "accent"
        };
        string state = isFiring ? "FIRING" : "RESOLVED";

        object card = new
        {
            type = "message",
            attachments = new[]
            {
                new
                {
                    contentType = "application/vnd.microsoft.card.adaptive",
                    content = new
                    {
                        type = "AdaptiveCard",
                        version = "1.4",
                        body = new object[]
                        {
                            new { type = "TextBlock", text = $"[{state}] {message.Title}", weight = "Bolder", size = "Medium", color },
                            new { type = "FactSet", facts = new[]
                            {
                                new { title = "Severity", value = message.Severity },
                                new { title = message.ScopeFieldName, value = message.ScopeLabel },
                                new { title = "Time", value = message.Timestamp.ToString("u") },
                                new { title = "Summary", value = string.IsNullOrEmpty(message.Summary) ? "-" : message.Summary }
                            }}
                        }
                    }
                }
            }
        };

        if (await RefusedDestinationAsync(webhookUrl, "Teams", ct) is ChannelDelivery refused)
        {
            return refused;
        }

        string body = JsonSerializer.Serialize(card);
        using HttpClient http = httpClientFactory.CreateClient("Notifications");
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync(webhookUrl, content, ct);
        return ChannelDelivery.From(response);
    }

    private async Task<ChannelDelivery> SendEmailAsync(NotificationMessage message, NotificationChannel channel, bool isFiring)
    {
        using JsonDocument config = JsonDocument.Parse(channel.ConfigurationJson);
        string to = config.RootElement.GetProperty("to").GetString()
            ?? throw new InvalidOperationException("Email 'to' missing");

        string? smtpHost;
        int smtpPort;
        string from;
        string? smtpUser;
        string? smtpPass;
        bool enableSsl;

        using (TelemetryDbContext db = dbFactory.CreateDbContext())
        {
            NotificationProviderConfig? providerConfig = await db.NotificationProviderConfigs
                .FirstOrDefaultAsync(
                    c => c.TenantId == channel.TenantId
                      && c.ProviderType == NotificationProviderType.Smtp);

            if (providerConfig?.IsEnabled == true)
            {
                using JsonDocument smtpDoc = JsonDocument.Parse(providerConfig.ConfigurationJson);
                JsonElement smtpRoot = smtpDoc.RootElement;
                smtpHost = smtpRoot.TryGetProperty("host", out JsonElement h) ? h.GetString() : null;
                smtpPort = smtpRoot.TryGetProperty("port", out JsonElement p) ? p.GetInt32() : 587;
                from = smtpRoot.TryGetProperty("from", out JsonElement f) ? (f.GetString() ?? "alerts@entkube.io") : "alerts@entkube.io";
                smtpUser = smtpRoot.TryGetProperty("username", out JsonElement u) ? u.GetString() : null;
                smtpPass = smtpRoot.TryGetProperty("password", out JsonElement pw) ? pw.GetString() : null;
                enableSsl = !smtpRoot.TryGetProperty("enableSsl", out JsonElement ssl) || ssl.GetBoolean();
            }
            else
            {
                smtpHost = configuration["Smtp:Host"];
                smtpPort = configuration.GetValue<int>("Smtp:Port", 587);
                from = configuration["Smtp:FromAddress"] ?? "alerts@entkube.io";
                smtpUser = configuration["Smtp:Username"];
                smtpPass = configuration["Smtp:Password"];
                enableSsl = true;
            }
        }

        if (string.IsNullOrEmpty(smtpHost))
        {
            logger.LogWarning("SMTP not configured — skipping email notification for channel {Channel}", channel.Name);
            return ChannelDelivery.Failed(
                "No SMTP server is set up to send e-mail: add one under the tenant's notification providers.");
        }

        // The tenant's own mail server is a destination the tenant named, so it is held to the
        // rule a webhook address is. A setting saved before the rule existed is still in the
        // database, which is why delivery checks too and not only the page that saves it. The
        // installation's relay is excepted inside the rule.
        string? refusal = await SmtpDestination.RefusalAsync(smtpHost, configuration);

        if (refusal is not null)
        {
            logger.LogWarning("Refused to deliver an e-mail notification for channel {Channel}: {Reason}", channel.Name, refusal);
            return ChannelDelivery.Failed(refusal);
        }

        string state = isFiring ? "FIRING" : "RESOLVED";
        string subject = $"[EntKube] [{state}] {message.Title} ({message.Severity})";
        string bodyText = $"Alert: {message.Title}\n" +
                          $"Status: {state}\n" +
                          $"Severity: {message.Severity}\n" +
                          $"{message.ScopeFieldName}: {message.ScopeLabel}\n" +
                          $"Time: {message.Timestamp:u}\n" +
                          $"Summary: {message.Summary}\n" +
                          $"Description: {message.Description}";

        MimeMessage mail = new();
        mail.From.Add(MailboxAddress.Parse(from));
        mail.To.Add(MailboxAddress.Parse(to));
        mail.Subject = subject;
        mail.Body = new TextPart("plain") { Text = bodyText };

        using SmtpClient smtp = new();
        SecureSocketOptions tls = enableSsl ? SecureSocketOptions.Auto : SecureSocketOptions.None;
        await smtp.ConnectAsync(smtpHost, smtpPort, tls);
        if (!string.IsNullOrEmpty(smtpUser))
            await smtp.AuthenticateAsync(smtpUser, smtpPass ?? "");
        await smtp.SendAsync(mail);
        await smtp.DisconnectAsync(true);
        return ChannelDelivery.Taken;
    }

    private async Task<ChannelDelivery> SendWebhookAsync(
        NotificationMessage message, NotificationChannel channel, bool isFiring, CancellationToken ct)
    {
        using JsonDocument config = JsonDocument.Parse(channel.ConfigurationJson);
        string url = config.RootElement.GetProperty("url").GetString()
            ?? throw new InvalidOperationException("Webhook url missing");

        string? token = config.RootElement.TryGetProperty("token", out JsonElement t)
            ? t.GetString()
            : null;

        object payload = new
        {
            firing = isFiring,
            alertName = message.Title,
            severity = message.Severity,
            summary = message.Summary,
            description = message.Description,
            clusterName = message.ScopeLabel,
            startsAt = message.Timestamp,
            endsAt = message.EndsAt,
            status = message.StatusLabel
        };

        if (await RefusedDestinationAsync(url, "Webhook", ct) is ChannelDelivery refused)
        {
            return refused;
        }

        using HttpClient http = httpClientFactory.CreateClient("Notifications");
        if (!string.IsNullOrEmpty(token))
            http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        string body = JsonSerializer.Serialize(payload);
        using StringContent content = new(body, Encoding.UTF8, "application/json");

        // Sign the body when the channel carries a secret. A bearer token proves the sender
        // knew a secret but says nothing about the body; an HMAC proves both, and webhook
        // URLs leak through logs and copy-paste often enough for that to matter.
        string? secret = config.RootElement.TryGetProperty("secret", out JsonElement s)
            ? s.GetString()
            : null;

        if (!string.IsNullOrWhiteSpace(secret))
        {
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            content.Headers.Add(WebhookSigner.TimestampHeader, timestamp.ToString());
            content.Headers.Add(WebhookSigner.SignatureHeader, WebhookSigner.Sign(secret, timestamp, body));
            content.Headers.Add(WebhookSigner.EventHeader, isFiring ? "alert.firing" : "alert.resolved");
        }

        using HttpResponseMessage response = await http.PostAsync(url, content, ct);
        return ChannelDelivery.From(response);
    }

    private static bool MeetsSeverityFilter(string severity, AlertSeverityFilter filter) => filter switch
    {
        AlertSeverityFilter.CriticalOnly    => severity == "critical",
        AlertSeverityFilter.WarningAndAbove => severity is "critical" or "warning",
        _ => true
    };

    private static bool MeetsFiringFilter(bool isFiring, AlertFiringFilter filter) => filter switch
    {
        AlertFiringFilter.FiringOnly   => isFiring,
        AlertFiringFilter.ResolvedOnly => !isFiring,
        _ => true
    };

    private static bool MeetsAcknowledgeFilter(IncidentStatus status, AlertAcknowledgeFilter filter) => filter switch
    {
        AlertAcknowledgeFilter.UnacknowledgedOnly => status != IncidentStatus.Acknowledged,
        AlertAcknowledgeFilter.AcknowledgedOnly   => status == IncidentStatus.Acknowledged,
        _ => true
    };
}

/// <summary>
/// A transport-agnostic notification payload. Decouples the per-channel senders
/// (Slack/Teams/Email/Webhook) from their source so the same transports serve both
/// alert incidents and expiring-secret notices. <see cref="ScopeFieldName"/> labels
/// the context field (e.g. "Cluster" for alerts, "Scope" for secrets).
/// </summary>
public sealed record NotificationMessage
{
    public required string Title { get; init; }
    public required string Severity { get; init; }
    public string ScopeFieldName { get; init; } = "Cluster";
    public string ScopeLabel { get; init; } = "";
    public DateTime Timestamp { get; init; }
    public DateTime? EndsAt { get; init; }
    public string Summary { get; init; } = "";
    public string Description { get; init; } = "";
    public string StatusLabel { get; init; } = "Active";
    public IncidentStatus Status { get; init; } = IncidentStatus.Active;
}

/// <summary>
/// What a re-notify did: how many channels it tried, and how many really took the incident.
/// A channel whose filters skip the incident is tried but not told.
/// </summary>
/// <summary>
/// What came of handing one message to one channel: whether the channel took it, and when it
/// did not, why — in words an operator can act on, and never with the channel's address in them.
/// </summary>
public sealed record ChannelDelivery(bool Delivered, string? Problem)
{
    public static readonly ChannelDelivery Taken = new ChannelDelivery(true, null);

    public static ChannelDelivery Failed(string problem) => new ChannelDelivery(false, problem);

    /// <summary>
    /// A receiver that answered with anything but success did not take the message; what it
    /// answered is the most useful thing to tell the operator.
    /// </summary>
    public static ChannelDelivery From(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return Taken;
        }

        return Failed($"The receiver answered {(int)response.StatusCode} ({response.ReasonPhrase ?? response.StatusCode.ToString()}).");
    }
}

public sealed record ReNotifyOutcome(int Told, int Tried)
{
    /// <summary>
    /// The line the Incidents page shows. A tick only when every channel tried took it; a
    /// warning when some did not or there was none to try; a cross when none of them did.
    /// </summary>
    public string Describe()
    {
        // Nothing to try: no channel is switched on (or the incident is gone).

        if (Tried == 0)
        {
            return "⚠ No channel is switched on, so nobody was told.";
        }

        // Tried, and nobody took it: their filters skipped it, or the deliveries failed —
        // the failures are listed with the incident's deliveries.

        if (Told == 0)
        {
            return $"✗ None of the {Tried} {Channels(Tried)} took it — their filters skipped it "
                + "or delivery failed. See the deliveries below.";
        }

        if (Told < Tried)
        {
            return $"⚠ Notified {Told} of {Tried} channels — see the deliveries below for the rest.";
        }

        return $"✓ Notified {Told} {Channels(Told)}";
    }

    private static string Channels(int count) => count == 1 ? "channel" : "channels";
}
