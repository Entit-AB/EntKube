using System.Text.Json;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using EntKube.Web.Services.Outbound;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;

namespace EntKube.Web.Tests;

/// <summary>
/// The Notification Channels page through the API, below the HTTP layer: what a channel is answered
/// as, what is taken and refused when one is added, and what a stranger's channel is answered as.
///
/// <para>The story: a tenant has three channels — a pager webhook with a bearer token and a signing
/// secret, an ops Slack channel, and an e-mail channel switched off — and a routing rule sending
/// critical alerts to the pager. The pager has been sent six alerts, the last of which failed with
/// an error that repeated its address. One of the tenant's customers keeps a channel of their own in
/// the portal, and a second tenant has a channel of its own; every operation here treats both as
/// though they did not exist.</para>
///
/// <para>⚠️ A channel's configuration is its secret: a Slack or Teams address carries its token in
/// the path, and a webhook has a bearer token and a signing secret. None of it is ever answered —
/// a test below serialises every answer and looks for each of them.</para>
/// </summary>
public sealed class NotificationChannelOperationsTests : IDisposable
{
    private const string PagerUrl = "https://hooks.example.com/pager/P4g3rP4thS3cret";
    private const string PagerToken = "PagerB3arerT0ken";
    private const string PagerSecret = "PagerS1gningS3cret";
    private const string SlackUrl = "https://hooks.slack.example.com/services/T000/B000/XoXoSl4ckP4th";

    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly NotificationChannelOperationsApi sut;
    private readonly List<HttpRequestMessage> sent = [];

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid pager = Guid.NewGuid();
    private readonly Guid opsSlack = Guid.NewGuid();
    private readonly Guid oldMail = Guid.NewGuid();
    private readonly Guid incident = Guid.NewGuid();
    private readonly Guid customersChannel = Guid.NewGuid();

    private readonly Guid stranger = Guid.NewGuid();
    private readonly Guid theirChannel = Guid.NewGuid();

    public NotificationChannelOperationsTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        // The pretend receiving end: an address with "broken" in it answers 500, every other one
        // takes the message. Each request is kept, so a test can see what was sent where.

        Mock<HttpMessageHandler> handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns((HttpRequestMessage request, CancellationToken _) =>
            {
                sent.Add(request);

                System.Net.HttpStatusCode status = request.RequestUri!.ToString().Contains("broken")
                    ? System.Net.HttpStatusCode.InternalServerError
                    : System.Net.HttpStatusCode.OK;

                return Task.FromResult(new HttpResponseMessage(status));
            });

