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
/// What a routing rule that looks at an alert's labels does when the labels cannot be read.
///
/// <para>A tenant writes a rule "alerts labelled team=payments go to the payments pager". To
/// decide, EntKube reads the labels the incident carries. ⚠️ When it could not — the stored
/// labels were not valid JSON, or one label's value was a number, which made the whole read
/// throw — the label condition was skipped rather than failed, so the rule matched <i>every</i>
/// alert: the payments pager got all of them, and a suppress rule with a label condition
/// silently dropped alerts it was never meant to touch. A rule's label condition is now only
/// met by labels that were read and say so, and a value that is not text is read as its
/// text.</para>
///
/// <para>The same check was written out four times (alert sync's dispatch and suppression,
/// re-notify, and the routing page's "test a match"); it now lives once, on the rule.</para>
/// </summary>
public class AlertRoutingLabelTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly AlertRoutingService routing;
    private readonly NotificationService notifications;

    /// <summary>Every webhook POST the service attempted, as a URL.</summary>
    private readonly List<string> posted = [];

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid cluster = Guid.NewGuid();

    public AlertRoutingLabelTests()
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

        TestDbContextFactory factory = new TestDbContextFactory(connection);
        routing = new AlertRoutingService(factory);
        notifications = new NotificationService(
            http.Object, factory, configuration, NullLogger<NotificationService>.Instance);

        SeedTenantWithCluster();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task MatchAsync_LabelRuleAndNoLabelsToRead_DoesNotMatch()
    {
        // The routing page's "test a match": the tenant asks which rule would catch an alert,
        // and gives no labels. A rule that needs team=payments cannot be met by nothing.

        Guid pager = AddChannel("payments-pager");
        AddRule("payments-to-their-pager", pager, labelKey: "team", labelValue: "payments");

        AlertRoutingRule? matched = await routing.MatchAsync(
            tenant, cluster, "PodCrashLooping", "warning", @namespace: null, labels: null);

        matched.Should().BeNull("a label condition is only met by labels that say so");
    }

    [Fact]
    public async Task MatchAsync_LabelRuleAndTheLabel_Matches()
    {
        // The ordinary case, which the fix must keep.

        Guid pager = AddChannel("payments-pager");
        AddRule("payments-to-their-pager", pager, labelKey: "team", labelValue: "payments");

        AlertRoutingRule? matched = await routing.MatchAsync(
            tenant, cluster, "PodCrashLooping", "warning", @namespace: null,
            labels: new Dictionary<string, string> { ["team"] = "payments" });

        matched.Should().NotBeNull();
        matched!.Name.Should().Be("payments-to-their-pager");
    }

    [Fact]
    public async Task ReNotifyAsync_LabelsUnreadable_TheLabelRuleDoesNotCatchTheIncident()
    {
        // The incident's stored labels are not valid JSON. The payments rule must not take it,
        // so it goes where an unrouted alert goes: every enabled channel.

        Guid pager = AddChannel("payments-pager");
        AddChannel("ops-teams");
        AddRule("payments-to-their-pager", pager, labelKey: "team", labelValue: "payments");
        Guid incident = AddIncident(labelsJson: "this is not json");

        int notified = await notifications.ReNotifyAsync(incident, tenant);

        posted.Should().BeEquivalentTo(
            ["https://hooks.example.com/payments-pager", "https://hooks.example.com/ops-teams"]);
        notified.Should().Be(2);
    }

    [Fact]
    public async Task ReNotifyAsync_ANumberAmongTheLabels_StillReadsTheRest()
    {
        // One label's value is a number. That must not make the rest unreadable: the namespace
        // is still billing, so the billing rule catches the incident and only its pager hears.

        Guid pager = AddChannel("billing-pager");
        AddChannel("ops-teams");
        AddRule("billing-to-their-pager", pager, @namespace: "billing");
        Guid incident = AddIncident(labelsJson: "{\"namespace\":\"billing\",\"replicas\":3}");

        int notified = await notifications.ReNotifyAsync(incident, tenant);

        posted.Should().Equal(["https://hooks.example.com/billing-pager"]);
        notified.Should().Be(1);
    }

    // The rule's own check, condition by condition. Each rule below asks for one thing, and an
    // alert that differs in just that one thing must not be caught — while the alert that has
    // it is. Alert sync, its suppression step, re-notify and the routing page all use this check.

    private static readonly Guid PinnedCluster = Guid.NewGuid();

    private static readonly Dictionary<string, string> PaymentsLabels = new Dictionary<string, string>
    {
        ["team"] = "payments",
        ["namespace"] = "billing",
    };

    [Theory]
    [InlineData("cluster")]
    [InlineData("name")]
    [InlineData("severity")]
    [InlineData("namespace")]
    [InlineData("label key")]
    [InlineData("label value")]
    public void Matches_EachCondition_CatchesTheAlertThatHasItAndNotOneThatDiffers(string condition)
    {
        // One rule per condition, and an alert that differs from the caught one only there.

        AlertRoutingRule rule = new AlertRoutingRule { Name = condition };
        Guid? otherCluster = PinnedCluster;
        string otherName = "PodCrashLooping";
        string otherSeverity = "critical";
        string otherNamespace = "billing";
        Dictionary<string, string> otherLabels = new Dictionary<string, string>(PaymentsLabels);

        switch (condition)
        {
            case "cluster":
                rule.MatchClusterId = PinnedCluster;
                otherCluster = Guid.NewGuid();
                break;

            case "name":
                rule.MatchAlertName = "crashloop";
                otherName = "NodeNotReady";
                break;

            case "severity":
                rule.MatchSeverity = "critical";
                otherSeverity = "warning";
                break;

            case "namespace":
                rule.MatchNamespace = "billing";
                otherNamespace = "shipping";
                break;

            case "label key":
                rule.MatchLabelKey = "team";
                otherLabels.Remove("team");
                break;

            case "label value":
                rule.MatchLabelKey = "team";
                rule.MatchLabelValue = "payments";
                otherLabels["team"] = "shipping";
                break;
        }

        bool caught = rule.Matches(PinnedCluster, "PodCrashLooping", "critical", "billing", PaymentsLabels);
        bool differs = rule.Matches(otherCluster, otherName, otherSeverity, otherNamespace, otherLabels);

        caught.Should().BeTrue($"the alert has what the {condition} condition asks for");
        differs.Should().BeFalse($"the alert differs in the {condition} condition alone");
    }

    [Fact]
    public void Matches_RuleWithNoConditions_CatchesAnyAlertEvenWithUnreadableLabels()
    {
        // An empty condition holds for every alert, labels or not: a catch-all rule stays one.

        AlertRoutingRule rule = new AlertRoutingRule { Name = "everything" };

        rule.Matches(Guid.NewGuid(), "Anything", "info", @namespace: null, labels: null).Should().BeTrue();
    }

    private void SeedTenantWithCluster()
    {
        Guid environment = Guid.NewGuid();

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

        db.SaveChanges();
    }

    private Guid AddIncident(string labelsJson)
    {
        Guid id = Guid.NewGuid();

        db.Set<AlertIncident>().Add(new AlertIncident
        {
            Id = id, ClusterId = cluster,
            Fingerprint = $"fp-{id:N}", AlertName = "PodCrashLooping",
            Severity = "warning", Summary = "billing-api keeps restarting",
            LabelsJson = labelsJson,
            StartsAt = DateTime.UtcNow.AddMinutes(-30), Status = IncidentStatus.Active,
        });

        db.SaveChanges();
        return id;
    }

    /// <summary>A webhook channel whose address ends in its name, so a POST says who got it.</summary>
    private Guid AddChannel(string name)
    {
        Guid id = Guid.NewGuid();

        db.Set<NotificationChannel>().Add(new NotificationChannel
        {
            Id = id, TenantId = tenant, Name = name,
            Type = NotificationChannelType.Webhook,
            ConfigurationJson = $"{{\"url\":\"https://hooks.example.com/{name}\"}}",
        });

        db.SaveChanges();
        return id;
    }

    private void AddRule(
        string name, Guid channel, string? labelKey = null, string? labelValue = null, string? @namespace = null)
    {
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            Id = Guid.NewGuid(), TenantId = tenant, Name = name,
            Priority = 1, ChannelId = channel,
            MatchLabelKey = labelKey, MatchLabelValue = labelValue, MatchNamespace = @namespace,
        });

        db.SaveChanges();
    }
}
