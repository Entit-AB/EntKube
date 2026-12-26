using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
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
/// The incident API's own decisions, below the HTTP layer, where <see cref="IncidentsApiTests"/>
/// cannot look: what a re-sent incident counts when a channel is switched on, what is taken out of a
/// failed delivery's error, and which window a new maintenance window is answered as.
///
/// <para>The story: a tenant's production cluster is firing "ApiDown". Its on-call channel is a
/// webhook whose address carries a token, and whose configuration holds a bearer token as well. A
/// second tenant has an incident and a channel of its own. An agent opens the incident, sends it
/// again, and schedules a maintenance window with the same title and times as one a person already
/// scheduled.</para>
/// </summary>
public sealed class IncidentsThroughTheApiTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly TestDbContextFactory factory;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid incidentId = Guid.NewGuid();
    private readonly Guid channelId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerIncidentId = Guid.NewGuid();
    private readonly Guid strangerChannelId = Guid.NewGuid();

    private const string WebhookToken = "wh-0123456789abcdef";

    private const string WebhookUrl = "https://hooks.example.com/incoming/" + WebhookToken;

    private const string BearerToken = "bearer-fedcba9876543210";

    public IncidentsThroughTheApiTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        factory = new TestDbContextFactory(connection);

        Seed();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Re-sending reaches every one of the tenant's switched-on channels, and the answer counts them;
    /// the delivery it leaves is then shown on the incident by the channel's name, never its address.
    /// A stranger's incident is not found, and their channel hears nothing.
    /// </summary>
    [Fact]
    public async Task Re_sending_an_incident_counts_the_tenants_channels_and_leaves_a_delivery_without_the_address()
    {
        IncidentOperationsApi api = Api();

        IncidentChange<ReNotifyView> sent = await api.ReNotifyAsync(tenantId, incidentId);
        IncidentChange<ReNotifyView> theirs = await api.ReNotifyAsync(tenantId, strangerIncidentId);

        sent.Outcome.Should().Be(IncidentOutcome.Done, sent.Refusal);
        sent.Value!.ChannelsNotified.Should().Be(1);
        theirs.Outcome.Should().Be(IncidentOutcome.NotFound);
        db.NotificationDeliveries.Count(d => d.ChannelId == strangerChannelId).Should().Be(0);

        IncidentDetailView incident = (await api.GetIncidentAsync(tenantId, incidentId))!;
        IncidentDeliveryView delivery = incident.Deliveries.Should().ContainSingle().Subject;
        delivery.Channel.Should().Be("on-call");
        delivery.ChannelType.Should().Be("Webhook");
        delivery.Success.Should().BeTrue("the count is of channels that really took it");
        incident.ToString().Should().NotContain(WebhookToken).And.NotContain(BearerToken);
    }

    /// <summary>
    /// An HTTP failure can repeat the address it was sent to, and a receiver's refusal can echo a
    /// header. Whatever of the channel's configuration turns up in an error is taken out before the
    /// error is answered; the rest of it still says what went wrong.
    /// </summary>
    [Fact]
    public async Task A_failed_deliverys_error_is_answered_without_anything_from_the_channels_configuration()
    {
        db.NotificationDeliveries.Add(new NotificationDelivery
        {
            IncidentId = incidentId, ChannelId = channelId, IsFiring = true, Success = false,
            Error = $"POST {WebhookUrl} failed with 401: header 'Bearer {BearerToken}' refused; path /incoming/{WebhookToken}",
        });
        db.SaveChanges();

        IncidentDetailView incident = (await Api().GetIncidentAsync(tenantId, incidentId))!;

        string error = incident.Deliveries.Should().ContainSingle().Subject.Error!;
        error.Should().NotContain(WebhookToken).And.NotContain(BearerToken).And.NotContain("hooks.example.com/incoming");
        error.Should().Contain("failed with 401");
    }

    /// <summary>
    /// The service records a window and says nothing back, so the API finds the one it just made. A
    /// person may have scheduled one with the same title and times already: the answer must be the new
    /// window, in the token's name, not theirs.
    /// </summary>
    [Fact]
    public async Task A_window_scheduled_through_the_api_is_answered_as_itself_and_not_as_an_older_twin()
    {
        DateTime start = DateTime.UtcNow.AddDays(3);
        Guid twinId = Guid.NewGuid();

        db.MaintenanceWindows.Add(new MaintenanceWindow
        {
            Id = twinId, TenantId = tenantId, ClusterId = clusterId, Title = "Kernel patching",
            StartsAt = start, EndsAt = start.AddHours(2), CreatedBy = "maria",
        });
        db.SaveChanges();

        IncidentChange<MaintenanceWindowView> created = await Api().CreateMaintenanceWindowAsync(
            tenantId, new NewMaintenanceWindow("Kernel patching", null, clusterId, start, start.AddHours(2), null, null),
            "api-token:agent");

        created.Outcome.Should().Be(IncidentOutcome.Done, created.Refusal);
        created.Value!.Id.Should().NotBe(twinId);
        created.Value.CreatedBy.Should().Be("api-token:agent");
        created.Value.Kind.Should().Be("Planned", "a window that does not say is owed notice");
        db.MaintenanceWindows.Count(w => w.TenantId == tenantId).Should().Be(2);
    }

    // ── Helpers ──

    private IncidentOperationsApi Api()
    {
        // Every webhook is answered 200 without leaving the machine.
        Mock<HttpMessageHandler> handler = new();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK));

        Mock<IHttpClientFactory> http = new();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));

        DeliveryApi delivery = new(factory);
        CatalogApi catalog = new(factory);
        IncidentService incidents = new(factory, delivery);
        // The made-up webhook host does not resolve, and the outbound guard would refuse it before the
        // handler above is ever asked; re-notify counts only the channels that really took it.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Notifications:AllowPrivateWebhookTargets"] = "true",
            })
            .Build();
        NotificationService notifications = new(
            http.Object, factory, configuration, NullLogger<NotificationService>.Instance);
        PrometheusService prometheus = new(
            delivery, TestServices.NoClusterAccess, catalog, new EntKube.Web.Services.Telemetry.PromQueryCache(),
            NullLogger<PrometheusService>.Instance);

        return new IncidentOperationsApi(
            factory, incidents, new IncidentCorrelationService(incidents), notifications, prometheus, catalog);
    }

    /// <summary>Both tenants, each with a cluster, a firing incident and a switched-on webhook channel.</summary>
    private void Seed()
    {
        Guid environmentId = Guid.NewGuid();
        Guid strangerEnvironmentId = Guid.NewGuid();
        Guid strangerClusterId = Guid.NewGuid();

        db.Tenants.AddRange(
            new Tenant { Id = tenantId, Name = "Shop", Slug = $"shop-{tenantId:N}" },
            new Tenant { Id = strangerTenantId, Name = "Stranger", Slug = $"stranger-{strangerTenantId:N}" });
        db.Set<Data.Environment>().AddRange(
            new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" },
            new Data.Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = "theirs" });
        db.KubernetesClusters.AddRange(
            new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
                Name = "production-k8s", ApiServerUrl = "https://production.example",
            },
            new KubernetesCluster
            {
                Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                Name = "their-k8s", ApiServerUrl = "https://theirs.example",
            });
        db.SaveChanges();

        db.AlertIncidents.AddRange(
            new AlertIncident
            {
                Id = incidentId, ClusterId = clusterId, Fingerprint = "fp-ours", AlertName = "ApiDown",
                Severity = "critical", Summary = "The API is not answering", StartsAt = DateTime.UtcNow.AddMinutes(-5),
            },
            new AlertIncident
            {
                Id = strangerIncidentId, ClusterId = strangerClusterId, Fingerprint = "fp-theirs", AlertName = "TheirAlert",
                Severity = "critical", Summary = "Theirs", StartsAt = DateTime.UtcNow.AddMinutes(-5),
            });
        db.NotificationChannels.AddRange(
            new NotificationChannel
            {
                Id = channelId, TenantId = tenantId, Name = "on-call", Type = NotificationChannelType.Webhook,
                ConfigurationJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    url = WebhookUrl,
                    headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {BearerToken}" },
                }),
            },
            new NotificationChannel
            {
                Id = strangerChannelId, TenantId = strangerTenantId, Name = "their-on-call", Type = NotificationChannelType.Webhook,
                ConfigurationJson = """{"url":"https://hooks.example.com/theirs"}""",
            });
        db.SaveChanges();
    }
}
