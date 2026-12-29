using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EntKube.Web.Tests;

/// <summary>
/// The tenant's notification providers through the API: its own mail server and the Microsoft
/// Graph registration Teams channels post through, saved, tested and removed the way the
/// Notification Providers page does it.
///
/// <para>The story: ENTIT sends alert e-mail through its own mail server, with a password, and
/// posts to Teams through a Graph app registration, with a client secret. Another tenant has a
/// mail server of its own. An agent reads ENTIT's providers, changes them, tests them and removes
/// them. Neither secret is ever answered; a saved one is reused only for the server or the
/// registration it was saved for, so an agent cannot point the saved password at a server of its
/// own choosing; and a mail server the platform may not connect to is refused before anything is
/// stored or dialled.</para>
/// </summary>
public sealed class NotificationProviderOperationsTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly TestDbContextFactory factory;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid strangerTenantId = Guid.NewGuid();

    private const string Password = "s3cret-smtp-pw";
    private const string ClientSecret = "s3cret-graph-cs";
    private const string Directory = "11111111-1111-1111-1111-111111111111";
    private const string ClientId = "22222222-2222-2222-2222-222222222222";

    public NotificationProviderOperationsTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        factory = new TestDbContextFactory(connection);

        db.Tenants.AddRange(
            new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" },
            new Tenant { Id = strangerTenantId, Name = "Stranger", Slug = $"stranger-{strangerTenantId:N}" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
    }

    private static IConfiguration Installation(string? relay = null, bool allowPrivate = false) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Smtp:Host"] = relay,
                ["Notifications:AllowPrivateWebhookTargets"] = allowPrivate ? "true" : "false",
            })
            .Build();

    private NotificationProviderOperationsApi Api(IConfiguration? installation = null)
    {
        IConfiguration config = installation ?? Installation();
        return new NotificationProviderOperationsApi(new NotificationProviderConfigService(factory, config), config);
    }

    private void SeedSmtp(Guid tenant, string host = "8.8.8.8", bool enabled = true)
    {
        db.Set<NotificationProviderConfig>().Add(new NotificationProviderConfig
        {
            TenantId = tenant,
            ProviderType = NotificationProviderType.Smtp,
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                host, port = 587, from = "alerts@entit.test", username = "alerts", password = Password, enableSsl = true,
            }),
            IsEnabled = enabled,
        });
        db.SaveChanges();
    }

    private void SeedTeams(Guid tenant)
    {
        db.Set<NotificationProviderConfig>().Add(new NotificationProviderConfig
        {
            TenantId = tenant,
            ProviderType = NotificationProviderType.MsTeamsGraph,
            ConfigurationJson = JsonSerializer.Serialize(new { tenantId = Directory, clientId = ClientId, clientSecret = ClientSecret }),
            IsEnabled = true,
        });
        db.SaveChanges();
    }

    private JsonElement Stored(NotificationProviderType type)
    {
        using ApplicationDbContext read = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        NotificationProviderConfig row = read.Set<NotificationProviderConfig>().AsNoTracking()
            .Single(c => c.TenantId == tenantId && c.ProviderType == type);

        return JsonDocument.Parse(row.ConfigurationJson).RootElement.Clone();
    }

    private bool HasRow(NotificationProviderType type)
    {
        using ApplicationDbContext read = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        return read.Set<NotificationProviderConfig>().Any(c => c.TenantId == tenantId && c.ProviderType == type);
    }

    private static SmtpProviderSettings Smtp(
        string? host = "8.8.8.8", int? port = 587, string? from = "alerts@entit.test", string? username = "alerts",
        string? password = null, bool? enableSsl = true, bool? enabled = null) =>
        new(host, port, from, username, password, enableSsl, enabled);

    // ───────────────────────────── reading ─────────────────────────────

    [Fact]
    public async Task Reading_answers_both_providers_without_either_secret()
    {
        SeedSmtp(tenantId);
        SeedTeams(tenantId);

        NotificationProvidersView view = await Api().GetAsync(tenantId);

        view.Smtp.Should().BeEquivalentTo(new
        {
            Host = "8.8.8.8", Port = 587, From = "alerts@entit.test", Username = "alerts", EnableSsl = true,
            HasPassword = true, IsEnabled = true,
        });
        view.TeamsGraph.Should().BeEquivalentTo(new { DirectoryId = Directory, ClientId, HasClientSecret = true, IsEnabled = true });

        string answered = JsonSerializer.Serialize(view);
        answered.Should().NotContain(Password).And.NotContain(ClientSecret);
    }

    [Fact]
    public async Task Another_tenants_providers_are_not_this_tenants()
    {
        SeedSmtp(strangerTenantId);

        NotificationProvidersView view = await Api(Installation(relay: "relay.mail.svc")).GetAsync(tenantId);

        view.Smtp.Should().BeNull();
        view.TeamsGraph.Should().BeNull();
        view.InstallationHasMailServer.Should().BeTrue();
    }

    // ───────────────────────────── the mail server ─────────────────────────────

    [Fact]
    public async Task A_new_mail_server_is_stored_in_the_shape_the_sender_reads()
    {
        IncidentChange<SmtpProviderView> saved = await Api().SaveSmtpAsync(tenantId, Smtp(password: Password), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Done);
        saved.Value!.HasPassword.Should().BeTrue();
        saved.Value.IsEnabled.Should().BeTrue("a new mail server is switched on unless asked otherwise");

        JsonElement stored = Stored(NotificationProviderType.Smtp);
        stored.GetProperty("host").GetString().Should().Be("8.8.8.8");
        stored.GetProperty("port").GetInt32().Should().Be(587);
        stored.GetProperty("from").GetString().Should().Be("alerts@entit.test");
        stored.GetProperty("username").GetString().Should().Be("alerts");
        stored.GetProperty("password").GetString().Should().Be(Password);
        stored.GetProperty("enableSsl").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Leaving_the_password_out_keeps_it_for_the_same_server()
    {
        SeedSmtp(tenantId);

        IncidentChange<SmtpProviderView> saved = await Api().SaveSmtpAsync(
            tenantId, Smtp(from: "noc@entit.test"), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Done);
        Stored(NotificationProviderType.Smtp).GetProperty("password").GetString().Should().Be(Password);
        Stored(NotificationProviderType.Smtp).GetProperty("from").GetString().Should().Be("noc@entit.test");
    }

    [Theory]
    [InlineData("1.1.1.1", 587, "alerts", true)]
    [InlineData("8.8.8.8", 25, "alerts", true)]
    [InlineData("8.8.8.8", 587, "someone-else", true)]
    [InlineData("8.8.8.8", 587, "alerts", false)]
    public async Task Leaving_the_password_out_for_another_server_is_refused(string host, int port, string username, bool ssl)
    {
        // Otherwise an agent could point the saved password at a server of its own, with SSL off,
        // and read it off the wire.
        SeedSmtp(tenantId);

        IncidentChange<SmtpProviderView> saved = await Api().SaveSmtpAsync(
            tenantId, Smtp(host: host, port: port, username: username, enableSsl: ssl), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Invalid);
        saved.Refusal.Should().Contain("password");
        Stored(NotificationProviderType.Smtp).GetProperty("host").GetString().Should().Be("8.8.8.8");
    }

    [Theory]
    [InlineData(null, 587, "alerts@entit.test", "host")]
    [InlineData("  ", 587, "alerts@entit.test", "host")]
    [InlineData("8.8.8.8", 0, "alerts@entit.test", "port")]
    [InlineData("8.8.8.8", 65536, "alerts@entit.test", "port")]
    [InlineData("8.8.8.8", 587, "not an address", "from")]
    public async Task A_mail_server_the_form_would_not_send_is_refused(string? host, int port, string from, string about)
    {
        IncidentChange<SmtpProviderView> saved = await Api().SaveSmtpAsync(
            tenantId, Smtp(host: host, port: port, from: from, password: Password), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Invalid);
        saved.Refusal.Should().ContainEquivalentOf(about);
        HasRow(NotificationProviderType.Smtp).Should().BeFalse();
    }

    [Fact]
    public async Task A_mail_server_inside_the_platform_is_refused_and_nothing_is_stored()
    {
        IncidentChange<SmtpProviderView> saved = await Api().SaveSmtpAsync(
            tenantId, Smtp(host: "169.254.169.254", password: Password), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Invalid);
        saved.Refusal.Should().Contain("refused").And.Contain("link-local");
        HasRow(NotificationProviderType.Smtp).Should().BeFalse();
    }

    [Fact]
    public async Task The_installations_relay_may_be_named()
    {
        IncidentChange<SmtpProviderView> saved = await Api(Installation(relay: "10.20.0.7")).SaveSmtpAsync(
            tenantId, Smtp(host: "10.20.0.7", password: Password), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Done);
    }

    [Fact]
    public async Task Saving_without_saying_whether_it_is_on_keeps_it_as_it_is()
    {
        SeedSmtp(tenantId, enabled: false);

        IncidentChange<SmtpProviderView> saved = await Api().SaveSmtpAsync(tenantId, Smtp(), "api-token:bot");

        saved.Value!.IsEnabled.Should().BeFalse("switching the tenant's mail server back on is a decision, not a default");
    }

    [Fact]
    public async Task Removing_the_mail_server_says_where_e_mail_goes_now()
    {
        SeedSmtp(tenantId);

        IncidentChange<SmtpRemovedView> removed = await Api(Installation(relay: "relay.mail.svc")).DeleteSmtpAsync(tenantId);

        removed.Outcome.Should().Be(IncidentOutcome.Done);
        removed.Value!.FallsBackToInstallation.Should().BeTrue();
        HasRow(NotificationProviderType.Smtp).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_the_mail_server_of_an_installation_with_none_says_e_mail_stops()
    {
        SeedSmtp(tenantId);

        IncidentChange<SmtpRemovedView> removed = await Api().DeleteSmtpAsync(tenantId);

        removed.Value!.FallsBackToInstallation.Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_mail_server_the_tenant_does_not_have_is_not_found()
    {
        SeedSmtp(strangerTenantId);

        IncidentChange<SmtpRemovedView> removed = await Api().DeleteSmtpAsync(tenantId);

        removed.Outcome.Should().Be(IncidentOutcome.NotFound);
    }

    // ───────────────────────────── testing the mail server ─────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("not an address")]
    public async Task A_test_needs_someone_to_write_to(string? recipient)
    {
        IncidentChange<ProviderTestView> tested = await Api().TestSmtpAsync(tenantId, Smtp(password: Password), recipient);

        tested.Outcome.Should().Be(IncidentOutcome.Invalid);
        tested.Refusal.Should().Contain("recipient");
    }

    [Fact]
    public async Task A_test_of_a_server_inside_the_platform_is_refused_before_anything_is_dialled()
    {
        IncidentChange<ProviderTestView> tested = await Api().TestSmtpAsync(
            tenantId, Smtp(host: "169.254.169.254", port: 80, password: Password), "ops@entit.test");

        tested.Outcome.Should().Be(IncidentOutcome.Invalid);
        tested.Refusal.Should().Contain("refused");
    }

    [Fact]
    public async Task A_test_with_the_saved_password_for_another_server_is_refused()
    {
        SeedSmtp(tenantId);

        IncidentChange<ProviderTestView> tested = await Api().TestSmtpAsync(
            tenantId, Smtp(host: "1.1.1.1"), "ops@entit.test");

        tested.Outcome.Should().Be(IncidentOutcome.Invalid);
        tested.Refusal.Should().Contain("password");
    }

    [Fact]
    public async Task A_test_the_server_takes_succeeds()
    {
        using FakeMailServer server = FakeMailServer.Start(refuseRecipients: false);

        IncidentChange<ProviderTestView> tested = await Api(Installation(allowPrivate: true)).TestSmtpAsync(
            tenantId, Smtp(host: "127.0.0.1", port: server.Port, username: "", enableSsl: false), "ops@entit.test");

        tested.Outcome.Should().Be(IncidentOutcome.Done);
        tested.Value.Should().Be(new ProviderTestView(true, null));
        server.Recipients.Should().Equal(["ops@entit.test"]);
    }

    [Fact]
    public async Task A_test_the_server_turns_away_says_what_it_answered()
    {
        using FakeMailServer server = FakeMailServer.Start(refuseRecipients: true);

        IncidentChange<ProviderTestView> tested = await Api(Installation(allowPrivate: true)).TestSmtpAsync(
            tenantId, Smtp(host: "127.0.0.1", port: server.Port, username: "", enableSsl: false), "ops@entit.test");

        tested.Outcome.Should().Be(IncidentOutcome.Done);
        tested.Value!.Succeeded.Should().BeFalse();
        tested.Value.Problem.Should().Contain("Mailbox unavailable");
    }

    // ───────────────────────────── the Graph registration ─────────────────────────────

    [Fact]
    public async Task A_new_registration_needs_its_client_secret()
    {
        IncidentChange<TeamsGraphProviderView> saved = await Api().SaveTeamsGraphAsync(
            tenantId, new TeamsGraphProviderSettings(Directory, ClientId, null, null), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Invalid);
        saved.Refusal.Should().Contain("secret");
    }

    [Fact]
    public async Task A_new_registration_is_stored_in_the_shape_the_sender_reads()
    {
        IncidentChange<TeamsGraphProviderView> saved = await Api().SaveTeamsGraphAsync(
            tenantId, new TeamsGraphProviderSettings(Directory, ClientId, ClientSecret, null), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Done);
        saved.Value!.HasClientSecret.Should().BeTrue();

        JsonElement stored = Stored(NotificationProviderType.MsTeamsGraph);
        stored.GetProperty("tenantId").GetString().Should().Be(Directory);
        stored.GetProperty("clientId").GetString().Should().Be(ClientId);
        stored.GetProperty("clientSecret").GetString().Should().Be(ClientSecret);
    }

    [Fact]
    public async Task Leaving_the_secret_out_keeps_it_for_the_same_registration_only()
    {
        SeedTeams(tenantId);

        IncidentChange<TeamsGraphProviderView> same = await Api().SaveTeamsGraphAsync(
            tenantId, new TeamsGraphProviderSettings(Directory, ClientId, null, false), "api-token:bot");
        IncidentChange<TeamsGraphProviderView> other = await Api().SaveTeamsGraphAsync(
            tenantId, new TeamsGraphProviderSettings("33333333-3333-3333-3333-333333333333", ClientId, null, null), "api-token:bot");

        same.Outcome.Should().Be(IncidentOutcome.Done);
        same.Value!.IsEnabled.Should().BeFalse();
        other.Outcome.Should().Be(IncidentOutcome.Invalid);
        Stored(NotificationProviderType.MsTeamsGraph).GetProperty("clientSecret").GetString().Should().Be(ClientSecret);
        Stored(NotificationProviderType.MsTeamsGraph).GetProperty("tenantId").GetString().Should().Be(Directory);
    }

    [Theory]
    [InlineData("login.example.com/../evil", ClientId, "directory")]
    [InlineData("contoso.onmicrosoft.com?x=1", ClientId, "directory")]
    [InlineData("", ClientId, "directory")]
    [InlineData(Directory, "not-a-guid", "client")]
    public async Task A_registration_that_is_not_one_is_refused(string directory, string clientId, string about)
    {
        // The directory goes into the address of the token request: anything but a directory id
        // or a domain name could steer that request somewhere else on the sign-in host.
        IncidentChange<TeamsGraphProviderView> saved = await Api().SaveTeamsGraphAsync(
            tenantId, new TeamsGraphProviderSettings(directory, clientId, ClientSecret, null), "api-token:bot");
        IncidentChange<ProviderTestView> tested = await Api().TestTeamsGraphAsync(
            tenantId, new TeamsGraphProviderSettings(directory, clientId, ClientSecret, null));

        saved.Outcome.Should().Be(IncidentOutcome.Invalid);
        saved.Refusal.Should().ContainEquivalentOf(about);
        tested.Outcome.Should().Be(IncidentOutcome.Invalid);
    }

    [Fact]
    public async Task A_domain_name_is_a_directory()
    {
        IncidentChange<TeamsGraphProviderView> saved = await Api().SaveTeamsGraphAsync(
            tenantId, new TeamsGraphProviderSettings("contoso.onmicrosoft.com", ClientId, ClientSecret, null), "api-token:bot");

        saved.Outcome.Should().Be(IncidentOutcome.Done);
    }

    [Fact]
    public async Task Removing_the_registration()
    {
        SeedTeams(strangerTenantId);

        (await Api().DeleteTeamsGraphAsync(tenantId)).Outcome.Should().Be(IncidentOutcome.NotFound);

        SeedTeams(tenantId);

        (await Api().DeleteTeamsGraphAsync(tenantId)).Outcome.Should().Be(IncidentOutcome.Done);
        HasRow(NotificationProviderType.MsTeamsGraph).Should().BeFalse();
    }

    /// <summary>
    /// Just enough of a mail server to take one message, or to turn its recipient away, on a port
    /// of its own on loopback.
    /// </summary>
    private sealed class FakeMailServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly bool refuseRecipients;
        private readonly CancellationTokenSource stop = new();

        public int Port { get; }

        public List<string> Recipients { get; } = [];

        private FakeMailServer(bool refuseRecipients)
        {
            this.refuseRecipients = refuseRecipients;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public static FakeMailServer Start(bool refuseRecipients)
        {
            FakeMailServer server = new(refuseRecipients);
            _ = Task.Run(server.ServeAsync);
            return server;
        }

        private async Task ServeAsync()
        {
            try
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                using NetworkStream stream = client.GetStream();
                using StreamReader reader = new(stream, Encoding.ASCII);
                using StreamWriter writer = new(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };

                await writer.WriteLineAsync("220 fake ESMTP");

                bool inData = false;

                while (await reader.ReadLineAsync(stop.Token) is { } line)
                {
                    if (inData)
                    {
                        if (line == ".")
                        {
                            inData = false;
                            await writer.WriteLineAsync("250 queued");
                        }

                        continue;
                    }

                    string command = line.Length >= 4 ? line[..4].ToUpperInvariant() : line.ToUpperInvariant();

                    if (command is "EHLO" or "HELO")
                    {
                        await writer.WriteLineAsync("250 fake");
                    }
                    else if (command == "MAIL")
                    {
                        await writer.WriteLineAsync("250 ok");
                    }
                    else if (command == "RCPT")
                    {
                        if (refuseRecipients)
                        {
                            await writer.WriteLineAsync("550 Mailbox unavailable");
                        }
                        else
                        {
                            Recipients.Add(line[(line.IndexOf('<') + 1)..line.IndexOf('>')]);
                            await writer.WriteLineAsync("250 ok");
                        }
                    }
                    else if (command == "DATA")
                    {
                        inData = true;
                        await writer.WriteLineAsync("354 go ahead");
                    }
                    else if (command == "QUIT")
                    {
                        await writer.WriteLineAsync("221 bye");
                        break;
                    }
                    else
                    {
                        await writer.WriteLineAsync("250 ok");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            stop.Dispose();
        }
    }
}
