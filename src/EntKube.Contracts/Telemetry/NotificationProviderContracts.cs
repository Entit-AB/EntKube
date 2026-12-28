namespace EntKube.Contracts.Telemetry;

// The Notification Providers page, for a caller that has no page.
//
// A provider is how the tenant's alerts leave by e-mail or by Microsoft Teams: the tenant's own
// mail server, and the Microsoft Graph app registration Teams channels post through. Each holds a
// secret, a mail password or a client secret, which is given when the provider is saved and never
// read back; a saved secret is reused only for the server or registration it was saved for, the
// same rule the page keeps. Changes answer with IncidentChange, in the same words as the channel
// and alert-rule routes.

/// <summary>
/// The tenant's two providers as the page shows them, and whether the installation has a mail
/// server of its own that the tenant's e-mail falls back to when theirs is absent or off.
/// </summary>
/// <param name="Smtp">The tenant's mail server, or null when it has none.</param>
/// <param name="TeamsGraph">The tenant's Microsoft Graph registration, or null when it has none.</param>
/// <param name="InstallationHasMailServer">
/// True when e-mail goes out through the installation's own mail server while the tenant's is
/// absent or switched off; false when it then stops.
/// </param>
public sealed record NotificationProvidersView(
    SmtpProviderView? Smtp,
    TeamsGraphProviderView? TeamsGraph,
    bool InstallationHasMailServer);

/// <summary>The tenant's mail server. Never its password.</summary>
/// <param name="HasPassword">A password is saved. The password itself is never answered.</param>
public sealed record SmtpProviderView(
    string Host,
    int Port,
    string? From,
    string? Username,
    bool EnableSsl,
    bool HasPassword,
    bool IsEnabled,
    DateTime UpdatedAt);

/// <summary>The tenant's Microsoft Graph registration. Never its client secret.</summary>
/// <param name="DirectoryId">The Entra ID directory (tenant) the registration lives in.</param>
/// <param name="HasClientSecret">A client secret is saved. The secret itself is never answered.</param>
public sealed record TeamsGraphProviderView(
    string DirectoryId,
    string ClientId,
    bool HasClientSecret,
    bool IsEnabled,
    DateTime UpdatedAt);

/// <summary>
/// A mail server as it should be, as the page's form sends it. A password left out keeps the saved
/// one, but only while the host, port, username and SSL setting are those it was saved for.
/// </summary>
/// <param name="Port">587 when not given.</param>
/// <param name="EnableSsl">True when not given.</param>
/// <param name="IsEnabled">As it is when not given; on for a new one.</param>
public sealed record SmtpProviderSettings(
    string? Host,
    int? Port,
    string? From,
    string? Username,
    string? Password,
    bool? EnableSsl,
    bool? IsEnabled);

/// <summary>
/// A Microsoft Graph registration as it should be. A client secret left out keeps the saved one,
/// but only while the directory and client id are those it was saved for.
/// </summary>
/// <param name="IsEnabled">As it is when not given; on for a new one.</param>
public sealed record TeamsGraphProviderSettings(
    string? DirectoryId,
    string? ClientId,
    string? ClientSecret,
    bool? IsEnabled);

/// <summary>What came of a test: whether it worked, and when it did not, why.</summary>
public sealed record ProviderTestView(bool Succeeded, string? Problem);

/// <summary>Where the tenant's e-mail goes now that its mail server is removed.</summary>
/// <param name="FallsBackToInstallation">
/// True when it goes out through the installation's own mail server, from its address; false when
/// e-mail channels stop delivering until a mail server is set up again.
/// </param>
public sealed record SmtpRemovedView(bool FallsBackToInstallation);

/// <summary>The tenant's notification providers, for a caller that has no page.</summary>
public interface INotificationProviderOperations
{
    Task<NotificationProvidersView> GetAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Saves the tenant's mail server. Refused for one the platform may not connect to.</summary>
    Task<IncidentChange<SmtpProviderView>> SaveSmtpAsync(
        Guid tenantId, SmtpProviderSettings settings, string actor, CancellationToken ct = default);

    /// <summary>Sends one real e-mail to <paramref name="recipient"/> through these settings.</summary>
    Task<IncidentChange<ProviderTestView>> TestSmtpAsync(
        Guid tenantId, SmtpProviderSettings settings, string? recipient, CancellationToken ct = default);

    Task<IncidentChange<SmtpRemovedView>> DeleteSmtpAsync(Guid tenantId, CancellationToken ct = default);

    Task<IncidentChange<TeamsGraphProviderView>> SaveTeamsGraphAsync(
        Guid tenantId, TeamsGraphProviderSettings settings, string actor, CancellationToken ct = default);

    /// <summary>Asks Entra ID for a token with these settings, which is all a Teams post needs first.</summary>
    Task<IncidentChange<ProviderTestView>> TestTeamsGraphAsync(
        Guid tenantId, TeamsGraphProviderSettings settings, CancellationToken ct = default);

    Task<IncidentChange> DeleteTeamsGraphAsync(Guid tenantId, CancellationToken ct = default);
}
