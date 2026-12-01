using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using EntKube.Web.Services.Clusters;
using EntKube.Web.Services.ScrapeMonitors;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using static EntKube.Web.Tests.ScrapedClusterFake;

namespace EntKube.Web.Tests;

/// <summary>
/// The data-service sections of the tenant page, rendered, with a role that is one step short of
/// what a button needs. Each story is told twice: the person who may not is refused and nothing is
/// written, and the person who may gets the write — so the refusal is the role's doing and not a
/// page that never wrote anything.
///
/// <para>Most refusals are tested on a <b>stale page</b>: the person opens the confirmation while
/// they hold the role, the role is taken away while the page is open, and then they confirm. The
/// buttons a role cannot use are disabled, so this is the only way a click reaches the handler —
/// and it is exactly the case the handler's own question exists for.</para>
///
/// <para>Rendered here: the cache, Kafka and RabbitMQ sections. Not rendered: Search (its first
/// render asks Elasticsearch, storage and the operator through a dozen collaborators), Storage
/// (it embeds the cloud connections panel, another area's component with its own services) and its
/// bucket browser (it lists the bucket over S3 before it draws a button), and the container
/// registry (every screen past the instance list is a live call to Harbor). Their guards are held
/// by <see cref="DataServicesWriteGuardTests"/>.</para>
/// </summary>
public sealed class DataServicesGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb = new(TestRootKey);
    private readonly VaultService vault;
    private readonly ToastService toasts = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid k8sClusterId = Guid.NewGuid();

    // What the person may do, as the tenant page hands it down — a source rather than a fixed
    // value, so a test can take a role away while the page is open.
    private readonly CascadingValueSource<EffectivePermissions> role = new(EffectivePermissions.Nothing, isFixed: false);

    public DataServicesGuardRenderTests()
    {
        Services.AddCascadingValue<EffectivePermissions>(_ => role);

        vault = testDb.CreateVaultService();
        EntKube.Web.Modules.Api.CatalogApi catalog = new(testDb.Factory);
        EntKube.Web.Modules.Api.DeliveryApi delivery = new(testDb.Factory);

        Services.AddSingleton(toasts);
        Services.AddSingleton<EntKube.Contracts.Delivery.IDeliveryApi>(delivery);
        Services.AddSingleton(new TenantService(testDb.Factory, vault, catalog));
        Services.AddSingleton(new RedisService(testDb.Factory, TestServices.NoClusterAccess, vault, catalog, delivery));
        Services.AddSingleton(new KafkaService(testDb.Factory, TestServices.NoClusterAccess, vault, catalog, delivery));
        Services.AddSingleton(new RabbitMQService(testDb.Factory, TestServices.NoClusterAccess, vault, catalog, delivery));
        Services.AddSingleton(BuildStorageService(catalog));
        JSInterop.Mode = JSRuntimeMode.Loose;

        using ApplicationDbContext db = testDb.CreateContext();
        Guid env = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = "entit" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = env, TenantId = tenantId, Name = "prod" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = k8sClusterId, TenantId = tenantId, EnvironmentId = env,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.SaveChanges();

        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    // The messaging section lists storage links for its backup picker, so it needs the storage
    // service; nothing here reaches a bucket or a cloud.
    private StorageService BuildStorageService(EntKube.Web.Modules.Api.CatalogApi catalog)
    {
        Mock<IKubernetesClientFactory> k8s = new();
        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(new Mock<IHttpClientFactory>().Object, agents);
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, testDb.Factory);
        OpenStackS3Service s3 = new(vault, httpFactory, keystone);
        StorageLinkClientFactory clients = new(vault, testDb.Factory, httpFactory, keystone);

        return new StorageService(
            testDb.Factory, vault, s3, keystone, relay, tunnel, agents, k8s.Object,
            new ClusterClientFactory(testDb.Factory, k8s.Object), catalog, clients);
    }

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    // Before the first render there is nobody to tell; once the page is open, the change reaches
    // it through its own dispatcher, as a role edited elsewhere would.
    private Task HoldAsync(EffectivePermissions permissions) => role.NotifyChangedAsync(permissions);

    private Task HoldAsync<TComponent>(IRenderedComponent<TComponent> page, EffectivePermissions permissions)
        where TComponent : IComponent =>
        page.InvokeAsync(() => role.NotifyChangedAsync(permissions));

    private void Seed(params object[] rows)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        db.AddRange(rows);
        db.SaveChanges();
    }

    private static Task ClickAsync<TComponent>(IRenderedComponent<TComponent> page, string text)
        where TComponent : IComponent =>
        page.InvokeAsync(() => page.FindAll("button").First(b => b.TextContent.Trim() == text).Click());

    private IEnumerable<string> Refusals => toasts.Toasts.Where(t => t.Level == ToastLevel.Error).Select(t => t.Message);

    // ───────────────────────────── Cache: deleting a Redis cluster ─────────────────────────────

    private RedisCluster SeedRedis()
    {
        RedisCluster redis = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = k8sClusterId,
            Name = "sessions", Namespace = "ot-operators", RedisVersion = "v7.0.15", StorageSize = "1Gi",
            Status = RedisClusterStatus.Running,
        };
        Seed(redis);
        return redis;
    }

    private RedisCluster RedisRow(Guid id)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return db.Set<RedisCluster>().AsNoTracking().Single(c => c.Id == id);
    }

    private async Task<IRenderedComponent<CacheTab>> OpenRedisAsync(RedisCluster redis)
    {
        IRenderedComponent<CacheTab> tab = Render<CacheTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain(redis.Name));

        await tab.InvokeAsync(() => tab.Find(".card-header").Click());
        tab.WaitForAssertion(() => tab.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Delete"));
        return tab;
    }

    [Fact]
    public async Task Running_the_cache_is_not_enough_to_delete_a_redis_cluster()
    {
        RedisCluster redis = SeedRedis();
        await HoldAsync(Holding((TenantFeature.Cache, AccessLevel.Manage)));
        IRenderedComponent<CacheTab> tab = await OpenRedisAsync(redis);
        await ClickAsync(tab, "Delete");

        // The role is cut to Edit while the confirmation is on screen.
        await HoldAsync(tab, Holding((TenantFeature.Cache, AccessLevel.Edit)));
        await ClickAsync(tab, "Confirm Delete");

        RedisRow(redis.Id).Status.Should().Be(RedisClusterStatus.Running, "the delete never started");
        Refusals.Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Cache, AccessLevel.Manage));
    }

    [Fact]
    public async Task Whoever_brings_caches_into_being_deletes_one()
    {
        RedisCluster redis = SeedRedis();
        await HoldAsync(Holding((TenantFeature.Cache, AccessLevel.Manage)));
        IRenderedComponent<CacheTab> tab = await OpenRedisAsync(redis);

        await ClickAsync(tab, "Delete");
        await ClickAsync(tab, "Confirm Delete");

        // The delete started: it marked the cluster and then reached for a cluster this test does
        // not have, which it records as the failure.
        tab.WaitForAssertion(() => RedisRow(redis.Id).Status.Should().Be(RedisClusterStatus.Failed));
        Refusals.Should().NotContain(PermissionGuard.RefusalFor(TenantFeature.Cache, AccessLevel.Manage));
    }

    [Fact]
    public async Task Someone_who_only_runs_the_cache_is_not_offered_the_delete()
    {
        RedisCluster redis = SeedRedis();
        await HoldAsync(Holding((TenantFeature.Cache, AccessLevel.Edit)));
        IRenderedComponent<CacheTab> tab = await OpenRedisAsync(redis);

        tab.FindAll("button").Single(b => b.TextContent.Trim() == "Delete").HasAttribute("disabled").Should().BeTrue();
    }

    // ───────────────────────────── Cache: the admin password ─────────────────────────────

    private const string RedisPassword = "redis-admin-pw-7f3e";

    [Fact]
    public async Task Running_the_cache_does_not_put_its_admin_password_on_the_page()
    {
        RedisCluster redis = SeedRedis();
        await vault.SetRedisClusterSecretAsync(tenantId, redis.Id, "REDIS_PASSWORD", RedisPassword);
        await HoldAsync(Holding((TenantFeature.Cache, AccessLevel.Manage)));

        IRenderedComponent<CacheTab> tab = await OpenRedisAsync(redis);

        tab.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Admin connection"));
        tab.Markup.Should().NotContain(RedisPassword);
    }

    [Fact]
    public async Task Whoever_may_see_secrets_opens_the_admin_connection()
    {
        RedisCluster redis = SeedRedis();
        await vault.SetRedisClusterSecretAsync(tenantId, redis.Id, "REDIS_PASSWORD", RedisPassword);
        await HoldAsync(Holding((TenantFeature.Cache, AccessLevel.View), (TenantFeature.Secrets, AccessLevel.View)));
        IRenderedComponent<CacheTab> tab = await OpenRedisAsync(redis);

        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Contains("Admin connection")).Click());

        // The password is loaded masked; the eye beside it shows it.
        tab.WaitForAssertion(() => tab.FindAll("button").Should().Contain(b => b.QuerySelector("i.bi-eye") != null));
        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.QuerySelector("i.bi-eye") != null).Click());

        tab.WaitForAssertion(() => tab.Markup.Should().Contain(RedisPassword));
    }

    // ───────────────────────────── Kafka: deleting a topic ─────────────────────────────

    private KafkaTopic SeedTopic()
    {
        KafkaCluster kafka = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = k8sClusterId,
            Name = "events", Namespace = "kafka", KafkaVersion = "4.0.0", StorageSize = "10Gi",
            Status = KafkaClusterStatus.Running,
        };
        KafkaTopic topic = new() { Id = Guid.NewGuid(), TenantId = tenantId, KafkaClusterId = kafka.Id, Name = "orders" };
        Seed(kafka, topic);
        return topic;
    }

    private bool TopicExists(Guid id)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return db.Set<KafkaTopic>().AsNoTracking().Any(t => t.Id == id);
    }

    private async Task<IRenderedComponent<KafkaTab>> AskToDeleteTheTopicAsync()
    {
        IRenderedComponent<KafkaTab> tab = Render<KafkaTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("events"));

        await tab.InvokeAsync(() => tab.Find(".card-header").Click());
        tab.WaitForAssertion(() => tab.FindAll("button[aria-label='Delete topic']").Should().ContainSingle());
        await tab.InvokeAsync(() => tab.Find("button[aria-label='Delete topic']").Click());
        return tab;
    }

    [Fact]
    public async Task Running_kafka_is_not_enough_to_throw_a_topics_messages_away()
    {
        KafkaTopic topic = SeedTopic();
        await HoldAsync(Holding((TenantFeature.Messaging, AccessLevel.Edit)));

        IRenderedComponent<KafkaTab> tab = await AskToDeleteTheTopicAsync();
        await ClickAsync(tab, "Delete topic");

        TopicExists(topic.Id).Should().BeTrue();
        Refusals.Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Messaging, AccessLevel.Manage));
    }

    [Fact]
    public async Task Whoever_brings_brokers_into_being_deletes_a_topic()
    {
        KafkaTopic topic = SeedTopic();
        await HoldAsync(Holding((TenantFeature.Messaging, AccessLevel.Manage)));

        IRenderedComponent<KafkaTab> tab = await AskToDeleteTheTopicAsync();
        await ClickAsync(tab, "Delete topic");

        tab.WaitForAssertion(() => TopicExists(topic.Id).Should().BeFalse());
    }

    // ───────────────────────────── RabbitMQ: the admin credentials ─────────────────────────────

    private const string BrokerPassword = "rabbit-admin-pw-91c2";

    private async Task<IRenderedComponent<MessagingTab>> OpenTheBrokersCredentialsAsync()
    {
        RabbitMQCluster broker = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = k8sClusterId,
            Name = "orders", Namespace = "mq", RabbitMQVersion = "4.2", StorageSize = "10Gi",
            IsOperatorManaged = true, Status = RabbitMQClusterStatus.Running,
        };
        Seed(broker);
        await vault.SetRabbitMQClusterSecretAsync(tenantId, broker.Id, "RABBITMQ_USERNAME", "default_user_x");
        await vault.SetRabbitMQClusterSecretAsync(tenantId, broker.Id, "RABBITMQ_PASSWORD", BrokerPassword);

        IRenderedComponent<MessagingTab> tab = Render<MessagingTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("orders"));
        await tab.InvokeAsync(() => tab.Find(".card-header").Click());
        tab.WaitForAssertion(() => tab.FindAll("button[role='tab']").Should().Contain(b => b.TextContent.Trim() == "Credentials"));
        await tab.InvokeAsync(() => tab.FindAll("button[role='tab']").First(b => b.TextContent.Trim() == "Credentials").Click());
        return tab;
    }

    /// <summary>
    /// The tab used to say the credentials were "not yet in vault" to anyone it did not show
    /// them to — which was false, and sent a broker admin to press Sync for nothing.
    /// </summary>
    [Fact]
    public async Task A_broker_admin_who_may_not_see_secrets_is_told_the_credentials_are_hidden_and_why()
    {
        await HoldAsync(Holding((TenantFeature.Messaging, AccessLevel.Manage)));

        IRenderedComponent<MessagingTab> tab = await OpenTheBrokersCredentialsAsync();

        tab.WaitForAssertion(() => tab.Find("[data-credentials-hidden]").TextContent
            .Should().Contain("hidden — needs Secrets & certificates: View"));
        tab.Markup.Should().NotContain(BrokerPassword).And.NotContain("not yet in vault");
        Refusals.Should().BeEmpty("opening a tab is not a refused action");
    }

    [Fact]
    public async Task Whoever_may_see_secrets_gets_the_brokers_credentials()
    {
        await HoldAsync(Holding((TenantFeature.Messaging, AccessLevel.View), (TenantFeature.Secrets, AccessLevel.View)));

        IRenderedComponent<MessagingTab> tab = await OpenTheBrokersCredentialsAsync();

        tab.WaitForAssertion(() => tab.Markup.Should().Contain(BrokerPassword));
        tab.FindAll("[data-credentials-hidden]").Should().BeEmpty();
    }
}

