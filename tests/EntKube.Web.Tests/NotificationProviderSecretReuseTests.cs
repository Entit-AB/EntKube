using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The notification providers page leaves the password box empty and says "leave blank to keep
/// current". Keeping the current password is only safe when it goes back where it came from.
///
/// <para>Before this, Test and Save took the host, port, username and SSL switch the person had
/// just typed and paired them with the STORED password. Anyone allowed to press Test could point
/// the host at their own server, switch SSL off, and receive the tenant's SMTP password in clear
/// text. The same was true of the Teams client secret and a typed directory id. So the stored
/// secret is reused only when everything it authenticates against is unchanged; otherwise it has
/// to be typed again.</para>
/// </summary>
public class NotificationProviderSecretReuseTests
{
    private static NotificationProviderConfig StoredSmtp(string password = "s3cret-smtp") => new()
    {
        ProviderType = NotificationProviderType.Smtp,
        ConfigurationJson = JsonSerializer.Serialize(new
        {
            host = "mail.entit.test",
            port = 587,
            from = "alerts@entit.test",
            username = "alerts",
            password,
            enableSsl = true,
        }),
    };

    private static NotificationProviderConfig StoredTeams() => new()
    {
        ProviderType = NotificationProviderType.MsTeamsGraph,
        ConfigurationJson = JsonSerializer.Serialize(new
        {
            tenantId = "11111111-1111-1111-1111-111111111111",
            clientId = "22222222-2222-2222-2222-222222222222",
            clientSecret = "s3cret-graph",
        }),
    };

    // ───────────────────────────── SMTP ─────────────────────────────

    [Fact]
    public void The_stored_password_goes_back_to_the_server_it_was_saved_for()
    {
        string? password = NotificationProviderConfigService.StoredSmtpPasswordFor(StoredSmtp(), "mail.entit.test", 587, "alerts", enableSsl: true);

        password.Should().Be("s3cret-smtp");
    }

    [Fact]
    public void The_same_server_written_differently_is_still_the_same_server()
    {
        string? password = NotificationProviderConfigService.StoredSmtpPasswordFor(StoredSmtp(), "  MAIL.entit.test ", 587, " alerts ", enableSsl: true);

        password.Should().Be("s3cret-smtp");
    }

    [Theory]
    [InlineData("attacker.example", 587, "alerts", true)]
    [InlineData("mail.entit.test", 25, "alerts", true)]
    [InlineData("mail.entit.test", 587, "someone-else", true)]
    [InlineData("mail.entit.test", 587, "alerts", false)]
    public void A_stored_password_is_never_sent_anywhere_new(string host, int port, string username, bool enableSsl)
    {
        string? password = NotificationProviderConfigService.StoredSmtpPasswordFor(StoredSmtp(), host, port, username, enableSsl);

        password.Should().BeNull("the person has to type the password to send it to a server, user or transport it was not saved for");
    }

    [Fact]
    public void With_nothing_stored_there_is_nothing_to_keep()
    {
        NotificationProviderConfigService.StoredSmtpPasswordFor(null, "attacker.example", 25, "x", enableSsl: false).Should().BeEmpty();
        NotificationProviderConfigService.StoredSmtpPasswordFor(StoredSmtp(password: ""), "attacker.example", 25, "x", enableSsl: false).Should().BeEmpty();
    }

    // ───────────────────────────── Microsoft Graph ─────────────────────────────

    [Fact]
    public void The_stored_client_secret_goes_back_to_the_directory_and_app_it_was_saved_for()
    {
        string? secret = NotificationProviderConfigService.StoredGraphSecretFor(
            StoredTeams(), " 11111111-1111-1111-1111-111111111111 ", "22222222-2222-2222-2222-222222222222");

        secret.Should().Be("s3cret-graph");
    }

    [Theory]
    [InlineData("33333333-3333-3333-3333-333333333333", "22222222-2222-2222-2222-222222222222")]
    [InlineData("11111111-1111-1111-1111-111111111111", "44444444-4444-4444-4444-444444444444")]
    public void A_stored_client_secret_is_never_sent_to_another_directory_or_app(string directoryId, string clientId)
    {
        string? secret = NotificationProviderConfigService.StoredGraphSecretFor(StoredTeams(), directoryId, clientId);

        secret.Should().BeNull("the person has to type the secret to use it with a directory or app it was not saved for");
    }

    [Fact]
    public void With_no_graph_registration_stored_there_is_no_secret_to_keep()
    {
        NotificationProviderConfigService.StoredGraphSecretFor(null, "a", "b").Should().BeEmpty();
    }
}
