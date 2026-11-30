using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// What the customer portal shows of a messaging binding: the keys the app's Secret receives.
///
/// <para>A customer whose app cannot reach its broker wants to check the host, the vhost and the
/// password the app was handed. The portal reads them the way the sync writes them, from the same
/// vault entry and through the same key builder, so what it shows is what the Secret holds. It
/// shows them only for the app's own bindings, and looking never provisions anything: a binding
/// that has not been synced yet has no user on the broker, and says so.</para>
/// </summary>
public class MessagingConnectionTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly RabbitMQService sut;

    private readonly List<(string Name, string Namespace, IReadOnlyDictionary<string, string?> Keys)> merged = [];

    public MessagingConnectionTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.EnsureNamespaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string name, string ns, IReadOnlyDictionary<string, string?> keys,
                       IReadOnlyDictionary<string, string>? _, string _, string? _,
                       CancellationToken _) => merged.Add((name, ns, keys)))
            .ReturnsAsync("patched");

        sut = new RabbitMQService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            vault, new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory));
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A tenant with a cluster, a broker on it, an app deployed there and that app bound to the
    /// broker. The binding's password is in the vault only when <paramref name="synced"/> — the
    /// first sync is what creates it.
    /// </summary>
    private async Task<(Guid TenantId, Guid AppId, Guid BindingId, Guid BrokerId)> SeedAsync(
        string label, bool synced = true)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), k8sId = Guid.NewGuid();
        Guid customerId = Guid.NewGuid(), appId = Guid.NewGuid(), deploymentId = Guid.NewGuid();
        Guid brokerId = Guid.NewGuid(), bindingId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = k8sId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{label}-k8s", ApiServerUrl = $"https://{label}.example",
        });
        await db.SaveChangesAsync();

        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = $"{label} customer" });
        await db.SaveChangesAsync();
        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = $"{label}-app" });
        await db.SaveChangesAsync();
        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = $"{label}-deploy",
            Type = DeploymentType.Manual, ClusterId = k8sId, EnvironmentId = envId, Namespace = $"{label}-ns",
        });
        db.RabbitMQClusters.Add(new RabbitMQCluster
        {
            Id = brokerId, TenantId = tenantId, KubernetesClusterId = k8sId,
            Name = "rabbit", Namespace = "messaging", RabbitMQVersion = "3.13", StorageSize = "10Gi",
        });
        await db.SaveChangesAsync();
        db.MessagingBindings.Add(new MessagingBinding
        {
            Id = bindingId, RabbitMQClusterId = brokerId, AppDeploymentId = deploymentId,
            TenantId = tenantId, Vhost = "/shop", QueueName = "orders", KubernetesSecretName = "amqp",
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, k8sId, TestKubeconfig.Valid);

        if (synced)
        {
            await vault.SetRabbitMQClusterSecretAsync(
                tenantId, brokerId, RabbitMQService.BindingPasswordVaultKey(bindingId), $"pw-{label}");
        }

        return (tenantId, appId, bindingId, brokerId);
    }

    [Fact]
    public async Task The_portal_shows_exactly_the_keys_the_sync_writes()
    {
        (Guid tenantId, Guid appId, Guid bindingId, _) = await SeedAsync("ours");
        await sut.SyncMessagingBindingAsync(tenantId, bindingId);

        AppConnection? shown = await sut.ConnectionForAppAsync(tenantId, appId, bindingId);

        shown.Should().NotBeNull();
        shown!.Keys.Should().BeEquivalentTo(merged.Single().Keys.Where(k => k.Value is not null),
            "a key the sync sets to null is deleted from the Secret, so it is not something the Secret holds");
        shown.Keys["RABBITMQ_PASSWORD"].Should().Be("pw-ours");
        shown.SecretName.Should().Be("amqp");
        shown.Namespace.Should().Be("ours-ns");
        shown.Notice.Should().BeNull();
    }

    /// <summary>
    /// A binding that names no queue or exchange has those keys deleted from the app's Secret by
    /// the sync. Listing them as values the portal "does not show" would say the Secret holds them.
    /// </summary>
    [Fact]
    public async Task A_queue_or_exchange_the_binding_does_not_name_is_not_listed()
    {
        (Guid tenantId, Guid appId, Guid bindingId, _) = await SeedAsync("ours");
        await db.MessagingBindings.Where(b => b.Id == bindingId)
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.QueueName, (string?)null));

        AppConnection shown = (await sut.ConnectionForAppAsync(tenantId, appId, bindingId))!;

        shown.Keys.Should().NotContainKey("RABBITMQ_QUEUE").And.NotContainKey("RABBITMQ_EXCHANGE");
    }

    [Fact]
    public async Task A_binding_never_synced_says_so_and_looking_creates_nothing()
    {
        (Guid tenantId, Guid appId, Guid bindingId, Guid brokerId) = await SeedAsync("ours", synced: false);

        AppConnection shown = (await sut.ConnectionForAppAsync(tenantId, appId, bindingId))!;

        shown.Keys["RABBITMQ_PASSWORD"].Should().BeNull();
        shown.Keys["RABBITMQ_URL"].Should().BeNull();
        shown.Keys["RABBITMQ_VHOST"].Should().Be("/shop");
        shown.Notice.Should().Contain("not been synced");
        (await vault.GetRabbitMQClusterSecretValueAsync(
                tenantId, brokerId, RabbitMQService.BindingPasswordVaultKey(bindingId)))
            .Should().BeNull("looking must not create the password a sync would");
        merged.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_tenants_or_another_apps_binding_shows_nothing()
    {
        (Guid ourTenant, Guid ourApp, Guid ourBinding, _) = await SeedAsync("ours");
        (Guid theirTenant, Guid theirApp, Guid theirBinding, _) = await SeedAsync("theirs");

        (await sut.ConnectionForAppAsync(ourTenant, ourApp, theirBinding)).Should().BeNull();
        (await sut.ConnectionForAppAsync(ourTenant, theirApp, theirBinding)).Should().BeNull();
        (await sut.ConnectionForAppAsync(theirTenant, ourApp, ourBinding)).Should().BeNull();
        (await sut.ConnectionForAppAsync(theirTenant, theirApp, ourBinding)).Should().BeNull(
            "the binding exists, but not in this tenant nor for this app");
    }

    /// <summary>
    /// Two customers' apps in one tenant share a broker. Each sees its own binding's credentials
    /// and not the other's, although the tenant is the same.
    /// </summary>
    [Fact]
    public async Task Another_app_in_the_same_tenant_does_not_see_the_binding()
    {
        (Guid tenantId, Guid appId, Guid bindingId, _) = await SeedAsync("ours");

        Guid customerId = Guid.NewGuid(), otherAppId = Guid.NewGuid();
        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "neighbour" });
        await db.SaveChangesAsync();
        db.Apps.Add(new App { Id = otherAppId, CustomerId = customerId, Name = "neighbour-app" });
        await db.SaveChangesAsync();

        (await sut.ConnectionForAppAsync(tenantId, otherAppId, bindingId)).Should().BeNull();
        (await sut.ConnectionForAppAsync(tenantId, appId, bindingId)).Should().NotBeNull();
    }
}