/// <summary>
/// The RabbitMQ monitoring panel's one write: applying the scrape monitors of a whole Kubernetes
/// cluster. It is monitoring configuration wherever the panel is shown, so a broker's own admin
/// without Monitoring: Edit applies nothing, and is told so beside the button.
/// </summary>
public sealed class RabbitMQMonitoringGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(
        "dGhpcyBpcyBhIDMyIGJ5dGUga2V5ISEhMTIzNDU2Nzg=");

    private readonly InterceptingTestDb testDb = new(TestRootKey);
    private readonly ScrapedClusterFake cluster = new();
    private readonly CountingMonitors monitors = new();
    private readonly CascadingValueSource<EffectivePermissions> role = new(EffectivePermissions.Nothing, isFixed: false);

    public RabbitMQMonitoringGuardRenderTests()
    {
        Services.AddCascadingValue<EffectivePermissions>(_ => role);

        EntKube.Web.Modules.Api.CatalogApi catalog = new(testDb.Factory);
        EntKube.Web.Modules.Api.DeliveryApi delivery = new(testDb.Factory);
        Services.AddSingleton(cluster.Prometheus);
        Services.AddSingleton<IDbContextFactory<DataServicesDbContext>>(testDb.Factory);
        Services.AddSingleton<IScrapeMonitors>(monitors);
        Services.AddSingleton(new RabbitMQService(
            testDb.Factory, TestServices.NoClusterAccess, testDb.CreateVaultService(), catalog, delivery));

        cluster.ServeList(PrometheusesPath, ReadsEverything);
        cluster.ServeList(PodMonitorsPath);
        cluster.ServeList(ServiceMonitorsPath);
        cluster.Query = q => q.Contains("or vector(0)") ? Series("0") : NoSeries;

        using ApplicationDbContext db = testDb.CreateContext();
        Guid env = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = cluster.TenantId, Name = "Owner", Slug = "owner" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = env, TenantId = cluster.TenantId, Name = "prod" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = cluster.ClusterId, TenantId = cluster.TenantId, EnvironmentId = env,
            Name = "prod", ApiServerUrl = "https://k8s.example.com",
        });
        db.Add(new RabbitMQCluster
        {
            Id = Guid.NewGuid(), TenantId = cluster.TenantId, KubernetesClusterId = cluster.ClusterId,
            Name = "orders", Namespace = "mq", RabbitMQVersion = "4.2", StorageSize = "10Gi", IsOperatorManaged = true,
        });
        db.SaveChanges();
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    private IRenderedComponent<RabbitMQMonitoringPanel> Panel()
    {
        IRenderedComponent<RabbitMQMonitoringPanel> cut = Render<RabbitMQMonitoringPanel>(ps => ps
            .Add(p => p.ClusterId, cluster.ClusterId).Add(p => p.TenantId, cluster.TenantId));
        cut.WaitForAssertion(() => cut.Markup.Should().NotContain("Loading RabbitMQ metrics"));
        return cut;
    }

    private static AngleSharp.Dom.IElement ApplyButton(IRenderedComponent<RabbitMQMonitoringPanel> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Contains("Apply monitors now"));

    /// <summary>
    /// The button is disabled for this role, so the click is sent by hand — straight to the
    /// handler the button is wired to, as a crafted event would be. The handler has to refuse it.
    /// </summary>
    [Fact]
    public async Task A_broker_admin_without_monitoring_edit_applies_no_monitors_and_is_told_why()
    {
        await role.NotifyChangedAsync(Holding((TenantFeature.Messaging, AccessLevel.Manage), (TenantFeature.Monitoring, AccessLevel.View)));
        IRenderedComponent<RabbitMQMonitoringPanel> cut = Panel();
        ApplyButton(cut).HasAttribute("disabled").Should().BeTrue("the button is a courtesy");

        ulong handler = ulong.Parse(ApplyButton(cut).GetAttribute("blazor:onclick")!, System.Globalization.CultureInfo.InvariantCulture);
        Microsoft.AspNetCore.Components.RenderTree.EventFieldInfo field = new() { ComponentId = cut.ComponentId, FieldValue = "" };
        await cut.InvokeAsync(() => Renderer.DispatchEventAsync(handler, field, new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));

        monitors.Applied.Should().Be(0);
        cut.WaitForAssertion(() => cut.Find("[data-apply]").TextContent
            .Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Monitoring, AccessLevel.Edit)));
    }

    [Fact]
    public async Task Whoever_edits_monitoring_applies_the_clusters_monitors()
    {
        await role.NotifyChangedAsync(Holding((TenantFeature.Messaging, AccessLevel.View), (TenantFeature.Monitoring, AccessLevel.Edit)));
        IRenderedComponent<RabbitMQMonitoringPanel> cut = Panel();

        await cut.InvokeAsync(() => ApplyButton(cut).Click());

        cut.WaitForAssertion(() => monitors.Applied.Should().Be(1));
    }

    /// <summary>The engine, counting what was asked of it.</summary>
    private sealed class CountingMonitors : IScrapeMonitors
    {
        public int Applied { get; private set; }

        public Task<KubernetesOperationResult<ScrapeMonitorPlan>> PlanAsync(
            Guid tenantId, Guid clusterId, CancellationToken ct = default) =>
            Task.FromResult(KubernetesOperationResult<ScrapeMonitorPlan>.Success(new ScrapeMonitorPlan([], [], [])));

        public Task<KubernetesOperationResult<ScrapeMonitorPlan>> ApplyAsync(
            Guid tenantId, Guid clusterId, CancellationToken ct = default)
        {
            Applied++;
            return Task.FromResult(KubernetesOperationResult<ScrapeMonitorPlan>.Success(new ScrapeMonitorPlan([], [], [])));
        }
    }
}
