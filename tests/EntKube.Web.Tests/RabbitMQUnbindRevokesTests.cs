using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.ClusterChanges;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Unbinding an app from a RabbitMQ broker takes the app's own user off the broker first, by the
/// same road that made it, and keeps the binding when it cannot.
///
/// <para>It used to delete the user as a Messaging Topology Operator <c>User</c> object whatever
/// the broker was, and to ignore every failure. On a broker driven through rabbitmqctl — one
/// without the Topology Operator, or one adopted from a Helm chart — there is no such object, the
/// delete failed in silence, and the binding and its vaulted password were dropped anyway: the
/// app's user stayed on the broker with full rights to its vhost, and nothing in EntKube showed it
/// any more. A cluster that could not be reached went the same way.</para>
/// </summary>
public class RabbitMQUnbindRevokesTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly RabbitMQService sut;

    /// <summary>Every rabbitmqctl command run on a broker pod, in order.</summary>
    private readonly List<string> ctl = [];

    /// <summary>Every object deleted from a cluster, as "kind/name", in order.</summary>
    private readonly List<string> deleted = [];

    public RabbitMQUnbindRevokesTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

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
    /// A tenant with a cluster, a broker on it, an app deployed there and that app bound to the
    /// broker and synced, so its password is in the vault. <paramref name="external"/> is a broker
    /// adopted from a Helm chart, which is always driven through rabbitmqctl.
    /// </summary>
    private async Task<(Guid TenantId, Guid BindingId, Guid BrokerId)> SeedAsync(bool external)
    {
        Guid tenantId = Guid.NewGuid(), envId = Guid.NewGuid(), k8sId = Guid.NewGuid();
        Guid customerId = Guid.NewGuid(), appId = Guid.NewGuid(), deploymentId = Guid.NewGuid();
        Guid brokerId = Guid.NewGuid(), bindingId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "shop", Slug = $"shop-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = k8sId, TenantId = tenantId, EnvironmentId = envId,
            Name = "shop-k8s", ApiServerUrl = "https://shop.example",
        });
        await db.SaveChangesAsync();

        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "shop customer" });
        await db.SaveChangesAsync();
        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "shop" });
        await db.SaveChangesAsync();
        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = "web",
            Type = DeploymentType.Manual, ClusterId = k8sId, EnvironmentId = envId, Namespace = "shop",
        });
        db.RabbitMQClusters.Add(new RabbitMQCluster
        {
            Id = brokerId, TenantId = tenantId, KubernetesClusterId = k8sId,
            Name = "rabbit", Namespace = "messaging", RabbitMQVersion = "3.13", StorageSize = "10Gi",
            IsOperatorManaged = !external, StatefulSetName = external ? "mq-rabbitmq" : null,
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
        await vault.SetRabbitMQClusterSecretAsync(
            tenantId, brokerId, RabbitMQService.BindingPasswordVaultKey(bindingId), "app-password");

        return (tenantId, bindingId, brokerId);
    }

    /// <summary>The Topology Operator is installed on the cluster: its CRDs answer.</summary>
    private void TopologyOperatorInstalled() =>
        k8s.Setup(x => x.GetJsonAsync(
                "crd/vhosts.rabbitmq.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("{}");

    /// <summary>
    /// rabbitmqctl on the broker pod. <paramref name="deleteFails"/> makes delete_user fail;
    /// <paramref name="usersListed"/> is what list_users answers afterwards.
    /// </summary>
    private void Rabbitmqctl(bool deleteFails = false, params string[] usersListed)
    {
        k8s.Setup(x => x.RunCommandOnPodAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string>(), It.IsAny<ChangeIntent>(), It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<bool>()))
            .Returns((string _, string _, IReadOnlyList<string> command, string _, ChangeIntent _,
                      IReadOnlyDictionary<string, string>? _, CancellationToken _, int _, bool _) =>
            {
                ctl.Add(string.Join(' ', command));

                if (command.Contains("delete_user") && deleteFails)
                {
                    throw new InvalidOperationException("kubectl exec failed (exit 70): Error: something went wrong");
                }

                if (command.Contains("list_users"))
                {
                    return Task.FromResult(
                        "[" + string.Join(",", usersListed.Select(u => $"{{\"user\":\"{u}\",\"tags\":[]}}")) + "]");
                }

                return Task.FromResult("");
            });
    }

    private async Task<bool> BindingKeptAsync(Guid bindingId)
    {
        await using ApplicationDbContext read = testDb.CreateContext();

        return await read.MessagingBindings.AnyAsync(b => b.Id == bindingId);
    }

    private Task<string?> VaultedPasswordAsync(Guid tenantId, Guid brokerId, Guid bindingId) =>
        vault.GetRabbitMQClusterSecretValueAsync(tenantId, brokerId, RabbitMQService.BindingPasswordVaultKey(bindingId));

    [Fact]
    public async Task On_a_broker_driven_through_rabbitmqctl_the_apps_user_is_deleted_there()
    {
        (Guid tenantId, Guid bindingId, Guid brokerId) = await SeedAsync(external: true);
        Rabbitmqctl();

        await sut.DeleteMessagingBindingAsync(tenantId, bindingId);

        ctl.Should().Contain($"rabbitmqctl delete_user mb-{bindingId:N}");
        (await BindingKeptAsync(bindingId)).Should().BeFalse();
        (await VaultedPasswordAsync(tenantId, brokerId, bindingId)).Should().BeNull();
    }

    [Fact]
    public async Task When_rabbitmqctl_cannot_delete_the_user_the_binding_and_its_password_are_kept()
    {
        (Guid tenantId, Guid bindingId, Guid brokerId) = await SeedAsync(external: true);
        Rabbitmqctl(deleteFails: true, "admin", $"mb-{bindingId:N}");

        Func<Task> unbind = () => sut.DeleteMessagingBindingAsync(tenantId, bindingId);

        (await unbind.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("kept");
        (await BindingKeptAsync(bindingId)).Should().BeTrue("its user still opens the broker");
        (await VaultedPasswordAsync(tenantId, brokerId, bindingId)).Should().Be("app-password");
    }

    [Fact]
    public async Task A_user_already_gone_from_the_broker_lets_the_binding_go()
    {
        // Someone removed the user on the Users tab first: delete_user fails, and the listing
        // shows the user is not there. There is nothing left to revoke.
        (Guid tenantId, Guid bindingId, _) = await SeedAsync(external: true);
        Rabbitmqctl(deleteFails: true, "admin");

        await sut.DeleteMessagingBindingAsync(tenantId, bindingId);

        (await BindingKeptAsync(bindingId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_listing_that_cannot_be_read_does_not_count_as_the_user_being_gone()
    {
        // Every broker has at least its admin user, so an empty listing means it was not read.
        (Guid tenantId, Guid bindingId, _) = await SeedAsync(external: true);
        Rabbitmqctl(deleteFails: true);

        Func<Task> unbind = () => sut.DeleteMessagingBindingAsync(tenantId, bindingId);

        await unbind.Should().ThrowAsync<InvalidOperationException>();
        (await BindingKeptAsync(bindingId)).Should().BeTrue();
    }

    [Fact]
    public async Task With_the_Topology_Operator_its_User_Permission_and_password_Secret_are_deleted()
    {
        // The kinds are named in full: on a cluster that also runs the MariaDB operator, a bare
        // "user" may be the MariaDB one.
        (Guid tenantId, Guid bindingId, _) = await SeedAsync(external: false);
        TopologyOperatorInstalled();

        await sut.DeleteMessagingBindingAsync(tenantId, bindingId);

        string user = $"rabbit-u-mb-{bindingId:N}";
        deleted.Should().ContainInOrder(
            $"users.rabbitmq.com/{user}",
            $"permissions.rabbitmq.com/rabbit-perm-mb-{bindingId:N}-shop",
            $"secret/{user}-credentials");
        (await BindingKeptAsync(bindingId)).Should().BeFalse();
    }

    [Fact]
    public async Task When_the_User_cannot_be_deleted_the_binding_is_kept()
    {
        (Guid tenantId, Guid bindingId, Guid brokerId) = await SeedAsync(external: false);
        TopologyOperatorInstalled();
        k8s.Setup(x => x.DeleteManifestAsync(
                "users.rabbitmq.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Unable to connect to the server"));

        Func<Task> unbind = () => sut.DeleteMessagingBindingAsync(tenantId, bindingId);

        await unbind.Should().ThrowAsync<InvalidOperationException>();
        (await BindingKeptAsync(bindingId)).Should().BeTrue();
        (await VaultedPasswordAsync(tenantId, brokerId, bindingId)).Should().Be("app-password");
    }
}
