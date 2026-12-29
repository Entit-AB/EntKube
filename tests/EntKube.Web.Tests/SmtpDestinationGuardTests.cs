using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Outbound;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's mail server is somewhere the platform connects to on the tenant's say-so, so it is
/// held to the same rule as a webhook address: not the platform's own loopback, not the cloud's
/// metadata service, not the private networks the management plane happens to sit on.
///
/// <para>The story: ENTIT keeps its own mail server for alert e-mail. Anyone who may edit the
/// tenant's notification providers types a host and a port and presses Test, and the platform
/// opens a connection there and reports how it went. Pointed at 169.254.169.254, or at another
/// tenant's database on 10.0.0.5:5432, that is a probe of the inside of the platform with the
/// answer read back on screen, and every saved setting did the same again on each alert. Webhooks
/// were already refused those destinations; the mail server was not.</para>
///
/// <para>Two exceptions, both decided by whoever runs the installation, never by the tenant: the
/// installation's own relay (<c>Smtp:Host</c>) is always allowed, because it is where alert mail
/// goes anyway; and <c>Notifications:AllowPrivateWebhookTargets</c>, which already lets private
/// webhook receivers through, lets private mail servers through as well.</para>
/// </summary>
public class SmtpDestinationGuardTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly TestDbContextFactory factory;
    private readonly Guid tenantId = Guid.NewGuid();

    public SmtpDestinationGuardTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
        db.SaveChanges();

        factory = new TestDbContextFactory(connection);
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private static IConfiguration Installation(string? relay = null, bool allowPrivate = false) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Smtp:Host"] = relay,
                ["Notifications:AllowPrivateWebhookTargets"] = allowPrivate ? "true" : "false",
            })
            .Build();

    private static string Smtp(string host, int port = 587) => JsonSerializer.Serialize(new
    {
        host,
        port,
        from = "alerts@entit.test",
        username = "alerts",
        password = "s3cret-smtp",
        enableSsl = true,
    });

    // ───────────────────────────── the host check ─────────────────────────────

    [Theory]
    [InlineData("127.0.0.1", "loopback")]
    [InlineData("169.254.169.254", "link-local")]
    [InlineData("10.0.0.5", "private")]
    [InlineData("::ffff:169.254.169.254", "link-local")]
    [InlineData("mail.example.com/../internal", "not a host name")]
    [InlineData("alerts@10.0.0.5", "not a host name")]
    [InlineData("", "No mail server")]
    public async Task A_host_inside_the_platform_or_not_a_host_at_all_is_refused(string host, string why)
    {
        OutboundUrlVerdict verdict = await OutboundUrlGuard.ValidateHostAsync(host, allowPrivateTargets: false);

        verdict.IsAllowed.Should().BeFalse();
        verdict.Reason.Should().Contain(why);
    }

    [Fact]
    public async Task A_public_address_is_allowed()
    {
        OutboundUrlVerdict verdict = await OutboundUrlGuard.ValidateHostAsync("8.8.8.8", allowPrivateTargets: false);

        verdict.IsAllowed.Should().BeTrue();
    }

    [Fact]
    public async Task An_installation_that_allows_private_targets_lets_a_private_host_through()
    {
        OutboundUrlVerdict verdict = await OutboundUrlGuard.ValidateHostAsync("10.0.0.5", allowPrivateTargets: true);

        verdict.IsAllowed.Should().BeTrue();
    }

    // ───────────────────────────── the rule for mail servers ─────────────────────────────

    [Fact]
    public async Task The_installations_own_relay_is_allowed_even_on_a_private_address()
    {
        // The relay the installation sends alert mail through sits in the cluster, on a private
        // address. A tenant naming it is naming where its mail would go anyway.
        string? refusal = await SmtpDestination.RefusalAsync("Relay.Mail.svc", Installation(relay: "relay.mail.svc"));

        refusal.Should().BeNull();
    }

    [Fact]
    public async Task Any_other_private_host_is_refused_with_the_reason()
    {
        string? refusal = await SmtpDestination.RefusalAsync("10.0.0.5", Installation(relay: "relay.mail.svc"));

        refusal.Should().StartWith("The mail server was refused:").And.Contain("private");
    }

    [Fact]
    public async Task The_installation_switch_for_private_receivers_covers_mail_servers_too()
    {
        string? refusal = await SmtpDestination.RefusalAsync("10.0.0.5", Installation(allowPrivate: true));

        refusal.Should().BeNull();
    }

    // ───────────────────────────── where it is applied ─────────────────────────────

    [Fact]
    public async Task Test_refuses_before_connecting()
    {
        NotificationProviderConfigService providers = new(factory, Installation());

        Func<Task> test = () => providers.TestSmtpAsync(Smtp("169.254.169.254", 80), "ops@entit.test");

        // Refused by the rule, not by a failed connection: the message is the reason, and no
        // connection is opened to find out what is listening there.
        (await test.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("refused").And.Contain("link-local");
    }

    [Fact]
    public async Task Saving_refuses_and_stores_nothing()
    {
        NotificationProviderConfigService providers = new(factory, Installation());

        Func<Task> save = () => providers.SaveAsync(
            tenantId, NotificationProviderType.Smtp, Smtp("10.0.0.5", 5432), true, "user-1");

        (await save.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("refused");

        (await providers.GetAsync(tenantId, NotificationProviderType.Smtp)).Should().BeNull(
            "a refused mail server must not be saved, or every alert would connect there instead");
    }

    [Fact]
    public async Task A_delivery_through_a_saved_private_server_is_refused_with_the_reason()
    {
        // A setting saved before this rule existed is still in the database. Its next alert must
        // not open the connection either.
        db.Set<NotificationProviderConfig>().Add(new NotificationProviderConfig
        {
            TenantId = tenantId, ProviderType = NotificationProviderType.Smtp,
            ConfigurationJson = Smtp("127.0.0.1", 1), IsEnabled = true,
        });

        NotificationChannel channel = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = "ops-mail", Type = NotificationChannelType.Email,
            ConfigurationJson = "{\"to\":\"ops@entit.test\"}",
        };
        db.Set<NotificationChannel>().Add(channel);
        db.SaveChanges();

        NotificationService sender = new(
            Mock.Of<IHttpClientFactory>(), factory, Installation(), NullLogger<NotificationService>.Instance);

        Func<Task> test = () => sender.SendTestAsync(channel);

        (await test.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("refused").And.Contain("loopback");
    }
}
