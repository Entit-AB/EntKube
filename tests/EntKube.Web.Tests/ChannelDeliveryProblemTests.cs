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
/// What an operator is told when a notification does not get through.
///
/// <para>⚠️ A channel that could not deliver said only that it failed. A receiver that answered
/// 404, a destination the platform refused to dial and an e-mail channel with no mail server
/// behind it all came back as "Test notification failed", and the delivery recorded under the
/// incident carried no error at all. The reason was written to the server log, which the
/// operator pressing "Test" cannot read. Each of them now says why — without ever repeating
/// the channel's address, which for Slack and Teams is the secret itself.</para>
/// </summary>
public class ChannelDeliveryProblemTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid incident = Guid.NewGuid();

    private readonly ExpiringSecretInfo certificate = new ExpiringSecretInfo
    {
        SecretId = Guid.NewGuid(),
        Name = "billing-tls",
        SecretType = VaultSecretType.Certificate,
        AppName = "billing",
        ExpiresAt = DateTime.UtcNow.AddDays(5),
    };

    public ChannelDeliveryProblemTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        SeedTenantWithIncident();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task SendTestAsync_ReceiverAnswersNotFound_SaysWhatTheReceiverAnswered()
    {
        // The receiver was taken down and its address now answers 404. The operator should
        // learn that the receiver said no, and what it said — not merely that it "failed".

        NotificationChannel channel = AddChannel("gone-hook");

        Func<Task> test = () => Sender().SendTestAsync(channel);

        (await test.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("404").And.Contain("Not Found");
    }

    [Fact]
    public async Task SendTestAsync_DestinationRefused_SaysWhyWithoutRepeatingTheAddress()
    {
        // A channel pointing at the platform's own loopback is refused before anything is
        // sent. The reason is worth telling; the address is not, because a Slack or Teams
        // address carries its token in the path.

        NotificationChannel channel = AddChannel(
            "loopback", url: "https://127.0.0.1/services/T000/B000/SeCrEtPaTh");

        Func<Task> test = () => Sender(allowPrivateTargets: false).SendTestAsync(channel);

        string message = (await test.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("refused").And.Contain("loopback");
        message.Should().NotContain("SeCrEtPaTh");
    }

    [Fact]
    public async Task SendTestAsync_EmailWithNoMailServer_SaysNoMailServerIsSetUp()
    {
        // An e-mail channel in a tenant that never set up SMTP, on an instance with none
        // configured either: nothing can carry the message, and the operator should be told so.

        NotificationChannel channel = AddChannel(
            "ops-mail", type: NotificationChannelType.Email, configurationJson: "{\"to\":\"ops@example.com\"}");

        Func<Task> test = () => Sender().SendTestAsync(channel);

        (await test.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("SMTP");
    }

    [Fact]
    public async Task SendTestAsync_ReceiverTakesIt_DoesNotThrow()
    {
        NotificationChannel channel = AddChannel("ops-hook");

        Func<Task> test = () => Sender().SendTestAsync(channel);

        await test.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SendAsync_ReceiverFails_RecordsWhyOnTheDelivery()
    {
        // The delivery recorded under the incident is what the Incidents page and the API show
        // later. A failed one with no error says nothing about what to fix.

        NotificationChannel channel = AddChannel("broken-hook");
        AlertIncident firing = db.Set<AlertIncident>().Single(i => i.Id == incident);

        bool delivered = await Sender().SendAsync(firing, channel, isFiring: true);

        delivered.Should().BeFalse();
        NotificationDelivery delivery = db.Set<NotificationDelivery>().AsNoTracking().Single();
        delivery.Success.Should().BeFalse();
        delivery.Error.Should().Contain("500");
    }

    [Fact]
    public async Task SendAsync_ReceiverTakesIt_RecordsNoError()
    {
        NotificationChannel channel = AddChannel("ops-hook");
        AlertIncident firing = db.Set<AlertIncident>().Single(i => i.Id == incident);

        bool delivered = await Sender().SendAsync(firing, channel, isFiring: true);

        delivered.Should().BeTrue();
        NotificationDelivery delivery = db.Set<NotificationDelivery>().AsNoTracking().Single();
        delivery.Success.Should().BeTrue();
        delivery.Error.Should().BeNull();
    }

    [Fact]
    public async Task DispatchDigestAsync_ReceiverFails_SaysWhichChannelAndWhatItAnswered()
    {
        // The advisor's digest reported nothing at all for a channel that answered with an
        // error: no one notified, and no error to say why.

        AddChannel("broken-hook");

        (int notified, bool success, string? error) =
            await Sender().DispatchDigestAsync(tenant, "Weekly summary", "All quiet.");

        notified.Should().Be(0);
        success.Should().BeFalse();
        error.Should().Contain("broken-hook").And.Contain("500");
    }

    [Fact]
    public async Task DispatchSecretExpiryAsync_ReceiverFails_SaysWhatItAnswered()
    {
        // The expiry notice said "delivery rejected" — rejected by whom, and how, it never said.

        AddChannel("broken-hook");

        (int notified, _, string? error) =
            await Sender().DispatchSecretExpiryAsync(tenant, certificate, thresholdDays: 30);

        notified.Should().Be(0);
        error.Should().Contain("broken-hook").And.Contain("500");
    }

    /// <summary>
    /// The sender, with a pretend receiving end: an address with "gone" in it answers 404, one
    /// with "broken" answers 500, and every other one takes the message. The made-up hosts
    /// would not resolve, so the guard against private destinations is switched off unless a
    /// test is about that guard.
    /// </summary>
    private NotificationService Sender(bool allowPrivateTargets = true)
    {
        Mock<HttpMessageHandler> handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns((HttpRequestMessage request, CancellationToken _) =>
            {
                string address = request.RequestUri!.ToString();

                System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK;

                if (address.Contains("gone"))
                {
                    status = System.Net.HttpStatusCode.NotFound;
                }

                if (address.Contains("broken"))
                {
                    status = System.Net.HttpStatusCode.InternalServerError;
                }

                return Task.FromResult(new HttpResponseMessage(status));
            });

        Mock<IHttpClientFactory> http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler.Object));

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Notifications:AllowPrivateWebhookTargets"] = allowPrivateTargets ? "true" : "false",
            })
            .Build();

        return new NotificationService(
            http.Object, new TestDbContextFactory(connection), configuration,
            NullLogger<NotificationService>.Instance);
    }

    private void SeedTenantWithIncident()
    {
        Guid environment = Guid.NewGuid();
        Guid cluster = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenant, Name = "acme", Slug = $"acme-{tenant:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment
        {
            Id = environment, TenantId = tenant, Name = "acme-prod",
        });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = cluster, TenantId = tenant, EnvironmentId = environment,
            Name = "acme-cluster", ApiServerUrl = "https://k8s.example.com",
        });
        db.Set<AlertIncident>().Add(new AlertIncident
        {
            Id = incident, ClusterId = cluster,
            Fingerprint = "fp-acme", AlertName = "PodCrashLooping",
            Severity = "warning", Summary = "billing-api keeps restarting",
            StartsAt = DateTime.UtcNow.AddMinutes(-30), Status = IncidentStatus.Active,
        });

        db.SaveChanges();
    }

    /// <summary>
    /// A channel of the tenant's. By default a webhook whose address ends in its name, so the
    /// name decides how the pretend receiver answers.
    /// </summary>
    private NotificationChannel AddChannel(
        string name,
        string? url = null,
        NotificationChannelType type = NotificationChannelType.Webhook,
        string? configurationJson = null)
    {
        NotificationChannel channel = new NotificationChannel
        {
            Id = Guid.NewGuid(), TenantId = tenant, Name = name, Type = type,
            ConfigurationJson = configurationJson
                ?? $"{{\"url\":\"{url ?? $"https://hooks.example.com/{name}"}\"}}",
        };

        db.Set<NotificationChannel>().Add(channel);
        db.SaveChanges();
        return channel;
    }
}
