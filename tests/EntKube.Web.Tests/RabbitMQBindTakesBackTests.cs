using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Binding an app to a RabbitMQ broker either finishes, or leaves nothing behind.
///
/// <para>The binding used to be saved first and synced after. The first sync makes the app's own
/// user, gives it rights on the vhost, and only then vaults its password. When the rights could
/// not be given — a vhost that does not exist is enough — the user stayed on the broker, the
/// binding stayed in EntKube, and no password was vaulted: every later sync made a new password
/// and asked for the user again, which rabbitmqctl refuses because the user exists. The binding
/// could never be synced.</para>
///
/// <para>Now a first sync that fails takes back the user it made and the binding with it. And the
/// broker and the deployment are asked first to be the tenant's, so nothing is recorded — and
/// nothing taken back — on anyone else's.</para>
/// </summary>
public class RabbitMQBindTakesBackTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly RabbitMQService sut;

    /// <summary>Every rabbitmqctl command run on a broker pod, in order.</summary>
    private readonly List<string> ctl = [];

    /// <summary>Every object deleted from a cluster, as "kind/name".</summary>
    private readonly List<string> deleted = [];

    public RabbitMQBindTakesBackTests()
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
            .ReturnsAsync("patched");
        k8s.Setup(x => x.DeleteManifestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string kind, string name, string _, string _, CancellationToken _) => deleted.Add($"{kind}/{name}"))
            .Returns(Task.CompletedTask);

        sut = new RabbitMQService(
            testDb.Factory,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, k8s.Object),
            vault, new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory),
            logger: null,
            gate: TestServices.NewGate());
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A tenant with a cluster, an app deployed there and a broker on it. <paramref name="external"/>
    /// is a broker adopted from a Helm chart, always driven through rabbitmqctl.
    /// <paramref name="appsClusterReachable"/>, when given, puts the app on a cluster of its own, which
    /// EntKube has a kubeconfig for only when it is true; <paramref name="withKubeconfig"/> is then
    /// the broker's cluster alone.
    /// </summary>
    private async Task<(Guid TenantId, Guid DeploymentId, Guid BrokerId)> SeedAsync(
        string label, bool external, bool withKubeconfig = true, bool? appsClusterReachable = null)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), k8sId = Guid.NewGuid();
        Guid appsK8sId = appsClusterReachable is null ? k8sId : Guid.NewGuid();
        Guid customerId = Guid.NewGuid(), appId = Guid.NewGuid(), deploymentId = Guid.NewGuid();
        Guid brokerId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = label, Slug = $"{label}-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = k8sId, TenantId = tenantId, EnvironmentId = envId,
            Name = $"{label}-k8s", ApiServerUrl = $"https://{label}.example",
        });

        if (appsK8sId != k8sId)
        {
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = appsK8sId, TenantId = tenantId, EnvironmentId = envId,
                Name = $"{label}-apps-k8s", ApiServerUrl = $"https://apps.{label}.example",
            });
        }

        await db.SaveChangesAsync();

        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = $"{label} customer" });
        await db.SaveChangesAsync();
        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = label });
        await db.SaveChangesAsync();
        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = "web",
            Type = DeploymentType.Manual, ClusterId = appsK8sId, EnvironmentId = envId, Namespace = label,
        });
        db.RabbitMQClusters.Add(new RabbitMQCluster
        {
            Id = brokerId, TenantId = tenantId, KubernetesClusterId = k8sId,
            Name = "rabbit", Namespace = "messaging", RabbitMQVersion = "3.13", StorageSize = "10Gi",
            IsOperatorManaged = !external, StatefulSetName = external ? "mq-rabbitmq" : null,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);

        if (withKubeconfig)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, k8sId, TestKubeconfig.Valid);
        }

        if (appsClusterReachable == true)
        {
            await testDb.SeedKubeconfigAsync(vault, tenantId, appsK8sId, TestKubeconfig.Valid);
        }

        return (tenantId, deploymentId, brokerId);
    }

    /// <summary>rabbitmqctl on the broker pod; set_permissions fails when <paramref name="noSuchVhost"/>.</summary>
    private void Rabbitmqctl(bool noSuchVhost)
    {
        k8s.Setup(x => x.RunCommandOnPodAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<bool>()))
            .Returns((string _, string _, IReadOnlyList<string> command, string _, ChangeIntent _,
                      IReadOnlyDictionary<string, string>? _, CancellationToken _, int _, bool _) =>
            {
                // Passwords are not kept: the command is recorded up to the user name.
                ctl.Add(string.Join(' ', command.Take(3)));

                if (command.Contains("set_permissions") && noSuchVhost)
                {
                    throw new InvalidOperationException("kubectl exec failed (exit 70): Error: vhost /nowhere does not exist");
                }

                return Task.FromResult("");
            });
    }

    private async Task<int> BindingsAsync(Guid tenantId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.MessagingBindings.CountAsync(b => b.TenantId == tenantId);
    }

    private async Task<int> VaultedBindingPasswordsAsync(Guid brokerId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.VaultSecrets.CountAsync(s => s.RabbitMQClusterId == brokerId && s.Name.StartsWith("MB_"));
    }

    [Fact]
    public async Task A_first_sync_that_fails_takes_back_the_user_it_made_and_keeps_no_binding()
    {
        (Guid tenantId, Guid deploymentId, Guid brokerId) = await SeedAsync("shop", external: true);
        Rabbitmqctl(noSuchVhost: true);

        Func<Task> bind = () => sut.CreateMessagingBindingAsync(
            tenantId, brokerId, deploymentId, "/nowhere", "orders", null, "amqp");

        (await bind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("does not exist");

        ctl.Should().Contain(c => c.StartsWith("rabbitmqctl add_user mb-"));
        ctl.Should().Contain(c => c.StartsWith("rabbitmqctl delete_user mb-"), "the user it made is taken back");
        (await BindingsAsync(tenantId)).Should().Be(0);
        (await VaultedBindingPasswordsAsync(brokerId)).Should().Be(0);
    }

    [Fact]
    public async Task With_the_Topology_Operator_a_failed_first_sync_deletes_the_User_it_applied()
    {
        (Guid tenantId, Guid deploymentId, Guid brokerId) = await SeedAsync("shop", external: false);
        k8s.Setup(x => x.GetJsonAsync(
                "crd/vhosts.rabbitmq.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("{}");
        k8s.Setup(x => x.ApplyManifestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string manifest, string _, CancellationToken _) => manifest.Contains("kind: Permission")
                ? Task.FromException<string>(new InvalidOperationException("admission webhook denied the request"))
                : Task.FromResult("applied"));

        Func<Task> bind = () => sut.CreateMessagingBindingAsync(
            tenantId, brokerId, deploymentId, "/shop", "orders", null, "amqp");

        await bind.Should().ThrowAsync<InvalidOperationException>();

        deleted.Should().Contain(d => d.StartsWith("users.rabbitmq.com/rabbit-u-mb-"));
        (await BindingsAsync(tenantId)).Should().Be(0);
    }

    /// <summary>
    /// The user is made and its password vaulted, and then the app's Secret cannot be written. The
    /// password goes with the user: a vaulted password for a binding that no longer exists would be
    /// handed to nothing, and would open nothing.
    /// </summary>
    [Fact]
    public async Task A_first_sync_that_fails_at_the_apps_Secret_takes_back_the_vaulted_password_too()
    {
        (Guid tenantId, Guid deploymentId, Guid brokerId) = await SeedAsync("shop", external: true);
        Rabbitmqctl(noSuchVhost: false);
        k8s.Setup(x => x.MergeSecretKeysAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string?>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secrets \"amqp\" is forbidden"));

        Func<Task> bind = () => sut.CreateMessagingBindingAsync(
            tenantId, brokerId, deploymentId, "/shop", "orders", null, "amqp");

        (await bind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("forbidden");

        ctl.Should().Contain(c => c.StartsWith("rabbitmqctl set_permissions"), "the user was made and given its rights first");
        ctl.Should().Contain(c => c.StartsWith("rabbitmqctl delete_user mb-"));
        (await BindingsAsync(tenantId)).Should().Be(0);
        (await VaultedBindingPasswordsAsync(brokerId)).Should().Be(0);
    }

    [Fact]
    public async Task A_first_sync_that_succeeds_keeps_the_binding()
    {
        (Guid tenantId, Guid deploymentId, Guid brokerId) = await SeedAsync("shop", external: true);
        Rabbitmqctl(noSuchVhost: false);

        MessagingBinding made = await sut.CreateMessagingBindingAsync(
            tenantId, brokerId, deploymentId, "/shop", "orders", null, "amqp");

        (await BindingsAsync(tenantId)).Should().Be(1);
        (await VaultedBindingPasswordsAsync(brokerId)).Should().Be(1);
        ctl.Should().NotContain(c => c.Contains("delete_user"));
        made.Vhost.Should().Be("/shop");
    }

    [Fact]
    public async Task Another_tenants_broker_records_nothing_and_touches_nothing()
    {
        (Guid tenantId, Guid deploymentId, _) = await SeedAsync("shop", external: true);
        (_, _, Guid strangersBroker) = await SeedAsync("theirs", external: true);
        Rabbitmqctl(noSuchVhost: false);

        Func<Task> bind = () => sut.CreateMessagingBindingAsync(
            tenantId, strangersBroker, deploymentId, "/shop", "orders", null, "amqp");

        await bind.Should().ThrowAsync<InvalidOperationException>();

        (await BindingsAsync(tenantId)).Should().Be(0);
        ctl.Should().BeEmpty("nothing is run on a broker that is not ours");
    }

    /// <summary>
    /// A cluster EntKube has no way into could never have been given a user, and no user can be
    /// looked for there either. Asked first, it is refused before anything is recorded — rather than
    /// a binding kept "for unbinding later" that nothing could ever unbind.
    /// </summary>
    [Fact]
    public async Task A_cluster_with_no_kubeconfig_records_nothing_and_runs_nothing()
    {
        (Guid tenantId, Guid deploymentId, Guid brokerId) = await SeedAsync("shop", external: true, withKubeconfig: false);
        Rabbitmqctl(noSuchVhost: false);

        Func<Task> bind = () => sut.CreateMessagingBindingAsync(
            tenantId, brokerId, deploymentId, "/shop", "orders", null, "amqp");

        (await bind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kubeconfig").And.NotContain("kept");

        (await BindingsAsync(tenantId)).Should().Be(0);
        ctl.Should().BeEmpty();
    }

    /// <summary>
    /// The broker and the app may run on different Kubernetes clusters, and each needs its own way
    /// in: without the broker's, no user can be made or taken back; without the app's, its Secret
    /// cannot be written. Either one missing is refused before anything is recorded or run.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Either_cluster_with_no_kubeconfig_records_nothing_and_runs_nothing(
        bool brokersClusterReachable, bool appsClusterReachable)
    {
        (Guid tenantId, Guid deploymentId, Guid brokerId) = await SeedAsync(
            "shop", external: true, withKubeconfig: brokersClusterReachable, appsClusterReachable: appsClusterReachable);
        Rabbitmqctl(noSuchVhost: false);

        Func<Task> bind = () => sut.CreateMessagingBindingAsync(
            tenantId, brokerId, deploymentId, "/shop", "orders", null, "amqp");

        (await bind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kubeconfig").And.NotContain("kept");

        (await BindingsAsync(tenantId)).Should().Be(0);
        (await VaultedBindingPasswordsAsync(brokerId)).Should().Be(0);
        ctl.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_tenants_deployment_records_nothing_and_makes_no_user()
    {
        (Guid tenantId, _, Guid brokerId) = await SeedAsync("shop", external: true);
        (_, Guid strangersDeployment, _) = await SeedAsync("theirs", external: true);
        Rabbitmqctl(noSuchVhost: false);

        Func<Task> bind = () => sut.CreateMessagingBindingAsync(
            tenantId, brokerId, strangersDeployment, "/shop", "orders", null, "amqp");

        await bind.Should().ThrowAsync<InvalidOperationException>();

        (await BindingsAsync(tenantId)).Should().Be(0);
        ctl.Should().BeEmpty("no user is made for an app that is not ours");
    }
}
