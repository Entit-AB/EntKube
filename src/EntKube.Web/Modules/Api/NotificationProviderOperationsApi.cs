using System.Text.Json;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Services;
using MimeKit;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Telemetry's implementation of <see cref="INotificationProviderOperations"/>: the Notification
/// Providers page, for a caller that has no page.
///
/// <para>The story: an agent sets up how the tenant's alerts leave by e-mail and by Teams. It reads
/// what is there, saves a mail server or a Graph registration, tests it, and removes it. It only
/// ever touches the tenant's own: the token's tenant is the only one asked about.</para>
///
/// <para>Each provider holds a secret, a mail password or a client secret. It is given when the
/// provider is saved and never answered. Left out of a save or a test, the saved one is used, but
/// only for the server or registration it was saved for: otherwise anyone allowed to press Test
/// could point the saved password at a server of their own, with SSL off, and read it off the
/// wire. That is the page's rule, kept by the same two functions the page calls.</para>
///
/// <para>A mail server the platform may not connect to is refused before anything is stored or
/// dialled (<see cref="SmtpDestination"/>), and a Graph directory has to be a directory id or a
/// domain name, because it is written into the address of the token request.</para>
/// </summary>
public sealed class NotificationProviderOperationsApi(
    NotificationProviderConfigService providers,
    IConfiguration configuration) : INotificationProviderOperations
{
    /// <summary>What the page says when a saved password would have to travel somewhere new.</summary>
    private const string SmtpPasswordNeeded =
        "The host, port, username or SSL setting differs from what is saved, so the saved password is not sent there. Give the password to use these settings.";

    private const string GraphSecretNeeded =
        "The directory or client id differs from what is saved, so the saved secret is not sent there. Give the client secret to use these settings.";

    // Lengths nobody's real settings reach, so a body cannot be used to fill the table.
    private const int MaxHostLength = 253;
    private const int MaxFieldLength = 320;
    private const int MaxSecretLength = 4096;

    private bool InstallationHasMailServer => !string.IsNullOrWhiteSpace(configuration["Smtp:Host"]);

    // ── Reading ──

    public async Task<NotificationProvidersView> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        // Both of the tenant's providers, as the page shows them, and whether e-mail has somewhere
        // to go without the tenant's own mail server.

        NotificationProviderConfig? smtp = await providers.GetAsync(tenantId, NotificationProviderType.Smtp, ct);
        NotificationProviderConfig? teams = await providers.GetAsync(tenantId, NotificationProviderType.MsTeamsGraph, ct);

        return new NotificationProvidersView(
            smtp is null ? null : SmtpView(smtp),
            teams is null ? null : TeamsView(teams),
            InstallationHasMailServer);
    }

    // ── The mail server ──

    public async Task<IncidentChange<SmtpProviderView>> SaveSmtpAsync(
        Guid tenantId, SmtpProviderSettings settings, string actor, CancellationToken ct = default)
    {
        // First the settings are made whole, the way the page's form makes them: the saved
        // password filled in where one was left out and may be, or a refusal saying why not.

        NotificationProviderConfig? stored = await providers.GetAsync(tenantId, NotificationProviderType.Smtp, ct);
        (string? configJson, string? problem) = SmtpConfiguration(settings, stored);

        if (configJson is null)
        {
            return new(IncidentOutcome.Invalid, problem, null);
        }

        // Saving checks the mail server may be connected to, and refuses one that may not; that
        // refusal is the caller's input being wrong, so it is answered as such.
        bool enabled = settings.IsEnabled ?? stored?.IsEnabled ?? true;

        try
        {
            await providers.SaveAsync(tenantId, NotificationProviderType.Smtp, configJson, enabled, actor, ct);
        }
        catch (InvalidOperationException refused)
        {
            return new(IncidentOutcome.Invalid, refused.Message, null);
        }

        NotificationProviderConfig saved = (await providers.GetAsync(tenantId, NotificationProviderType.Smtp, ct))!;

        return new(IncidentOutcome.Done, null, SmtpView(saved));
    }

    public async Task<IncidentChange<ProviderTestView>> TestSmtpAsync(
        Guid tenantId, SmtpProviderSettings settings, string? recipient, CancellationToken ct = default)
    {
        // A test sends one real e-mail, so it needs somebody real to send it to.
        if (string.IsNullOrWhiteSpace(recipient) || !MailboxAddress.TryParse(recipient.Trim(), out _))
        {
            return new(IncidentOutcome.Invalid, "A test needs a recipient: a valid e-mail address to send it to.", null);
        }

        NotificationProviderConfig? stored = await providers.GetAsync(tenantId, NotificationProviderType.Smtp, ct);
        (string? configJson, string? problem) = SmtpConfiguration(settings, stored);

        if (configJson is null)
        {
            return new(IncidentOutcome.Invalid, problem, null);
        }

        // A mail server the platform may not connect to is refused here, before anything is
        // dialled, rather than reported as a failed test: what a connection attempt would have
        // said is exactly what a probe of the inside of the platform wants to read.
        string? refusal = await SmtpDestination.RefusalAsync(settings.Host, configuration, ct);

        if (refusal is not null)
        {
            return new(IncidentOutcome.Invalid, refusal, null);
        }

        // What the server answered is the test's result, either way. Its words are the server's,
        // never the settings', so the password cannot come back in them.
        try
        {
            await providers.TestSmtpAsync(configJson, recipient.Trim(), ct);
            return new(IncidentOutcome.Done, null, new ProviderTestView(true, null));
        }
        catch (Exception failed) when (failed is not OperationCanceledException)
        {
            return new(IncidentOutcome.Done, null, new ProviderTestView(false, failed.Message));
        }
    }

    public async Task<IncidentChange<SmtpRemovedView>> DeleteSmtpAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (await providers.GetAsync(tenantId, NotificationProviderType.Smtp, ct) is null)
        {
            return IncidentChange<SmtpRemovedView>.NotFound;
        }

        await providers.DeleteAsync(tenantId, NotificationProviderType.Smtp, ct);

        // The answer says what the page's warning says: whether e-mail now goes out through the
        // installation's own server, or stops.
        return new(IncidentOutcome.Done, null, new SmtpRemovedView(InstallationHasMailServer));
    }

    /// <summary>
    /// The settings as the JSON the sender reads, with the saved password filled in where it may
    /// be; or why they cannot be saved or tested as they stand.
    /// </summary>
    private static (string? ConfigJson, string? Problem) SmtpConfiguration(
        SmtpProviderSettings settings, NotificationProviderConfig? stored)
    {
        string host = settings.Host?.Trim() ?? "";
        int port = settings.Port ?? 587;
        string from = settings.From?.Trim() ?? "";
        string username = settings.Username?.Trim() ?? "";
        bool enableSsl = settings.EnableSsl ?? true;

        if (host.Length == 0)
        {
            return (null, "A mail server needs a host.");
        }

        if (host.Length > MaxHostLength)
        {
            return (null, $"The host is at most {MaxHostLength} characters.");
        }

        if (port is < 1 or > 65535)
        {
            return (null, "The port is a number from 1 to 65535.");
        }

        // The sender parses the from address on every alert; one it cannot parse would fail them all.
        if (from.Length > MaxFieldLength || (from.Length > 0 && !MailboxAddress.TryParse(from, out _)))
        {
            return (null, "The from address must be a valid e-mail address.");
        }

        if (username.Length > MaxFieldLength)
        {
            return (null, $"The username is at most {MaxFieldLength} characters.");
        }

        if (settings.Password is { Length: > MaxSecretLength })
        {
            return (null, $"The password is at most {MaxSecretLength} characters.");
        }

        // A password left out keeps the saved one, but only for the server it was saved for.
        string? password = string.IsNullOrEmpty(settings.Password)
            ? NotificationProviderConfigService.StoredSmtpPasswordFor(stored, host, port, username, enableSsl)
            : settings.Password;

        if (password is null)
        {
            return (null, SmtpPasswordNeeded);
        }

        string configJson = JsonSerializer.Serialize(new
        {
            host,
            port,
            from,
            username,
            password,
            enableSsl,
        });

        return (configJson, null);
    }

    // ── The Graph registration ──

    public async Task<IncidentChange<TeamsGraphProviderView>> SaveTeamsGraphAsync(
        Guid tenantId, TeamsGraphProviderSettings settings, string actor, CancellationToken ct = default)
    {
        NotificationProviderConfig? stored = await providers.GetAsync(tenantId, NotificationProviderType.MsTeamsGraph, ct);
        (string? configJson, string? problem) = GraphConfiguration(settings, stored);

        if (configJson is null)
        {
            return new(IncidentOutcome.Invalid, problem, null);
        }

        bool enabled = settings.IsEnabled ?? stored?.IsEnabled ?? true;
        await providers.SaveAsync(tenantId, NotificationProviderType.MsTeamsGraph, configJson, enabled, actor, ct);

        NotificationProviderConfig saved = (await providers.GetAsync(tenantId, NotificationProviderType.MsTeamsGraph, ct))!;

        return new(IncidentOutcome.Done, null, TeamsView(saved));
    }

    public async Task<IncidentChange<ProviderTestView>> TestTeamsGraphAsync(
        Guid tenantId, TeamsGraphProviderSettings settings, CancellationToken ct = default)
    {
        NotificationProviderConfig? stored = await providers.GetAsync(tenantId, NotificationProviderType.MsTeamsGraph, ct);
        (string? configJson, string? problem) = GraphConfiguration(settings, stored);

        if (configJson is null)
        {
            return new(IncidentOutcome.Invalid, problem, null);
        }

        // What Entra ID answered is the test's result, either way. It names the directory and the
        // app, which the caller gave; it never repeats the secret.
        try
        {
            await providers.TestMsTeamsGraphAsync(configJson, ct);
            return new(IncidentOutcome.Done, null, new ProviderTestView(true, null));
        }
        catch (Exception failed) when (failed is not OperationCanceledException)
        {
            return new(IncidentOutcome.Done, null, new ProviderTestView(false, failed.Message));
        }
    }

    public async Task<IncidentChange> DeleteTeamsGraphAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (await providers.GetAsync(tenantId, NotificationProviderType.MsTeamsGraph, ct) is null)
        {
            return new(IncidentOutcome.NotFound, null);
        }

        await providers.DeleteAsync(tenantId, NotificationProviderType.MsTeamsGraph, ct);

        return IncidentChange.Done;
    }

    /// <summary>
    /// The registration as the JSON the sender reads, with the saved secret filled in where it may
    /// be; or why it cannot be saved or tested as it stands.
    /// </summary>
    private static (string? ConfigJson, string? Problem) GraphConfiguration(
        TeamsGraphProviderSettings settings, NotificationProviderConfig? stored)
    {
        string directory = settings.DirectoryId?.Trim() ?? "";
        string clientId = settings.ClientId?.Trim() ?? "";

        // The directory is written into the token request's address
        // (login.microsoftonline.com/{directory}/oauth2/v2.0/token), so it may only be what a
        // directory is called: its id, or a domain name. Anything else could steer the request
        // to another path on the sign-in host.
        if (!IsDirectory(directory))
        {
            return (null, "The directory id must be the Entra ID directory's id (a GUID) or its domain name.");
        }

        if (!Guid.TryParse(clientId, out _))
        {
            return (null, "The client id must be the app registration's application (client) id, a GUID.");
        }

        if (settings.ClientSecret is { Length: > MaxSecretLength })
        {
            return (null, $"The client secret is at most {MaxSecretLength} characters.");
        }

        // A secret left out keeps the saved one, but only for the registration it was saved for.
        string? secret = string.IsNullOrEmpty(settings.ClientSecret)
            ? NotificationProviderConfigService.StoredGraphSecretFor(stored, directory, clientId)
            : settings.ClientSecret;

        if (secret is null)
        {
            return (null, GraphSecretNeeded);
        }

        if (secret.Length == 0)
        {
            return (null, "A registration needs its client secret.");
        }

        string configJson = JsonSerializer.Serialize(new
        {
            tenantId = directory,
            clientId,
            clientSecret = secret,
        });

        return (configJson, null);
    }

    private static bool IsDirectory(string directory)
    {
        if (Guid.TryParse(directory, out _))
        {
            return true;
        }

        // A domain name: letters, digits, hyphens and dots, with a dot in it.
        return directory.Length is > 0 and <= MaxHostLength
            && directory.Contains('.')
            && Uri.CheckHostName(directory) == UriHostNameType.Dns
            && directory.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
    }

    // ── Views ──

    private static SmtpProviderView SmtpView(NotificationProviderConfig config)
    {
        using JsonDocument doc = JsonDocument.Parse(config.ConfigurationJson);
        JsonElement root = doc.RootElement;

        return new SmtpProviderView(
            Host: Text(root, "host") ?? "",
            Port: root.TryGetProperty("port", out JsonElement port) ? port.GetInt32() : 587,
            From: Blank(Text(root, "from")),
            Username: Blank(Text(root, "username")),
            EnableSsl: !root.TryGetProperty("enableSsl", out JsonElement ssl) || ssl.GetBoolean(),
            HasPassword: !string.IsNullOrEmpty(Text(root, "password")),
            IsEnabled: config.IsEnabled,
            UpdatedAt: config.UpdatedAt);
    }

    private static TeamsGraphProviderView TeamsView(NotificationProviderConfig config)
    {
        using JsonDocument doc = JsonDocument.Parse(config.ConfigurationJson);
        JsonElement root = doc.RootElement;

        return new TeamsGraphProviderView(
            DirectoryId: Text(root, "tenantId") ?? "",
            ClientId: Text(root, "clientId") ?? "",
            HasClientSecret: !string.IsNullOrEmpty(Text(root, "clientSecret")),
            IsEnabled: config.IsEnabled,
            UpdatedAt: config.UpdatedAt);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
