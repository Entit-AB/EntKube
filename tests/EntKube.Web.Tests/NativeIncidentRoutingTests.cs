using EntKube.Contracts.Support;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.Contracts;
using EntKube.Web.Services.Tickets;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;

namespace EntKube.Web.Tests;

/// <summary>
/// An incident EntKube raises itself — from a telemetry rule, a synthetic check or an objective —
/// is delivered the way an Alertmanager alert is.
///
/// <para>The story: a tenant sends critical alerts to the pager channel with a routing rule, and
/// keeps the ops channel for the rest. Alertmanager's alerts followed the rule. The ones EntKube
/// raised itself did not: <see cref="IncidentDispatcher"/> sent every one of them to every
/// enabled channel, whatever the rules said, so the ops channel got the critical pages too, and
/// a rule pointing one service's alerts at its own team's channel did nothing for them. And a
/// critical one never went to the person on call — the path that was added after the six hours
/// on 2026-11-30 in which nothing reached anyone, and that does not depend on a channel at
/// all.</para>
/// </summary>
public sealed class NativeIncidentRoutingTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly TestDbContextFactory factory;
    private readonly SmtpSink mail = new();
    private readonly IncidentDispatcher dispatcher;

    /// <summary>Every webhook the dispatcher posted to, as a URL.</summary>
    private readonly List<string> posted = [];

    /// <summary>What each of those posts said, in the same order.</summary>
    private readonly List<string> bodies = [];

    private readonly List<OnCallContact> onCall = [];

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();

    public NativeIncidentRoutingTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        using (ApplicationDbContext db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options))
        {
            db.Database.EnsureCreated();

            Guid environment = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.SaveChanges();
            db.Environments.Add(new EntKube.Web.Data.Environment { Id = environment, TenantId = tenantId, Name = "e" });
            db.SaveChanges();
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = environment, Name = "prod", ApiServerUrl = "https://p",
            });
            db.SaveChanges();
        }

        factory = new TestDbContextFactory(connection);

        // The receiving end of every webhook: it takes everything and remembers where it was sent.

        Mock<HttpMessageHandler> handler = new();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage request, CancellationToken _) =>
            {
                string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();

                lock (posted)
                {
                    posted.Add(request.RequestUri!.ToString());
                    bodies.Add(body);
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            });

        Mock<IHttpClientFactory> http = new();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));

        // The webhook hosts are made up and the mail server is on loopback, so the guard that
        // refuses private destinations is told to let them through; it is not what is under test.

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Notifications:AllowPrivateWebhookTargets"] = "true",
                ["Smtp:Host"] = mail.Host,
                ["Smtp:Port"] = mail.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Smtp:FromAddress"] = "alerts@entit.test",
            })
            .Build();

        NotificationService notifications = new(http.Object, factory, configuration, NullLogger<NotificationService>.Instance);

        Mock<EntKube.Contracts.Fleet.IFleetApi> fleet = new();
        fleet.Setup(f => f.IsInMaintenanceAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        Mock<ISupportApi> support = new();
        support.Setup(s => s.GetOnCallNowAsync(tenantId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => onCall);

        ContractService contracts = new(factory);
        AlertTicketBridge tickets = new(
            factory, contracts, new TicketService(factory, contracts, SilentTicketNotifier.For(factory)),
            NullLogger<AlertTicketBridge>.Instance);

        dispatcher = new IncidentDispatcher(
            factory, fleet.Object, notifications, new StormSuppressionService(factory), tickets, support.Object,
            NullLogger<IncidentDispatcher>.Instance);
    }

    public void Dispose()
    {
        mail.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private TelemetryDbContext Telemetry() => ((IDbContextFactory<TelemetryDbContext>)factory).CreateDbContext();

    private Guid Channel(string name)
    {
        using TelemetryDbContext db = Telemetry();
        NotificationChannel channel = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            Type = NotificationChannelType.Teams,
            ConfigurationJson = $$"""{"webhookUrl":"https://hooks.example.com/{{name}}"}""",
            IsEnabled = true,
        };
        db.NotificationChannels.Add(channel);
        db.SaveChanges();
        return channel.Id;
    }

    private void Route(string name, int priority, Guid channel, string? severity = null, bool suppress = false)
    {
        using TelemetryDbContext db = Telemetry();
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            Priority = priority,
            ChannelId = suppress ? null : channel,
            MatchSeverity = severity,
            SuppressIncident = suppress,
            IsEnabled = true,
        });
        db.SaveChanges();
    }

    /// <summary>An incident as the evaluator raises it: stored, and without its cluster loaded.</summary>
    private AlertIncident Raised(string severity, IncidentStatus status = IncidentStatus.Active)
    {
        using TelemetryDbContext db = Telemetry();
        AlertIncident incident = new()
        {
            Id = Guid.NewGuid(),
            ClusterId = clusterId,
            Fingerprint = $"telemetry:{Guid.NewGuid():N}:{clusterId:N}",
            AlertName = "Checkout errors",
            Severity = severity,
            Summary = "Checkout is failing",
            StartsAt = DateTime.UtcNow.AddMinutes(-5),
            Status = status,
        };
        db.AlertIncidents.Add(incident);
        db.SaveChanges();
        return incident;
    }

    [Fact]
    public async Task A_routing_rule_sends_a_native_incident_only_to_its_channel()
    {
        Channel("ops");
        Guid pager = Channel("pager");
        Route("critical to the pager", priority: 1, pager, severity: "critical");

        await dispatcher.DispatchAsync(tenantId, clusterId, [Raised("critical")], []);

        posted.Should().Equal(["https://hooks.example.com/pager"], "the first rule that matches decides where it goes");
    }

    [Fact]
    public async Task Its_all_clear_goes_the_same_way_its_alert_did()
    {
        Channel("ops");
        Guid pager = Channel("pager");
        Route("critical to the pager", priority: 1, pager, severity: "critical");

        await dispatcher.DispatchAsync(tenantId, clusterId, [], [Raised("critical", IncidentStatus.Resolved)]);

        posted.Should().Equal(["https://hooks.example.com/pager"]);
        bodies.Single().Should().Contain("RESOLVED", "it is the all-clear, not the alert again");
    }

    [Fact]
    public async Task An_incident_no_rule_matches_goes_to_every_channel()
    {
        Channel("ops");
        Guid pager = Channel("pager");
        Route("critical to the pager", priority: 1, pager, severity: "critical");

        await dispatcher.DispatchAsync(tenantId, clusterId, [Raised("warning")], []);

        posted.Should().BeEquivalentTo(["https://hooks.example.com/ops", "https://hooks.example.com/pager"]);
    }

    [Fact]
    public async Task A_critical_native_incident_pages_whoever_is_on_call()
    {
        // No channel at all: the page is what does not depend on one having been set up.
        onCall.Add(new OnCallContact("Kim", "kim@entit.test"));

        await dispatcher.DispatchAsync(tenantId, clusterId, [Raised("critical")], []);

        mail.Received.Select(m => m.To).Should().Equal(["kim@entit.test"]);
    }

    [Fact]
    public async Task A_warning_pages_nobody()
    {
        onCall.Add(new OnCallContact("Kim", "kim@entit.test"));

        await dispatcher.DispatchAsync(tenantId, clusterId, [Raised("warning")], []);

        mail.Received.Should().BeEmpty();
    }
}
