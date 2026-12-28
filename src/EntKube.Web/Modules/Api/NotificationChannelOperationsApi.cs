using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.Outbound;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Telemetry's implementation of <see cref="INotificationChannelOperations"/>: the Notification
/// Channels page, for a caller that has no page.
///
/// <para>The story: an agent sets up where the tenant's alerts go. Everything it names must be the
/// tenant's own channel — a stranger's is "not found", and so is one of the tenant's customers keeps
/// in the portal, which carries the tenant's id too. The page reads the channels it lists the same
/// way, so nothing here reaches further than the page does.</para>
///
/// <para>A channel is answered by what it is and how it sends, never by where: its configuration
/// holds a Slack or Teams address with the token in the path, a webhook's bearer token and its
/// signing secret, and the address an e-mail channel writes to. A secret is given once, when the
/// channel is added, and is never read back. An error about a channel has anything from that
/// configuration taken out before it is answered.</para>
///
/// <para>A new channel is checked the way the page's form checks it — a name of 1 to 100
/// characters, an address for the types that need one, a real e-mail address — and stored in the
/// shape the page stores it, which is the shape the sender reads.</para>
/// </summary>
public sealed class NotificationChannelOperationsApi(
    IDbContextFactory<TelemetryDbContext> dbFactory,
    NotificationService notifications) : INotificationChannelOperations
{
    /// <summary>The form's limit; the column holds twice as much.</summary>
    private const int MaxNameLength = 100;

    /// <summary>The page's card shows this many.</summary>
    private const int RecentDeliveries = 5;

    // ── Reading ──

    public async Task<IReadOnlyList<NotificationChannelView>> ListAsync(Guid tenantId, CancellationToken ct = default)
    {
        // The tenant's own channels by name, as the page lists them, each with its latest deliveries.

        using TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<NotificationChannel> channels = await db.NotificationChannels
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.CustomerId == null)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);

        Dictionary<Guid, List<NotificationDelivery>> deliveries = await RecentDeliveriesOfAsync(
            db, [.. channels.Select(c => c.Id)], ct);

        return [.. channels.Select(c => View(c, deliveries.GetValueOrDefault(c.Id) ?? []))];
    }

    public async Task<NotificationChannelView?> GetAsync(Guid tenantId, Guid channelId, CancellationToken ct = default)
    {
        using TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        NotificationChannel? channel = await OwnChannelAsync(db, tenantId, channelId, ct);

        if (channel is null)
        {
            return null;
        }

        Dictionary<Guid, List<NotificationDelivery>> deliveries = await RecentDeliveriesOfAsync(db, [channel.Id], ct);

        return View(channel, deliveries.GetValueOrDefault(channel.Id) ?? []);
    }

    // ── Adding ──

    public async Task<IncidentChange<NotificationChannelView>> CreateAsync(
        Guid tenantId, NewNotificationChannel channel, CancellationToken ct = default)
    {
        // First the request on its own: what the form would refuse to send is refused here, and the
        // refusal never repeats an address, which may be the secret itself.

        if (string.IsNullOrWhiteSpace(channel.Name) || channel.Name.Trim().Length > MaxNameLength)
        {
            return Invalid($"`name` is 1 to {MaxNameLength} characters.");
        }

        if (!TryParse(channel.Type, out NotificationChannelType type))
        {
            return Invalid("`type` is Slack, Teams, Email or Webhook.");
        }

        if (!TryParseFilter(channel.SeverityFilter, out AlertSeverityFilter severity))
        {
            return Invalid("`severityFilter` is All, WarningAndAbove or CriticalOnly.");
        }

        if (!TryParseFilter(channel.FiringFilter, out AlertFiringFilter firing))
        {
            return Invalid("`firingFilter` is All, FiringOnly or ResolvedOnly.");
        }

        if (!TryParseFilter(channel.AcknowledgeFilter, out AlertAcknowledgeFilter acknowledge))
        {
            return Invalid("`acknowledgeFilter` is All, UnacknowledgedOnly or AcknowledgedOnly.");
        }

        // Then what the channel needs to send, in the shape the sender reads it.

        Destination destination = DestinationFor(type, channel);

        if (destination.Problem is not null)
        {
            return Invalid(destination.Problem);
        }

        string name = channel.Name.Trim();

        using TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        // A Teams channel posted through Microsoft Graph needs the tenant's Graph registration; the
        // page offers it only when one is set up, because otherwise it would have nothing to post with.

        if (destination.NeedsGraph)
        {
            bool graphSetUp = await db.NotificationProviderConfigs.AnyAsync(
                p => p.TenantId == tenantId && p.ProviderType == NotificationProviderType.MsTeamsGraph && p.IsEnabled, ct);

            if (!graphSetUp)
            {
                return Refused(
                    "The tenant has no Microsoft Graph registration switched on to post to Teams with: set one up "
                    + "under notification providers, or give `webhookUrl` for an incoming webhook instead.");
            }
        }

        // Routing rules and the Incidents page tell channels apart by name, so the tenant's own
        // channels keep one each. A customer's portal channel and a stranger's are not counted.

        string lowered = name.ToLowerInvariant();
        bool nameTaken = await db.NotificationChannels.AnyAsync(
            c => c.TenantId == tenantId && c.CustomerId == null && c.Name.ToLower() == lowered, ct);

        if (nameTaken)
        {
            return Refused($"The tenant already has a notification channel called \"{name}\".");
        }

        NotificationChannel made = new NotificationChannel
        {
            TenantId = tenantId,
            Name = name,
            Type = type,
            ConfigurationJson = destination.ConfigurationJson!,
            SeverityFilter = severity,
            FiringFilter = firing,
            AcknowledgeFilter = acknowledge,
            IsEnabled = channel.IsEnabled ?? true,
        };

        db.NotificationChannels.Add(made);
        await db.SaveChangesAsync(ct);

        return new IncidentChange<NotificationChannelView>(IncidentOutcome.Done, null, View(made, []));
    }

    // ── Switching on and off ──

    public async Task<IncidentChange> SetEnabledAsync(
        Guid tenantId, Guid channelId, bool enabled, CancellationToken ct = default)
    {
        using TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        NotificationChannel? channel = await db.NotificationChannels.FirstOrDefaultAsync(
            c => c.Id == channelId && c.TenantId == tenantId && c.CustomerId == null, ct);

        if (channel is null)
        {
            return IncidentChange.NotFound;
        }

        channel.IsEnabled = enabled;
        await db.SaveChangesAsync(ct);

        return IncidentChange.Done;
    }

    // ── Deleting ──

    public async Task<IncidentChange<ChannelDeletedView>> DeleteAsync(
        Guid tenantId, Guid channelId, CancellationToken ct = default)
    {
        using TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct);

        NotificationChannel? channel = await db.NotificationChannels.FirstOrDefaultAsync(
            c => c.Id == channelId && c.TenantId == tenantId && c.CustomerId == null, ct);

        if (channel is null)
        {
            return IncidentChange<ChannelDeletedView>.NotFound;
        }

        // The routing rules that send here go with the channel. They are named in the answer, as the
        // page names them before it asks, because what they caught goes elsewhere from now on.

        List<string> rules = await db.AlertRoutingRules
            .Where(r => r.TenantId == tenantId && r.ChannelId == channelId)
            .OrderBy(r => r.Priority)
            .Select(r => r.Name)
            .ToListAsync(ct);

        db.NotificationChannels.Remove(channel);
        await db.SaveChangesAsync(ct);

        return new IncidentChange<ChannelDeletedView>(IncidentOutcome.Done, null, new ChannelDeletedView(rules));
    }

    // ── Testing ──

    public async Task<IncidentChange<ChannelTestView>> TestAsync(Guid tenantId, Guid channelId, CancellationToken ct = default)
    {
        NotificationChannel? channel;

        using (TelemetryDbContext db = await dbFactory.CreateDbContextAsync(ct))
        {
            channel = await OwnChannelAsync(db, tenantId, channelId, ct);
        }

        if (channel is null)
        {
            return IncidentChange<ChannelTestView>.NotFound;
        }

        // A test message goes to the destination already stored, switched on or not, as the page's
        // Test button sends it. That the channel did not take it is the answer, not a failure of the
        // request: the problem says why, with the configuration taken out of it.

        try
        {
            await notifications.SendTestAsync(channel, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new IncidentChange<ChannelTestView>(IncidentOutcome.Done, null,
                new ChannelTestView(false, ChannelSecrets.TakenOut(ex.Message, channel.ConfigurationJson)));
        }

        return new IncidentChange<ChannelTestView>(IncidentOutcome.Done, null, new ChannelTestView(true, null));
    }

    // ── How a channel is answered ──

    private static async Task<NotificationChannel?> OwnChannelAsync(
        TelemetryDbContext db, Guid tenantId, Guid channelId, CancellationToken ct) =>
        await db.NotificationChannels
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == channelId && c.TenantId == tenantId && c.CustomerId == null, ct);

    private static async Task<Dictionary<Guid, List<NotificationDelivery>>> RecentDeliveriesOfAsync(
        TelemetryDbContext db, List<Guid> channelIds, CancellationToken ct)
    {
        List<NotificationDelivery> deliveries = await db.NotificationDeliveries
            .AsNoTracking()
            .Where(d => channelIds.Contains(d.ChannelId))
            .OrderByDescending(d => d.SentAt)
            .ToListAsync(ct);

        return deliveries
            .GroupBy(d => d.ChannelId)
            .ToDictionary(g => g.Key, g => g.Take(RecentDeliveries).ToList());
    }

    /// <summary>
    /// A channel as it may be answered: what it is, how it sends, and whether it carries a token or
    /// a signing secret — never the address, the token, the secret or the recipient.
    /// </summary>
    private static NotificationChannelView View(NotificationChannel channel, List<NotificationDelivery> deliveries)
    {
        Dictionary<string, string> config = StringsIn(channel.ConfigurationJson);

        string transport = channel.Type switch
        {
            NotificationChannelType.Slack => "SlackWebhook",
            NotificationChannelType.Teams when config.ContainsKey("teamId") && config.ContainsKey("channelId") => "TeamsGraph",
            NotificationChannelType.Teams => "TeamsWebhook",
            NotificationChannelType.Email => "Email",
            _ => "Webhook",
        };

        bool hasToken = channel.Type == NotificationChannelType.Webhook && !string.IsNullOrWhiteSpace(config.GetValueOrDefault("token"));
        bool hasSecret = channel.Type == NotificationChannelType.Webhook && !string.IsNullOrWhiteSpace(config.GetValueOrDefault("secret"));

        return new NotificationChannelView(
            channel.Id, channel.Name, channel.Type.ToString(), transport, channel.IsEnabled,
            channel.SeverityFilter.ToString(), channel.FiringFilter.ToString(), channel.AcknowledgeFilter.ToString(),
            hasToken, hasSecret, channel.CreatedAt,
            [.. deliveries.Select(d => new ChannelDeliveryView(
                d.Id, d.IncidentId, d.IsFiring, d.Success,
                ChannelSecrets.TakenOut(d.Error, channel.ConfigurationJson), d.SentAt))]);
    }

    /// <summary>The configuration's top-level strings; nothing when it is not a JSON object.</summary>
    private static Dictionary<string, string> StringsIn(string configurationJson)
    {
        Dictionary<string, string> strings = [];

        try
        {
            using JsonDocument document = JsonDocument.Parse(configurationJson);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return strings;
            }

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    strings[property.Name] = property.Value.GetString() ?? "";
                }
            }
        }
        catch (JsonException)
        {
            // A configuration that cannot be read says nothing about how the channel sends.
        }

        return strings;
    }

    // ── What a new channel needs ──

    /// <summary>
    /// Where a new channel sends, as the stored configuration, or why the request cannot say.
    /// <see cref="NeedsGraph"/> is a Teams channel posted through Microsoft Graph.
    /// </summary>
    private sealed record Destination(string? ConfigurationJson, string? Problem, bool NeedsGraph = false)
    {
        public static Destination Refused(string problem) => new Destination(null, problem);
    }

    private static Destination DestinationFor(NotificationChannelType type, NewNotificationChannel channel)
    {
        string? url = Blank(channel.WebhookUrl);
        string? email = Blank(channel.Email);
        string? teamId = Blank(channel.TeamId);
        string? teamsChannelId = Blank(channel.TeamsChannelId);
        string? token = Blank(channel.BearerToken);
        string? secret = Blank(channel.SigningSecret);

        // A token and a signing secret are a webhook's alone; on any other channel they would be
        // stored and never sent, which is worse than being told.

        if (type != NotificationChannelType.Webhook && (token is not null || secret is not null))
        {
            return Destination.Refused("`bearerToken` and `signingSecret` are for a Webhook channel only.");
        }

        switch (type)
        {
            case NotificationChannelType.Slack:
                return url is null
                    ? Destination.Refused("A Slack channel needs `webhookUrl`.")
                    : WithAddress(url, () => JsonSerializer.Serialize(new { webhookUrl = url }));

            case NotificationChannelType.Teams:
                if (url is not null && (teamId is not null || teamsChannelId is not null))
                {
                    return Destination.Refused(
                        "A Teams channel is either an incoming webhook (`webhookUrl`) or posted through Microsoft Graph "
                        + "(`teamId` and `teamsChannelId`), not both.");
                }

                if (url is not null)
                {
                    return WithAddress(url, () => JsonSerializer.Serialize(new { webhookUrl = url }));
                }

                if (teamId is null || teamsChannelId is null)
                {
                    return Destination.Refused(
                        "A Teams channel needs `webhookUrl` for an incoming webhook, or `teamId` and `teamsChannelId` "
                        + "to post through Microsoft Graph.");
                }

                return new Destination(
                    JsonSerializer.Serialize(new { teamId, channelId = teamsChannelId }), null, NeedsGraph: true);

            case NotificationChannelType.Email:
                return email is null || !new EmailAddressAttribute().IsValid(email)
                    ? Destination.Refused("An Email channel needs `email`, a valid e-mail address.")
                    : new Destination(JsonSerializer.Serialize(new { to = email }), null);

            default:
                return url is null
                    ? Destination.Refused("A Webhook channel needs `webhookUrl`.")
                    : WithAddress(url, () => JsonSerializer.Serialize(new { url, token, secret }));
        }
    }

    /// <summary>
    /// An address must be one the sender could dial: absolute, http or https, with no credentials in
    /// it. Whether it may be dialled from here — not loopback, not a private network — is decided
    /// each time something is sent, so a test says so. The guard's reasons never repeat the address.
    /// </summary>
    private static Destination WithAddress(string url, Func<string> configuration)
    {
        OutboundUrlVerdict verdict = OutboundUrlGuard.Validate(url, allowPrivateTargets: true);

        return verdict.IsAllowed
            ? new Destination(configuration(), null)
            : Destination.Refused($"`webhookUrl` cannot be used: {verdict.Reason}");
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A type by its name. Numbers are refused: Enum.TryParse would take "2" for Email.</summary>
    private static bool TryParse(string? value, out NotificationChannelType type)
    {
        type = default;

        return !string.IsNullOrWhiteSpace(value)
            && !char.IsDigit(value.Trim()[0])
            && Enum.TryParse(value.Trim(), ignoreCase: true, out type)
            && Enum.IsDefined(type);
    }

    /// <summary>A filter by its name, All when not given.</summary>
    private static bool TryParseFilter<TFilter>(string? value, out TFilter filter) where TFilter : struct, Enum
    {
        filter = default;

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return !char.IsDigit(value.Trim()[0])
            && Enum.TryParse(value.Trim(), ignoreCase: true, out filter)
            && Enum.IsDefined(filter);
    }

    private static IncidentChange<NotificationChannelView> Invalid(string why) =>
        new IncidentChange<NotificationChannelView>(IncidentOutcome.Invalid, why, null);

    private static IncidentChange<NotificationChannelView> Refused(string why) =>
        new IncidentChange<NotificationChannelView>(IncidentOutcome.Refused, why, null);
}