        Mock<IHttpClientFactory> http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler.Object));

        // The made-up hosts would not resolve, so the guard against private destinations is told to
        // let them through; it is not what is under test.

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Notifications:AllowPrivateWebhookTargets"] = "true",
            })
            .Build();

        TestDbContextFactory factory = new TestDbContextFactory(connection);
        NotificationService notifications = new NotificationService(
            http.Object, factory, configuration, NullLogger<NotificationService>.Instance);

        sut = new NotificationChannelOperationsApi(factory, notifications);

        Seed();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── Reading ──

    [Fact]
    public async Task ListAsync_TheTenantsOwnChannels_ByName()
    {
        IReadOnlyList<NotificationChannelView> channels = await sut.ListAsync(tenant);

        channels.Select(c => c.Name).Should().Equal("old-mail", "ops-slack", "pager");
        channels.Should().NotContain(c => c.Id == customersChannel, "a customer's portal channel is theirs");
        channels.Should().NotContain(c => c.Id == theirChannel);

        NotificationChannelView pagerView = channels.Single(c => c.Id == pager);
        pagerView.Type.Should().Be("Webhook");
        pagerView.Transport.Should().Be("Webhook");
        pagerView.HasBearerToken.Should().BeTrue();
        pagerView.HasSigningSecret.Should().BeTrue();
        pagerView.SeverityFilter.Should().Be("CriticalOnly");

        NotificationChannelView slack = channels.Single(c => c.Id == opsSlack);
        slack.Transport.Should().Be("SlackWebhook");
        slack.HasBearerToken.Should().BeFalse();

        channels.Single(c => c.Id == oldMail).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task ListAsync_NothingFromAChannelsConfigurationIsEverAnswered()
    {
        IReadOnlyList<NotificationChannelView> channels = await sut.ListAsync(tenant);
        NotificationChannelView? one = await sut.GetAsync(tenant, pager);

        string answered = JsonSerializer.Serialize(channels) + JsonSerializer.Serialize(one);

        answered.Should().NotContain("P4g3rP4thS3cret");
        answered.Should().NotContain(PagerToken);
        answered.Should().NotContain(PagerSecret);
        answered.Should().NotContain("XoXoSl4ckP4th");
        answered.Should().NotContain("ops@example.com", "the page does not show who an e-mail channel writes to either");
    }

    [Fact]
    public async Task GetAsync_TheLatestFiveDeliveries_NewestFirst_WithTheAddressTakenOutOfTheirErrors()
    {
        NotificationChannelView view = (await sut.GetAsync(tenant, pager))!;

        view.RecentDeliveries.Should().HaveCount(5, "the page shows five");
        view.RecentDeliveries.Should().BeInDescendingOrder(d => d.SentAt);

        ChannelDeliveryView latest = view.RecentDeliveries[0];
        latest.Success.Should().BeFalse();
        latest.IncidentId.Should().Be(incident);
        latest.Error.Should().Contain("connection refused").And.NotContain("P4g3rP4thS3cret");
    }

    [Fact]
    public async Task GetAsync_AStrangersOrACustomersChannel_IsNotFound()
    {
        (await sut.GetAsync(tenant, theirChannel)).Should().BeNull();
        (await sut.GetAsync(tenant, customersChannel)).Should().BeNull();
        (await sut.GetAsync(tenant, opsSlack))!.Name.Should().Be("ops-slack");
    }

    // ── Adding ──

    [Fact]
    public async Task CreateAsync_ASlackChannel_IsStoredAsThePageStoresIt_AndCanSend()
    {
        IncidentChange<NotificationChannelView> made = await sut.CreateAsync(tenant, Channel(
            "payments-slack", "Slack", webhookUrl: "https://hooks.slack.example.com/services/T1/B1/payments"));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.Name.Should().Be("payments-slack");
        made.Value.Transport.Should().Be("SlackWebhook");
        made.Value.IsEnabled.Should().BeTrue("a channel is on unless asked otherwise");
        made.Value.SeverityFilter.Should().Be("All");
        made.Value.FiringFilter.Should().Be("All");
        made.Value.AcknowledgeFilter.Should().Be("All");

        NotificationChannel stored = db.NotificationChannels.AsNoTracking().Single(c => c.Id == made.Value.Id);
        stored.TenantId.Should().Be(tenant);
        stored.CustomerId.Should().BeNull("a channel made here is the tenant's own");
        JsonDocument.Parse(stored.ConfigurationJson).RootElement.GetProperty("webhookUrl").GetString()
            .Should().Be("https://hooks.slack.example.com/services/T1/B1/payments");

        // Stored the way the sender reads it: a test goes to the address that was given.
        IncidentChange<ChannelTestView> test = await sut.TestAsync(tenant, made.Value.Id);
        test.Value!.Delivered.Should().BeTrue(test.Value.Problem);
        sent.Last().RequestUri!.ToString().Should().Be("https://hooks.slack.example.com/services/T1/B1/payments");
    }

    [Fact]
    public async Task CreateAsync_AWebhookWithATokenAndASecret_KeepsBoth_AndSaysOnlyThatItHasThem()
    {
        IncidentChange<NotificationChannelView> made = await sut.CreateAsync(tenant, Channel(
            "receiver", "Webhook", webhookUrl: "https://receiver.example.com/alerts",
            bearerToken: "rec31verT0ken", signingSecret: "rec31verS3cret",
            severity: "WarningAndAbove", firing: "FiringOnly", acknowledge: "UnacknowledgedOnly"));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.HasBearerToken.Should().BeTrue();
        made.Value.HasSigningSecret.Should().BeTrue();
        made.Value.SeverityFilter.Should().Be("WarningAndAbove");
        made.Value.FiringFilter.Should().Be("FiringOnly");
        made.Value.AcknowledgeFilter.Should().Be("UnacknowledgedOnly");
        JsonSerializer.Serialize(made.Value).Should().NotContain("rec31ver");

        // The sender finds the token and signs with the secret: the configuration is in its shape.
        await sut.TestAsync(tenant, made.Value.Id);
        HttpRequestMessage request = sent.Last();
        request.Headers.Authorization!.Parameter.Should().Be("rec31verT0ken");
        request.Content!.Headers.Contains(WebhookSigner.SignatureHeader).Should().BeTrue();
    }

    [Fact]
    public async Task CreateAsync_AnEmailChannel_SwitchedOff_IsStoredWithItsRecipient()
    {
        IncidentChange<NotificationChannelView> made = await sut.CreateAsync(tenant, Channel(
            "oncall-mail", "Email", email: "oncall@example.com", isEnabled: false));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.Transport.Should().Be("Email");
        made.Value.IsEnabled.Should().BeFalse();

        NotificationChannel stored = db.NotificationChannels.AsNoTracking().Single(c => c.Id == made.Value.Id);
        JsonDocument.Parse(stored.ConfigurationJson).RootElement.GetProperty("to").GetString()
            .Should().Be("oncall@example.com");
    }

    [Fact]
    public async Task CreateAsync_TeamsThroughGraph_NeedsTheTenantsGraphRegistration()
    {
        // Without a Microsoft Graph registration the page offers only an incoming webhook, because a
        // Graph channel would have nothing to post with.

        IncidentChange<NotificationChannelView> refused = await sut.CreateAsync(tenant, Channel(
            "teams-ops", "Teams", teamId: "team-1", teamsChannelId: "19:abc@thread.tacv2"));

        refused.Outcome.Should().Be(IncidentOutcome.Refused);
        refused.Refusal.Should().Contain("Graph");
        db.NotificationChannels.AsNoTracking().Any(c => c.Name == "teams-ops").Should().BeFalse();

        db.NotificationProviderConfigs.Add(new NotificationProviderConfig
        {
            TenantId = tenant, ProviderType = NotificationProviderType.MsTeamsGraph, IsEnabled = true,
            ConfigurationJson = "{\"tenantId\":\"t\",\"clientId\":\"c\",\"clientSecret\":\"s\"}",
        });
        db.SaveChanges();

        IncidentChange<NotificationChannelView> made = await sut.CreateAsync(tenant, Channel(
            "teams-ops", "Teams", teamId: "team-1", teamsChannelId: "19:abc@thread.tacv2"));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.Transport.Should().Be("TeamsGraph");

        JsonElement config = JsonDocument.Parse(
            db.NotificationChannels.AsNoTracking().Single(c => c.Id == made.Value.Id).ConfigurationJson).RootElement;
        config.GetProperty("teamId").GetString().Should().Be("team-1");
        config.GetProperty("channelId").GetString().Should().Be("19:abc@thread.tacv2");
    }

    [Fact]
    public async Task CreateAsync_TeamsThroughAnIncomingWebhook_IsStoredAsAWebhook()
    {
        IncidentChange<NotificationChannelView> made = await sut.CreateAsync(tenant, Channel(
            "teams-hook", "Teams", webhookUrl: "https://example.webhook.office.com/webhookb2/abc"));

        made.Outcome.Should().Be(IncidentOutcome.Done, made.Refusal);
        made.Value!.Transport.Should().Be("TeamsWebhook");
    }

    [Theory]
    [InlineData("no name")]
    [InlineData("a name too long")]
    [InlineData("an unknown type")]
    [InlineData("Slack with no address")]
    [InlineData("an address that is not http")]
    [InlineData("an address with credentials in it")]
    [InlineData("an e-mail address that is not one")]
    [InlineData("Teams with both a webhook and a team")]
    [InlineData("Teams with neither")]
    [InlineData("a token on a Slack channel")]
    [InlineData("a signing secret on an e-mail channel")]
    [InlineData("an unknown severity filter")]
    [InlineData("an unknown firing filter")]
    [InlineData("an unknown acknowledgement filter")]
    public async Task CreateAsync_WhatTheFormWouldNotSend_IsInvalid_AndNothingIsStored(string what)
    {
        NewNotificationChannel channel = what switch
        {
            "no name" => Channel(" ", "Slack", webhookUrl: "https://hooks.example.com/a"),
            "a name too long" => Channel(new string('n', 101), "Slack", webhookUrl: "https://hooks.example.com/a"),
            "an unknown type" => Channel("x", "Pigeon", webhookUrl: "https://hooks.example.com/a"),
            "Slack with no address" => Channel("x", "Slack"),
            "an address that is not http" => Channel("x", "Webhook", webhookUrl: "ftp://hooks.example.com/a"),
            "an address with credentials in it" => Channel("x", "Webhook", webhookUrl: "https://user:Cr3dS3cret@hooks.example.com/a"),
            "an e-mail address that is not one" => Channel("x", "Email", email: "not-an-address"),
            "Teams with both a webhook and a team" => Channel("x", "Teams", webhookUrl: "https://hooks.example.com/a", teamId: "t", teamsChannelId: "c"),
            "Teams with neither" => Channel("x", "Teams"),
            "a token on a Slack channel" => Channel("x", "Slack", webhookUrl: "https://hooks.example.com/a", bearerToken: "tok"),
            "a signing secret on an e-mail channel" => Channel("x", "Email", email: "a@example.com", signingSecret: "sec"),
            "an unknown severity filter" => Channel("x", "Slack", webhookUrl: "https://hooks.example.com/a", severity: "Loud"),
            "an unknown firing filter" => Channel("x", "Slack", webhookUrl: "https://hooks.example.com/a", firing: "Sometimes"),
            "an unknown acknowledgement filter" => Channel("x", "Slack", webhookUrl: "https://hooks.example.com/a", acknowledge: "Maybe"),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };

        int before = db.NotificationChannels.AsNoTracking().Count();

        IncidentChange<NotificationChannelView> made = await sut.CreateAsync(tenant, channel);

        made.Outcome.Should().Be(IncidentOutcome.Invalid, what);
        made.Refusal.Should().NotBeNullOrWhiteSpace();
        made.Refusal.Should().NotContain("Cr3dS3cret", "a refusal never repeats an address");
        db.NotificationChannels.AsNoTracking().Count().Should().Be(before);
    }

    [Fact]
    public async Task CreateAsync_ANameTheTenantAlreadyUses_IsRefused()
    {
        // Routing rules and the Incidents page tell channels apart by name, so two of one name
        // would leave nobody able to say which an alert went to.

        IncidentChange<NotificationChannelView> made = await sut.CreateAsync(tenant, Channel(
            "Pager", "Slack", webhookUrl: "https://hooks.example.com/a"));

        made.Outcome.Should().Be(IncidentOutcome.Refused);
        db.NotificationChannels.AsNoTracking().Count(c => c.TenantId == tenant && c.CustomerId == null).Should().Be(3);
    }

    [Fact]
    public async Task CreateAsync_ANameOnlyACustomerOrAStrangerUses_IsTaken()
    {
        IncidentChange<NotificationChannelView> customers = await sut.CreateAsync(tenant, Channel(
            "customer-hook", "Slack", webhookUrl: "https://hooks.example.com/a"));
        IncidentChange<NotificationChannelView> strangers = await sut.CreateAsync(tenant, Channel(
            "their-hook", "Slack", webhookUrl: "https://hooks.example.com/b"));

        customers.Outcome.Should().Be(IncidentOutcome.Done, customers.Refusal);
        strangers.Outcome.Should().Be(IncidentOutcome.Done, strangers.Refusal);
    }

    // ── Switching on and off ──

    [Fact]
    public async Task SetEnabledAsync_TheTenantsChannel_IsSwitched()
    {
        (await sut.SetEnabledAsync(tenant, pager, enabled: false)).Should().Be(IncidentChange.Done);
        db.NotificationChannels.AsNoTracking().Single(c => c.Id == pager).IsEnabled.Should().BeFalse();

        (await sut.SetEnabledAsync(tenant, oldMail, enabled: true)).Should().Be(IncidentChange.Done);
        db.NotificationChannels.AsNoTracking().Single(c => c.Id == oldMail).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task SetEnabledAsync_AStrangersOrACustomersChannel_IsNotFound_AndUntouched()
    {
        (await sut.SetEnabledAsync(tenant, theirChannel, enabled: false)).Outcome.Should().Be(IncidentOutcome.NotFound);
        (await sut.SetEnabledAsync(tenant, customersChannel, enabled: false)).Outcome.Should().Be(IncidentOutcome.NotFound);

        db.NotificationChannels.AsNoTracking().Single(c => c.Id == theirChannel).IsEnabled.Should().BeTrue();
        db.NotificationChannels.AsNoTracking().Single(c => c.Id == customersChannel).IsEnabled.Should().BeTrue();
    }

    // ── Deleting ──

    [Fact]
    public async Task DeleteAsync_TheChannelGoes_WithItsRoutingRules_AndTheAnswerNamesThem()
    {
        IncidentChange<ChannelDeletedView> deleted = await sut.DeleteAsync(tenant, pager);

        deleted.Outcome.Should().Be(IncidentOutcome.Done, deleted.Refusal);
        deleted.Value!.RoutingRulesDeleted.Should().Equal("critical to the pager");

        db.NotificationChannels.AsNoTracking().Any(c => c.Id == pager).Should().BeFalse();
        db.AlertRoutingRules.AsNoTracking().Any(r => r.TenantId == tenant).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAsync_AStrangersOrACustomersChannel_IsNotFound_AndStays()
    {
        (await sut.DeleteAsync(tenant, theirChannel)).Outcome.Should().Be(IncidentOutcome.NotFound);
        (await sut.DeleteAsync(tenant, customersChannel)).Outcome.Should().Be(IncidentOutcome.NotFound);

        db.NotificationChannels.AsNoTracking().Any(c => c.Id == theirChannel).Should().BeTrue();
        db.NotificationChannels.AsNoTracking().Any(c => c.Id == customersChannel).Should().BeTrue();
    }

    // ── Testing ──

    [Fact]
    public async Task TestAsync_AChannelThatTakesIt_SaysItWasDelivered()
    {
        IncidentChange<ChannelTestView> test = await sut.TestAsync(tenant, opsSlack);

        test.Outcome.Should().Be(IncidentOutcome.Done);
        test.Value.Should().Be(new ChannelTestView(Delivered: true, Problem: null));
        sent.Should().ContainSingle(r => r.RequestUri!.ToString() == SlackUrl);
    }

    [Fact]
    public async Task TestAsync_AChannelThatDoesNotTakeIt_SaysWhy_AndRecordsNoDelivery()
    {
        // A test is not an incident: nothing is recorded under one, as on the page.

        Guid broken = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            Id = broken, TenantId = tenant, Name = "broken-hook", Type = NotificationChannelType.Webhook,
            ConfigurationJson = "{\"url\":\"https://hooks.example.com/broken/Br0kenP4th\"}",
        });
        db.SaveChanges();
        int deliveries = db.NotificationDeliveries.AsNoTracking().Count();

        IncidentChange<ChannelTestView> test = await sut.TestAsync(tenant, broken);

        test.Outcome.Should().Be(IncidentOutcome.Done, "the test ran; what the channel did is its answer");
        test.Value!.Delivered.Should().BeFalse();
        test.Value.Problem.Should().Contain("500").And.NotContain("Br0kenP4th");
        db.NotificationDeliveries.AsNoTracking().Count().Should().Be(deliveries);
    }

    [Fact]
    public async Task TestAsync_AStrangersOrACustomersChannel_IsNotFound_AndNothingIsSent()
    {
        (await sut.TestAsync(tenant, theirChannel)).Outcome.Should().Be(IncidentOutcome.NotFound);
        (await sut.TestAsync(tenant, customersChannel)).Outcome.Should().Be(IncidentOutcome.NotFound);

        sent.Should().BeEmpty();
    }

    // ── The story's world ──

    private static NewNotificationChannel Channel(
        string? name,
        string? type,
        string? webhookUrl = null,
        string? email = null,
        string? teamId = null,
        string? teamsChannelId = null,
        string? bearerToken = null,
        string? signingSecret = null,
        string? severity = null,
        string? firing = null,
        string? acknowledge = null,
        bool? isEnabled = null) =>
        new NewNotificationChannel(
            name, type, webhookUrl, email, teamId, teamsChannelId, bearerToken, signingSecret,
            severity, firing, acknowledge, isEnabled);

    private void Seed()
    {
        Guid environment = Guid.NewGuid();
        Guid cluster = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenant, Name = "acme", Slug = $"acme-{tenant:N}" });
        db.Tenants.Add(new Tenant { Id = stranger, Name = "other", Slug = $"other-{stranger:N}" });
        db.SaveChanges();

        db.Set<Data.Environment>().Add(new Data.Environment { Id = environment, TenantId = tenant, Name = "prod" });
        db.SaveChanges();
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = cluster, TenantId = tenant, EnvironmentId = environment,
            Name = "prod-1", ApiServerUrl = "https://k8s.example.com",
        });
        db.Set<AlertIncident>().Add(new AlertIncident
        {
            Id = incident, ClusterId = cluster, Fingerprint = "fp", AlertName = "ApiDown",
            Severity = "critical", Summary = "api is down", StartsAt = DateTime.UtcNow.AddHours(-1),
            Status = Data.IncidentStatus.Active,
        });

        db.NotificationChannels.AddRange(
            new NotificationChannel
            {
                Id = pager, TenantId = tenant, Name = "pager", Type = NotificationChannelType.Webhook,
                SeverityFilter = AlertSeverityFilter.CriticalOnly,
                ConfigurationJson = JsonSerializer.Serialize(new { url = PagerUrl, token = PagerToken, secret = PagerSecret }),
            },
            new NotificationChannel
            {
                Id = opsSlack, TenantId = tenant, Name = "ops-slack", Type = NotificationChannelType.Slack,
                ConfigurationJson = JsonSerializer.Serialize(new { webhookUrl = SlackUrl }),
            },
            new NotificationChannel
            {
                Id = oldMail, TenantId = tenant, Name = "old-mail", Type = NotificationChannelType.Email,
                IsEnabled = false, ConfigurationJson = JsonSerializer.Serialize(new { to = "ops@example.com" }),
            },
            new NotificationChannel
            {
                Id = customersChannel, TenantId = tenant, CustomerId = Guid.NewGuid(), Name = "customer-hook",
                Type = NotificationChannelType.Slack, ConfigurationJson = "{\"webhookUrl\":\"https://hooks.example.com/c\"}",
            },
            new NotificationChannel
            {
                Id = theirChannel, TenantId = stranger, Name = "their-hook",
                Type = NotificationChannelType.Slack, ConfigurationJson = "{\"webhookUrl\":\"https://hooks.example.com/t\"}",
            });
        db.SaveChanges();

        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            TenantId = tenant, Name = "critical to the pager", Priority = 10, ChannelId = pager, MatchSeverity = "critical",
        });

        // Six deliveries an hour apart; the newest failed, and its error repeated the address.

        for (int i = 0; i < 6; i++)
        {
            bool newest = i == 5;

            db.NotificationDeliveries.Add(new NotificationDelivery
            {
                IncidentId = incident, ChannelId = pager, IsFiring = true,
                SentAt = DateTime.UtcNow.AddHours(-6 + i),
                Success = !newest,
                Error = newest ? $"Connecting to {PagerUrl} failed: connection refused" : null,
            });
        }

        db.SaveChanges();
    }
}
