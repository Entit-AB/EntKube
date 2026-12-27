using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;

namespace EntKube.Web.Tests;

/// <summary>
/// Where a tenant's "your certificate is about to expire" notice goes when routing rules
/// catch it.
///
/// <para>The expiry scanner finds a certificate or OAuth client running out and asks
/// <see cref="NotificationService.DispatchSecretExpiryAsync"/> to tell the tenant. Routing rules
/// apply to it the way they apply to an alert: the first rule that matches decides where it
/// goes, and no match sends it to every enabled channel.</para>
///
/// <para>⚠️ A rule only gets to decide if it can deliver. A rule pointing at a channel someone
/// switched off "won", the send loop then skipped the switched-off channel, and the notice
/// reached nobody — the certificate expired unannounced. A tenant rule could also point at a
/// channel one of the tenant's customers owns, and the notice about the tenant's secret went
/// to the customer's webhook. Alert sync and re-notify already pass over a rule whose channel
/// cannot carry the message; the expiry notice now does the same.</para>
/// </summary>
public class SecretExpiryRoutingTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly NotificationService sut;

    /// <summary>Every webhook POST the service attempted, as a URL.</summary>
    private readonly List<string> posted = [];

    private readonly Guid tenant = Guid.NewGuid();

    /// <summary>The certificate that is running out: five days left, so the notice is critical.</summary>
    private readonly ExpiringSecretInfo certificate = new ExpiringSecretInfo
    {
        SecretId = Guid.NewGuid(),
        Name = "billing-tls",
        SecretType = VaultSecretType.Certificate,
        AppName = "billing",
        ExpiresAt = DateTime.UtcNow.AddDays(5),
    };

    public SecretExpiryRoutingTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        // The pretend receiving end: every webhook answers OK and is written down.

        Mock<HttpMessageHandler> handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns((HttpRequestMessage request, CancellationToken _) =>
            {
                posted.Add(request.RequestUri!.ToString());
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
            });

        Mock<IHttpClientFactory> http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler.Object));

        // The webhook hosts below are made up, so the guard that refuses private and
        // unresolvable destinations is told to let them through; it is not what is under test.

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Notifications:AllowPrivateWebhookTargets"] = "true",
            })
            .Build();

        sut = new NotificationService(
            http.Object, new TestDbContextFactory(connection), configuration,
            NullLogger<NotificationService>.Instance);

        db.Tenants.Add(new Tenant { Id = tenant, Name = "acme", Slug = $"acme-{tenant:N}" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DispatchSecretExpiryAsync_RuleChannelSwitchedOff_FallsThroughToTheNextRule()
    {
        // The first rule catches the notice but sends it to a channel someone switched off.
        // The second rule catches it too and points at a working channel.

        Guid off = AddChannel("pager-off", enabled: false);
        Guid on = AddChannel("pager-on");
        AddRule("to-the-switched-off-pager", priority: 1, channel: off);
        AddRule("to-the-working-pager", priority: 2, channel: on);

        (int notified, bool success, _) = await sut.DispatchSecretExpiryAsync(tenant, certificate, thresholdDays: 30);

        // The switched-off channel must not end the search: the notice reaches the next
        // channel that can carry it.

        posted.Should().Equal(["https://hooks.example.com/pager-on"]);
        notified.Should().Be(1);
        success.Should().BeTrue();
    }

    [Fact]
    public async Task DispatchSecretExpiryAsync_OnlyRuleChannelSwitchedOff_GoesToEveryEnabledChannel()
    {
        // The only rule that matches points at a switched-off channel, so no rule can deliver
        // the notice. It goes where an unrouted notice goes: every enabled channel.

        Guid off = AddChannel("pager-off", enabled: false);
        AddChannel("ops-teams");
        AddChannel("ops-mail");
        AddRule("to-the-switched-off-pager", priority: 1, channel: off);

        (int notified, _, _) = await sut.DispatchSecretExpiryAsync(tenant, certificate, thresholdDays: 30);

        posted.Should().BeEquivalentTo(
            ["https://hooks.example.com/ops-teams", "https://hooks.example.com/ops-mail"]);
        notified.Should().Be(2);
    }

    [Fact]
    public async Task DispatchSecretExpiryAsync_RuleNamesACustomersChannel_NeverSendsTheTenantsNoticeThere()
    {
        // One of the tenant's customers has a channel of their own in the portal. A tenant rule
        // points at it. The notice is about the tenant's certificate, not the customer's, so it
        // must not leave through the customer's webhook.

        Guid customers = AddChannel("customer-hook", customer: Guid.NewGuid());
        AddChannel("ops-teams");
        AddRule("to-the-customers-hook", priority: 1, channel: customers);

        (int notified, _, _) = await sut.DispatchSecretExpiryAsync(tenant, certificate, thresholdDays: 30);

        posted.Should().Equal(["https://hooks.example.com/ops-teams"]);
        notified.Should().Be(1);
    }

    [Fact]
    public async Task DispatchSecretExpiryAsync_RuleToAWorkingChannel_GoesOnlyThere()
    {
        // The ordinary case, which the fix must keep: a rule with a working channel decides,
        // and the other channels hear nothing.

        Guid pager = AddChannel("pager");
        AddChannel("ops-teams");
        AddRule("to-the-pager", priority: 1, channel: pager);

        (int notified, _, _) = await sut.DispatchSecretExpiryAsync(tenant, certificate, thresholdDays: 30);

        posted.Should().Equal(["https://hooks.example.com/pager"]);
        notified.Should().Be(1);
    }

    /// <summary>A webhook channel whose address ends in its name, so a POST says who got it.</summary>
    private Guid AddChannel(string name, bool enabled = true, Guid? customer = null)
    {
        Guid id = Guid.NewGuid();

        db.Set<NotificationChannel>().Add(new NotificationChannel
        {
            Id = id, TenantId = tenant, CustomerId = customer, Name = name,
            Type = NotificationChannelType.Webhook,
            ConfigurationJson = $"{{\"url\":\"https://hooks.example.com/{name}\"}}",
            IsEnabled = enabled,
        });

        db.SaveChanges();
        return id;
    }

    /// <summary>A routing rule that matches the certificate's notice by name and sends it to a channel.</summary>
    private void AddRule(string name, int priority, Guid channel)
    {
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            Id = Guid.NewGuid(), TenantId = tenant, Name = name,
            Priority = priority, ChannelId = channel,
            MatchAlertName = "billing-tls",
        });

        db.SaveChanges();
    }
}
