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
/// How many channels <see cref="NotificationService.ReNotifyAsync"/> says it told.
///
/// <para>An operator presses "Re-notify" on the Incidents page, or the escalation sweep fires
/// because nobody acknowledged an alert, and both report the number this method returns:
/// "Notified 1 channel", "Re-notified 1 channel". That number is only worth printing if it is
/// the number of channels that actually received the message.</para>
///
/// <para>⚠️ It was not. A routing rule pointing at a disabled channel "matched", the send
/// returned quietly because the channel was off, and the method still answered 1. A rule with
/// no channel at all answered 1 without sending anything. And when no rule matched, every
/// channel was counted whether its filters skipped the incident or its webhook failed. So the
/// page said someone had been told while nobody had. Alert sync already drops rules whose
/// channel is off, so the alert falls through to a channel that can carry it; re-notify now
/// does the same, and counts only real deliveries.</para>
/// </summary>
public class ReNotifyCountsTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly NotificationService sut;

    /// <summary>Every webhook POST the service attempted, as a URL.</summary>
    private readonly List<string> posted = [];

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid incident = Guid.NewGuid();

    public ReNotifyCountsTests()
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
                string url = request.RequestUri!.ToString();
                posted.Add(url);

                System.Net.HttpStatusCode status = url.Contains("broken")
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
    public async Task ReNotifyAsync_RuleChannelDisabled_FallsThroughToNextRuleAndCountsRealSend()
    {
        // The first rule catches the incident but sends it to a channel someone switched off.
        // The second rule catches it too and points at a working channel.

        Guid off = AddChannel("pager-off", enabled: false);
        Guid on = AddChannel("pager-on");
        AddRule("to-the-switched-off-pager", priority: 1, channel: off);
        AddRule("to-the-working-pager", priority: 2, channel: on);

        int notified = await sut.ReNotifyAsync(incident, tenant);

        // The switched-off channel must not stop the search: the alert reaches the next
        // channel that can carry it, and the count is that one real delivery.

        posted.Should().Equal(["https://hooks.example.com/pager-on"]);
        notified.Should().Be(1);
    }

    [Fact]
    public async Task ReNotifyAsync_OnlyRuleChannelDisabled_FallsBackToEveryEnabledChannel()
    {
        // The only rule that matches points at a switched-off channel. There is nowhere else
        // for a rule to send it, so it goes where an unrouted alert goes: every enabled channel.

        Guid off = AddChannel("pager-off", enabled: false);
        AddChannel("ops-teams");
        AddChannel("ops-mail");
        AddRule("to-the-switched-off-pager", priority: 1, channel: off);

        int notified = await sut.ReNotifyAsync(incident, tenant);

        posted.Should().BeEquivalentTo(
            ["https://hooks.example.com/ops-teams", "https://hooks.example.com/ops-mail"]);
        notified.Should().Be(2);
    }

    [Fact]
    public async Task ReNotifyAsync_MatchingRuleWithoutChannel_IsNotCountedAsASend()
    {
        // A rule that matches but names no channel (and suppresses nothing) cannot deliver
        // anything, so it is not a reason to stop looking — nor a channel to count.

        AddChannel("ops-teams");
        AddChannel("ops-mail");
        AddRule("matches-but-goes-nowhere", priority: 1, channel: null);

        int notified = await sut.ReNotifyAsync(incident, tenant);

        notified.Should().Be(posted.Count, "the count is the channels that were really sent to");
        notified.Should().Be(2);
    }

    [Fact]
    public async Task ReNotifyAsync_SendFails_IsNotCounted()
    {
        // Two channels, no rules. One receiver is down and answers with a server error.

        AddChannel("ops-teams");
        AddChannel("broken-hook");

        int notified = await sut.ReNotifyAsync(incident, tenant);

        // Both were tried, but only one received the message, and only that one counts.

        posted.Should().HaveCount(2);
        notified.Should().Be(1);
    }

    [Fact]
    public async Task ReNotifyAsync_ChannelFilterSkipsIncident_IsNotCounted()
    {
        // The incident is a warning. One channel only wants critical alerts, so it is skipped
        // without a message ever leaving — it must not be counted as told.

        AddChannel("ops-teams");
        AddChannel("critical-only", severityFilter: AlertSeverityFilter.CriticalOnly);

        int notified = await sut.ReNotifyAsync(incident, tenant);

        posted.Should().Equal(["https://hooks.example.com/ops-teams"]);
        notified.Should().Be(1);
    }

    [Fact]
    public async Task ReNotifyAsync_RuleRoutesToWorkingChannel_CountsOne()
    {
        // The plain case, kept so the fixes above cannot quietly break it: a rule routes the
        // incident to one working channel, the message goes out, and it counts as one.

        Guid pager = AddChannel("pager");
        AddChannel("ops-teams");
        AddRule("to-the-pager", priority: 1, channel: pager);

        int notified = await sut.ReNotifyAsync(incident, tenant);

        posted.Should().Equal(["https://hooks.example.com/pager"]);
        notified.Should().Be(1);
    }

    /// <summary>A tenant with one cluster and one firing warning on it.</summary>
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

    /// <summary>A webhook channel whose address ends in its name, so a POST says who got it.</summary>
    private Guid AddChannel(
        string name, bool enabled = true, AlertSeverityFilter severityFilter = AlertSeverityFilter.All)
    {
        Guid id = Guid.NewGuid();

        db.Set<NotificationChannel>().Add(new NotificationChannel
        {
            Id = id, TenantId = tenant, Name = name,
            Type = NotificationChannelType.Webhook,
            ConfigurationJson = $"{{\"url\":\"https://hooks.example.com/{name}\"}}",
            IsEnabled = enabled,
            SeverityFilter = severityFilter,
        });

        db.SaveChanges();
        return id;
    }

    /// <summary>A routing rule that matches this incident by name and sends it to a channel.</summary>
    private void AddRule(string name, int priority, Guid? channel)
    {
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            Id = Guid.NewGuid(), TenantId = tenant, Name = name,
            Priority = priority, ChannelId = channel,
            MatchAlertName = "PodCrashLooping",
        });

        db.SaveChanges();
    }
}
