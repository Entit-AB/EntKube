namespace EntKube.Web.Data;

public enum NotificationProviderType { Smtp, MsTeamsGraph }

/// <summary>
/// How one tenant reaches the outside world to deliver a notification — the SMTP server
/// it sends through, or the Microsoft Graph app registration it posts to Teams with.
///
/// <para><b>Per tenant, not per installation.</b> These rows hold credentials for someone
/// else's mail server and someone else's Entra directory. One tenant's Graph client secret
/// is not a thing another tenant may send with, and a single shared SMTP relay cannot be
/// authorised to send as every tenant's domain — SPF and DKIM are published per domain, so
/// a shared relay is precisely the configuration that gets the mail junked.</para>
/// </summary>
public class NotificationProviderConfig
{
    public Guid Id { get; set; }

    /// <summary>
    /// Owning tenant. Unique together with <see cref="ProviderType"/>: a tenant configures
    /// each provider at most once.
    /// </summary>
    public Guid TenantId { get; set; }

    public NotificationProviderType ProviderType { get; set; }
    public required string ConfigurationJson { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? UpdatedByUserId { get; set; }

    public Tenant Tenant { get; set; } = null!;

    /// <summary>
    /// What happens to the tenant's e-mail alerts without its own mail server, said before
    /// anyone removes it.
    ///
    /// <para>There are two answers, and which is true is the installation's to decide, not the
    /// tenant's. An installation with a mail server of its own (the <c>Smtp:</c> settings) sends
    /// the tenant's alert mail through that instead. Its name is deliberately left out: it
    /// belongs to the operator. An installation without one has nowhere to send, and the
    /// tenant's e-mail channels go quiet.</para>
    /// </summary>
    /// <param name="installationHasMailServer">Whether the installation's own mail server is set up.</param>
    public static string SmtpRemovalQuestion(bool installationHasMailServer)
    {
        if (installationHasMailServer)
        {
            return "Remove the SMTP / Email provider configuration? Email notification channels will "
                + "then send through the installation's own mail server, from its address, not this tenant's.";
        }

        return "Remove the SMTP / Email provider configuration? Email notification channels will stop "
            + "delivering until it is reconfigured.";
    }

    /// <summary>
    /// What a switched-off mail server means for the tenant's e-mail alerts, or null when it
    /// means what it says. Same two answers as <see cref="SmtpRemovalQuestion"/>: off is
    /// treated exactly like absent when mail is sent.
    /// </summary>
    /// <param name="installationHasMailServer">Whether the installation's own mail server is set up.</param>
    public static string? SmtpSwitchedOffNote(bool installationHasMailServer)
    {
        if (installationHasMailServer)
        {
            return "While this is off, e-mail goes out through the installation's own mail server, not this one.";
        }

        return null;
    }
}
