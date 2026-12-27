using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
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
/// What a tenant's alert routing rule may point at: one of the tenant's own channels, and one
/// of the tenant's own clusters.
///
/// <para>A rule says "alerts like this go to that channel", optionally "from that cluster".
/// Saving checked that the channel carried the tenant's id. ⚠️ A channel one of the tenant's
/// <i>customers</i> owns in the portal carries the tenant's id too, so a tenant rule could name
/// it, and the tenant's incidents — cluster names, namespaces, alert text about other customers
/// — were then delivered to that customer's webhook. The rule page only offers the tenant's own
/// channels, but the API takes a bare id. The cluster a rule is pinned to was not checked at
/// all.</para>
///
/// <para>Saving now refuses both, and delivery no longer takes a rule's channel from the rule
/// itself: re-notify and alert sync look it up among the tenant's own enabled channels, so a
/// rule stored before this check is passed over rather than obeyed.</para>
/// </summary>
public class AlertRoutingOwnTargetsTests : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly TelemetryDbContext db;
    private readonly AlertRoutingService sut;
    private readonly NotificationService notifications;

    /// <summary>Every webhook POST the service attempted, as a URL.</summary>
    private readonly List<string> posted = [];

    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid otherTenant = Guid.NewGuid();
    private readonly Guid ourCluster = Guid.NewGuid();
    private readonly Guid theirCluster = Guid.NewGuid();
    private readonly Guid incident = Guid.NewGuid();

    public AlertRoutingOwnTargetsTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        TestDbContextFactory factory = new TestDbContextFactory(connection);
        db = ((IDbContextFactory<TelemetryDbContext>)factory).CreateDbContext();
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

        sut = new AlertRoutingService(factory);
        notifications = new NotificationService(
            http.Object, factory, configuration, NullLogger<NotificationService>.Instance);

        SeedTwoTenantsWithAClusterEach();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task CreateRuleAsync_ChannelACustomerOwns_IsRefused()
    {
        Guid customers = SeedChannel("customer-hook", customer: Guid.NewGuid());

        Func<Task> create = () => sut.CreateRuleAsync(
            tenant, "to-the-customer", 1, customers, null, null, "critical", null, null);

        await create.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not this tenant's own channel*");
        (await db.AlertRoutingRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task UpdateRuleAsync_ChannelACustomerOwns_IsRefusedAndTheRuleKeepsItsChannel()
    {
        Guid ours = SeedChannel("ops-teams");
        Guid customers = SeedChannel("customer-hook", customer: Guid.NewGuid());
        Guid rule = await sut.CreateRuleAsync(tenant, "critical", 1, ours, null, null, "critical", null, null);

        Func<Task> update = () => sut.UpdateRuleAsync(
            tenant, rule, "critical", 1, customers, null, null, "critical", null, null, isEnabled: true);

        await update.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not this tenant's own channel*");
        (await db.AlertRoutingRules.SingleAsync()).ChannelId.Should().Be(ours);
    }

    [Fact]
    public async Task CreateRuleAsync_PinnedToAnotherTenantsCluster_IsRefused()
    {
        Guid ours = SeedChannel("ops-teams");

        Func<Task> create = () => sut.CreateRuleAsync(
            tenant, "their-cluster", 1, ours, null, null, null, null, null, matchClusterId: theirCluster);

        await create.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Cluster not found, or it is not this tenant's*");
        (await db.AlertRoutingRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task UpdateRuleAsync_PinnedToAnotherTenantsCluster_IsRefusedAndTheRuleKeepsItsCluster()
    {
        Guid ours = SeedChannel("ops-teams");
        Guid rule = await sut.CreateRuleAsync(
            tenant, "our-cluster", 1, ours, null, null, null, null, null, matchClusterId: ourCluster);

        Func<Task> update = () => sut.UpdateRuleAsync(
            tenant, rule, "our-cluster", 1, ours, null, null, null, null, null, isEnabled: true,
            matchClusterId: theirCluster);

        await update.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Cluster not found, or it is not this tenant's*");
        (await db.AlertRoutingRules.SingleAsync()).MatchClusterId.Should().Be(ourCluster);
    }

    [Fact]
    public async Task CreateRuleAsync_OwnChannelAndOwnCluster_IsSaved()
    {
        // The ordinary case, which the checks must keep.

        Guid ours = SeedChannel("ops-teams");

        Guid rule = await sut.CreateRuleAsync(
            tenant, "ours", 1, ours, null, null, "critical", null, null, matchClusterId: ourCluster);

        AlertRoutingRule stored = await db.AlertRoutingRules.SingleAsync(r => r.Id == rule);
        stored.ChannelId.Should().Be(ours);
        stored.MatchClusterId.Should().Be(ourCluster);
    }

    [Fact]
    public async Task ReNotifyAsync_StoredRuleNamesACustomersChannel_NeverDeliversThere()
    {
        // A rule saved before the check points at a customer's channel. Re-notify must not obey
        // it: the incident goes where an unrouted incident goes, the tenant's own channels.

        Guid customers = SeedChannel("customer-hook", customer: Guid.NewGuid());
        SeedChannel("ops-teams");
        SeedRuleDirectly(customers);

        int notified = await notifications.ReNotifyAsync(incident, tenant);

        posted.Should().Equal(["https://hooks.example.com/ops-teams"]);
        notified.Should().Be(1);
    }

    [Fact]
    public void CanDeliverThrough_OnlyAChannelAmongTheOnesGiven()
    {
        // The question alert sync and re-notify both ask of a rule before obeying it: is its
        // channel one of the channels this incident may go to?

        NotificationChannel ours = new NotificationChannel
        {
            Id = Guid.NewGuid(), TenantId = tenant, Name = "ops-teams", ConfigurationJson = "{}",
        };
        Dictionary<Guid, NotificationChannel> deliverable = new Dictionary<Guid, NotificationChannel>
        {
            [ours.Id] = ours,
        };

        new AlertRoutingRule { Name = "ours", ChannelId = ours.Id }
            .CanDeliverThrough(deliverable).Should().BeTrue();
        new AlertRoutingRule { Name = "elsewhere", ChannelId = Guid.NewGuid() }
            .CanDeliverThrough(deliverable).Should().BeFalse();
        new AlertRoutingRule { Name = "nowhere", ChannelId = null }
            .CanDeliverThrough(deliverable).Should().BeFalse();
    }

    private void SeedTwoTenantsWithAClusterEach()
    {
        using ApplicationDbContext seed = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

        foreach ((Guid owner, Guid cluster, string name) in new[]
        {
            (tenant, ourCluster, "acme"),
            (otherTenant, theirCluster, "globex"),
        })
        {
            Guid environment = Guid.NewGuid();

            seed.Tenants.Add(new Tenant { Id = owner, Name = name, Slug = $"{name}-{owner:N}" });
            seed.Set<Data.Environment>().Add(new Data.Environment
            {
                Id = environment, TenantId = owner, Name = $"{name}-prod",
            });
            seed.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = cluster, TenantId = owner, EnvironmentId = environment,
                Name = $"{name}-cluster", ApiServerUrl = "https://k8s.example.com",
            });
        }

        seed.Set<AlertIncident>().Add(new AlertIncident
        {
            Id = incident, ClusterId = ourCluster,
            Fingerprint = "fp-acme", AlertName = "PodCrashLooping",
            Severity = "critical", Summary = "billing-api keeps restarting",
            StartsAt = DateTime.UtcNow.AddMinutes(-30), Status = IncidentStatus.Active,
        });

        seed.SaveChanges();
    }

    /// <summary>A webhook channel of the tenant's whose address ends in its name.</summary>
    private Guid SeedChannel(string name, Guid? customer = null)
    {
        NotificationChannel channel = new NotificationChannel
        {
            Id = Guid.NewGuid(), TenantId = tenant, CustomerId = customer, Name = name,
            Type = NotificationChannelType.Webhook,
            ConfigurationJson = $"{{\"url\":\"https://hooks.example.com/{name}\"}}",
        };

        db.NotificationChannels.Add(channel);
        db.SaveChanges();
        return channel.Id;
    }

    /// <summary>A rule written straight to the table, as one saved before the check would be.</summary>
    private void SeedRuleDirectly(Guid channel)
    {
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            Id = Guid.NewGuid(), TenantId = tenant, Name = "to-the-customer",
            Priority = 1, ChannelId = channel, MatchSeverity = "critical",
        });

        db.SaveChanges();
    }
}
