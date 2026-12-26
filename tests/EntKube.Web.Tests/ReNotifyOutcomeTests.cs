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
/// What the Incidents page says after an operator presses "Re-notify".
///
/// <para>⚠️ The page only learnt how many channels were told. When that was none it said
/// "✓ No channels to notify" — with a tick — whether no channel was switched on, or two
/// channels were tried and both deliveries failed. The second is the day the operator most
/// needs to know: the alert reached nobody, and the page said all was well. Re-notify now
/// reports how many channels it tried as well as how many took it, and the page words the
/// difference.</para>
/// </summary>
public class ReNotifyOutcomeTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly NotificationService sut;

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid incident = Guid.NewGuid();

    public ReNotifyOutcomeTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        // The pretend receiving end: every webhook answers OK, except one whose address says
        // it is broken — that one answers with a server error, like a receiver that is down.

        Mock<HttpMessageHandler> handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns((HttpRequestMessage request, CancellationToken _) =>
            {
                System.Net.HttpStatusCode status = request.RequestUri!.ToString().Contains("broken")
                    ? System.Net.HttpStatusCode.InternalServerError
                    : System.Net.HttpStatusCode.OK;

                return Task.FromResult(new HttpResponseMessage(status));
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

        SeedTenantWithIncident();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ReNotifyWithOutcomeAsync_EveryDeliveryFails_SaysNoneOfTheTriedTookIt()
    {
        AddChannel("broken-teams");
        AddChannel("broken-mail");

        ReNotifyOutcome outcome = await sut.ReNotifyWithOutcomeAsync(incident, tenant);

        outcome.Should().Be(new ReNotifyOutcome(Told: 0, Tried: 2));
        outcome.Describe().Should().StartWith("✗").And.Contain("None of the 2 channels took it");
    }

    [Fact]
    public async Task ReNotifyWithOutcomeAsync_NoChannelSwitchedOn_SaysThereWasNoneToTell()
    {
        AddChannel("ops-teams", enabled: false);

        ReNotifyOutcome outcome = await sut.ReNotifyWithOutcomeAsync(incident, tenant);

        outcome.Should().Be(new ReNotifyOutcome(Told: 0, Tried: 0));
        outcome.Describe().Should().StartWith("⚠").And.Contain("No channel is switched on");
    }

    [Fact]
    public async Task ReNotifyWithOutcomeAsync_OneOfTwoFails_SaysOneOfTwo()
    {
        AddChannel("ops-teams");
        AddChannel("broken-mail");

        ReNotifyOutcome outcome = await sut.ReNotifyWithOutcomeAsync(incident, tenant);

        outcome.Should().Be(new ReNotifyOutcome(Told: 1, Tried: 2));
        outcome.Describe().Should().StartWith("⚠").And.Contain("Notified 1 of 2 channels");
    }

    [Fact]
    public async Task ReNotifyWithOutcomeAsync_RuleChannelFails_SaysItsOneChannelDidNotTakeIt()
    {
        // A rule decides, so there was exactly one channel to try — and it failed.

        Guid pager = AddChannel("broken-pager");
        AddChannel("ops-teams");
        AddRule(pager);

        ReNotifyOutcome outcome = await sut.ReNotifyWithOutcomeAsync(incident, tenant);

        outcome.Should().Be(new ReNotifyOutcome(Told: 0, Tried: 1));
        outcome.Describe().Should().Contain("None of the 1 channel took it");
    }

    [Fact]
    public async Task ReNotifyWithOutcomeAsync_EveryChannelTakesIt_SaysSoWithATick()
    {
        AddChannel("ops-teams");
        AddChannel("ops-mail");

        ReNotifyOutcome outcome = await sut.ReNotifyWithOutcomeAsync(incident, tenant);

        outcome.Should().Be(new ReNotifyOutcome(Told: 2, Tried: 2));
        outcome.Describe().Should().Be("✓ Notified 2 channels");
    }

    [Fact]
    public async Task ReNotifyAsync_StillAnswersHowManyWereTold()
    {
        // The escalation sweep and the API keep asking the old question, and get the same answer.

        AddChannel("ops-teams");
        AddChannel("broken-mail");

        int told = await sut.ReNotifyAsync(incident, tenant);

        told.Should().Be(1);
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

    /// <summary>A webhook channel whose address ends in its name; "broken" in it makes it fail.</summary>
    private Guid AddChannel(string name, bool enabled = true)
    {
        Guid id = Guid.NewGuid();

        db.Set<NotificationChannel>().Add(new NotificationChannel
        {
            Id = id, TenantId = tenant, Name = name,
            Type = NotificationChannelType.Webhook,
            ConfigurationJson = $"{{\"url\":\"https://hooks.example.com/{name}\"}}",
            IsEnabled = enabled,
        });

        db.SaveChanges();
        return id;
    }

    private void AddRule(Guid channel)
    {
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            Id = Guid.NewGuid(), TenantId = tenant, Name = "to-the-pager",
            Priority = 1, ChannelId = channel, MatchAlertName = "PodCrashLooping",
        });

        db.SaveChanges();
    }
}
