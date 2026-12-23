using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A storage link is a bucket's connection record and the keys to it. Plenty of things lean on
/// one: an app's deployment has its keys synced in through a binding, a Postgres cluster writes
/// its backups there, Harbor keeps its images there, the tenant's telemetry and support
/// attachments are sealed into it.
///
/// <para><b>What went wrong.</b> Deleting the link deleted it whatever still used it, and the
/// database's delete rules then did the damage quietly: bindings and dump records vanished with
/// it, and every database, broker, realm and registry that pointed at it was left pointing at
/// nothing — no backups, no image storage — without anyone being told. Deleting a Cleura bucket
/// was worse, because it removed the bucket itself at Cleura <em>first</em>.</para>
///
/// <para><b>What these tests hold.</b> While anything uses the link, deleting it (or its Cleura
/// bucket) is refused before anything changes, and the refusal names every user in plain words
/// so the operator knows what to move first.</para>
/// </summary>
public class StorageLinkInUseTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(
        "dGhpcyBpcyBhIDMyIGJ5dGUga2V5ISEhMTIzNDU2Nzg=");

    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly TestDbContextFactory dbFactory;
    private readonly VaultService vault;
    private readonly StorageService sut;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid otherTenantId = Guid.NewGuid();
    private readonly Guid envId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid linkId = Guid.NewGuid();

    public StorageLinkInUseTests()
    {
        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options);

        dbFactory = new TestDbContextFactory(connection);
        db.Database.EnsureCreated();

        vault = new VaultService(dbFactory, new VaultEncryptionService(TestRootKey), TestServices.NoClusterAccess);

        Mock<IHttpClientFactory> http = new();
        AgentRegistry agents = new(dbFactory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory osHttp = new(http.Object, agents);
        Mock<IKubernetesClientFactory> k8s = new();
        ClusterEgressRelay relay = new(NullLogger<ClusterEgressRelay>.Instance);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(osHttp, vault, tunnel, dbFactory);
        OpenStackS3Service s3 = new(vault, osHttp, keystone);
        StorageLinkClientFactory clients = new(vault, dbFactory, osHttp, keystone);

        sut = new StorageService(dbFactory, vault, s3, keystone, relay, tunnel, agents, k8s.Object,
            new EntKube.Web.Services.Clusters.ClusterClientFactory(dbFactory, k8s.Object),
            new EntKube.Web.Modules.Api.CatalogApi(dbFactory),
            clients);
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }

    // ──────── The refusals ────────

    [Fact]
    public async Task DeleteStorageLinkAsync_BoundToAnAppDeployment_IsRefusedAndNamesTheDeployment()
    {
        // An app deployment has the bucket's keys synced into its namespace through a binding.
        // Deleting the link used to take the binding with it, and the app lost its storage.
        await SeedLinkAsync();
        await SeedUseAsync("binding");

        Func<Task> act = () => sut.DeleteStorageLinkAsync(tenantId, linkId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*'media'*still in use*Used by: the app deployment 'shop-prod' through a storage binding*");

        await NothingWasDeletedAsync();
        (await CountAsync<StorageBinding>()).Should().Be(1, "the binding must survive the refusal");
    }

    [Fact]
    public async Task DeleteStorageLinkAsync_APostgresClusterBacksUpToIt_IsRefusedAndKeepsTheBackupTarget()
    {
        // The worst of the silent cases: the cluster's StorageLinkId was set to null and its
        // backups simply stopped having anywhere to go.
        await SeedLinkAsync();
        await SeedUseAsync("cnpg");

        Func<Task> act = () => sut.DeleteStorageLinkAsync(tenantId, linkId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Used by: the Postgres cluster 'orders' for backups*");

        await NothingWasDeletedAsync();

        using ApplicationDbContext check = dbFactory.CreateDbContext();
        CnpgCluster cluster = await check.CnpgClusters.SingleAsync();
        cluster.StorageLinkId.Should().Be(linkId, "the cluster must keep its backup target");
    }

    /// <summary>
    /// Every other kind of user, one at a time, each named the way an operator would look for it.
    /// </summary>
    [Theory]
    [InlineData("component-binding", "the component 'media-api' on cluster 'prod-1' through a storage binding")]
    [InlineData("mongo", "the MongoDB cluster 'sessions' for backups")]
    [InlineData("rabbitmq", "the RabbitMQ cluster 'events' for backups")]
    [InlineData("rabbitmq-backup", "2 backups of the RabbitMQ cluster 'events-old' kept in it")]
    [InlineData("keycloak-realm", "the Keycloak realm 'customers' for backups")]
    [InlineData("keycloak-backup", "1 backup of the Keycloak realm 'staff' kept in it")]
    [InlineData("harbor", "the Harbor registry 'harbor' on cluster 'prod-1' for its image storage")]
    [InlineData("dump", "1 Postgres dump of the database 'legacy' kept in it")]
    [InlineData("elasticsearch", "the Elasticsearch cluster 'search' for snapshots")]
    [InlineData("baremetal", "the bare-metal cluster 'prod-1' for etcd snapshots")]
    [InlineData("etcd-snapshot", "1 etcd snapshot of the cluster 'prod-1' kept in it")]
    [InlineData("mail", "the mail server 'mail.example.com' for message storage")]
    [InlineData("telemetry", "this tenant's telemetry storage (logs, traces and RUM)")]
    [InlineData("support-setting", "support ticket attachments, which are kept in it")]
    [InlineData("ticket-attachment", "2 ticket attachments kept in it")]
    [InlineData("component-config", "the component 'loki' on cluster 'prod-1' for its storage")]
    public async Task DeleteStorageLinkAsync_InUse_IsRefusedAndNamesTheUser(string use, string expected)
    {
        await SeedLinkAsync();
        await SeedUseAsync(use);

        Func<Task> act = () => sut.DeleteStorageLinkAsync(tenantId, linkId);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(expected);

        await NothingWasDeletedAsync();
    }

    [Fact]
    public async Task DeleteStorageLinkAsync_SeveralUsers_NamesEveryOneOfThem()
    {
        // One refusal that lists everything, so the operator does not move one thing, try
        // again and only then learn about the next.
        await SeedLinkAsync();
        await SeedUseAsync("binding");
        await SeedUseAsync("cnpg");
        await SeedUseAsync("telemetry");

        Func<Task> act = () => sut.DeleteStorageLinkAsync(tenantId, linkId);

        string message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;

        message.Should().Contain("the app deployment 'shop-prod' through a storage binding")
            .And.Contain("the Postgres cluster 'orders' for backups")
            .And.Contain("this tenant's telemetry storage");

        await NothingWasDeletedAsync();
    }

    [Fact]
    public async Task DeleteCleuraS3BucketAsync_InUse_IsRefusedBeforeTheBucketIsTouched()
    {
        // The bucket at Cleura used to be deleted first and the link second, so by the time
        // anything could have objected the data was already gone.
        await SeedLinkAsync();
        await SeedUseAsync("cnpg");

        Func<Task> act = () => sut.DeleteCleuraS3BucketAsync(tenantId, linkId);

        // The bucket's endpoint is on ".invalid", a name that never resolves, so any attempt to
        // reach the bucket ends in a network error instead of this refusal. Getting exactly the
        // refusal is the proof the bucket was never tried. (With no egress hop the S3 client uses
        // its own HTTP stack, so there is no client of ours to record the call on.)
        await act.Should().ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*Used by: the Postgres cluster 'orders' for backups*");

        await NothingWasDeletedAsync();
    }

    // ──────── What does not hold a link ────────

    [Fact]
    public async Task DeleteStorageLinkAsync_OnlyAnAllowance_StillDeletes()
    {
        // An allowance says an app MAY use the bucket; it is a permission, not a use, and it
        // goes with the link. Refusing on it would leave a link nobody can delete without first
        // editing every app's allow-list.
        await SeedLinkAsync();
        await SeedUseAsync("allowance");

        await sut.DeleteStorageLinkAsync(tenantId, linkId);

        (await CountAsync<StorageLink>()).Should().Be(0);
        (await vault.GetStorageLinkSecretsAsync(tenantId, linkId, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteStorageLinkAsync_Unused_DeletesTheLinkAndItsKeys()
    {
        await SeedLinkAsync();

        await sut.DeleteStorageLinkAsync(tenantId, linkId);

        (await CountAsync<StorageLink>()).Should().Be(0);
        (await vault.GetStorageLinkSecretsAsync(tenantId, linkId, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteStorageLinkAsync_AnotherTenantsRow_IsNeverNamedInTheRefusal()
    {
        // Every lookup is the tenant's own. A stranger's row that somehow carries this link's id
        // must not have its name read out to us.
        await SeedLinkAsync();
        await SeedUseAsync("cnpg");
        await SeedStrangersPostgresClusterAsync("their-secret-db");

        Func<Task> act = () => sut.DeleteStorageLinkAsync(tenantId, linkId);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("'orders'").And.NotContain("their-secret-db");
    }

    // ──────── Helpers ────────

    /// <summary>
    /// The tenant, its production cluster "prod-1", and a Cleura bucket link called "media" with
    /// its two keys in the vault.
    /// </summary>
    private async Task SeedLinkAsync()
    {
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });
        db.Tenants.Add(new Tenant { Id = otherTenantId, Name = "Other", Slug = "other" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "Production" });

        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = "prod-1", ApiServerUrl = "https://k8s.example.com",
        });

        OpenStackConnection os = new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = "Cleura Kna1",
            AuthUrl = "https://identity.example.com:5000/v3", Region = "Kna1",
            Username = "user", ProjectId = "project-1",
        };

        db.OpenStackConnections.Add(os);

        db.StorageLinks.Add(new StorageLink
        {
            Id = linkId, TenantId = tenantId, EnvironmentId = envId,
            Provider = StorageProvider.CleuraS3, Name = "media",
            Endpoint = "https://s3.cleura.invalid:8080", BucketName = "media-bucket", Region = "Kna1",
            OpenStackConnectionId = os.Id,
        });

        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "ACCESS_KEY", "AK", default);
        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "SECRET_KEY", "SK", default);
    }

    /// <summary>Seeds one kind of user of the link, named as the expected refusal names it.</summary>
    private async Task SeedUseAsync(string use)
    {
        switch (use)
        {
            case "binding":
            {
                Guid deploymentId = await SeedDeploymentAsync("shop-prod");
                db.StorageBindings.Add(new StorageBinding
                {
                    Id = Guid.NewGuid(), StorageLinkId = linkId, AppDeploymentId = deploymentId,
                    KubernetesSecretName = "shop-storage",
                });
                break;
            }

            case "allowance":
            {
                Guid appId = await SeedAppAsync("shop");
                db.AppAllowedStorages.Add(new AppAllowedStorage
                {
                    Id = Guid.NewGuid(), AppId = appId, EnvironmentId = envId, StorageLinkId = linkId,
                });
                break;
            }

            case "component-binding":
            {
                ClusterComponent component = SeedComponent("media-api", configuration: null);
                db.StorageBindings.Add(new StorageBinding
                {
                    Id = Guid.NewGuid(), StorageLinkId = linkId, ComponentId = component.Id,
                    KubernetesSecretName = "media-api-storage",
                });
                break;
            }

            case "cnpg":
            {
                db.CnpgClusters.Add(new CnpgCluster
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId,
                    Name = "orders", Namespace = "db", PostgresVersion = "16", StorageSize = "10Gi",
                    StorageLinkId = linkId,
                });
                break;
            }

            case "mongo":
            {
                db.MongoClusters.Add(new MongoCluster
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId,
                    Name = "sessions", Namespace = "db", MongoVersion = "7.0", StorageSize = "10Gi",
                    StorageLinkId = linkId,
                });
                break;
            }

            case "rabbitmq":
            {
                db.RabbitMQClusters.Add(NewRabbit("events", linkId));
                break;
            }

            case "rabbitmq-backup":
            {
                RabbitMQCluster rabbit = NewRabbit("events-old", storageLinkId: null);
                db.RabbitMQClusters.Add(rabbit);

                for (int i = 0; i < 2; i++)
                {
                    db.RabbitMQBackups.Add(new RabbitMQBackup
                    {
                        Id = Guid.NewGuid(), RabbitMQClusterId = rabbit.Id, TenantId = tenantId,
                        ObjectKey = $"rabbit/{i}.json", ClusterName = "events-old", StorageLinkId = linkId,
                    });
                }

                break;
            }

            case "keycloak-realm":
            {
                db.KeycloakRealms.Add(NewRealm("customers", linkId));
                break;
            }

            case "keycloak-backup":
            {
                KeycloakRealm realm = NewRealm("staff", storageLinkId: null);
                db.KeycloakRealms.Add(realm);
                db.KeycloakBackups.Add(new KeycloakBackup
                {
                    Id = Guid.NewGuid(), KeycloakRealmId = realm.Id, TenantId = tenantId,
                    ObjectKey = "keycloak/staff.json", RealmName = "staff", StorageLinkId = linkId,
                });
                break;
            }

            case "harbor":
            {
                ClusterComponent component = SeedComponent("harbor", configuration: null);
                db.HarborComponentConfigs.Add(new HarborComponentConfig
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, ClusterComponentId = component.Id,
                    StorageLinkId = linkId,
                });
                break;
            }

            case "dump":
            {
                RegisteredPostgresInstance instance = new()
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId,
                    Name = "old-pg", Namespace = "pg", ServiceName = "old-pg", AdminPodName = "old-pg-0",
                };

                RegisteredPostgresDatabase database = new()
                {
                    Id = Guid.NewGuid(), RegisteredPostgresInstanceId = instance.Id,
                    Name = "legacy", Owner = "legacy_owner",
                };

                db.RegisteredPostgresInstances.Add(instance);
                db.RegisteredPostgresDatabases.Add(database);
                db.RegisteredPostgresDumps.Add(new RegisteredPostgresDump
                {
                    Id = Guid.NewGuid(), RegisteredPostgresDatabaseId = database.Id,
                    StorageLinkId = linkId, S3Key = "pg-dumps/legacy.sql",
                });
                break;
            }

            case "elasticsearch":
            {
                db.ElasticsearchClusters.Add(new ElasticsearchCluster
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId,
                    Name = "search", Namespace = "elastic", SnapshotStorageLinkId = linkId,
                });
                break;
            }

            case "baremetal":
            {
                db.BareMetalClusters.Add(NewBareMetal(linkId));
                break;
            }

            case "etcd-snapshot":
            {
                BareMetalCluster bareMetal = NewBareMetal(snapshotStorageLinkId: null);
                db.BareMetalClusters.Add(bareMetal);
                db.EtcdSnapshots.Add(new EtcdSnapshot
                {
                    Id = Guid.NewGuid(), BareMetalClusterId = bareMetal.Id, Reason = "before upgrade",
                    StorageLinkId = linkId, ObjectKey = "etcd/1.db",
                });
                break;
            }

            case "mail":
            {
                db.StalwartComponentConfigs.Add(new StalwartComponentConfig
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, Hostname = "mail.example.com",
                    BlobStorageLinkId = linkId,
                });
                break;
            }

            case "telemetry":
            {
                db.TelemetryStorageSettings.Add(new TelemetryStorageSetting
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, StorageLinkId = linkId,
                });
                break;
            }

            case "support-setting":
            {
                db.SupportAttachmentSettings.Add(new SupportAttachmentSetting
                {
                    TenantId = tenantId, StorageLinkId = linkId,
                });
                break;
            }

            case "ticket-attachment":
            {
                // Two kept in the bucket, and one that never made it there: only the kept ones
                // would be lost with the link.
                db.TicketAttachments.Add(NewAttachment("a.pdf", stored: true));
                db.TicketAttachments.Add(NewAttachment("b.pdf", stored: true));
                db.TicketAttachments.Add(NewAttachment("too-big.iso", stored: false));
                break;
            }

            case "component-config":
            {
                // Loki, Mimir, Tempo and Velero keep the link they write to in the component's
                // own configuration, not in a table of their own.
                SeedComponent("loki", configuration: $"{{\"StorageLinkId\":\"{linkId}\"}}");
                break;
            }

            default:
            {
                throw new ArgumentOutOfRangeException(nameof(use), use, "No seed for this use.");
            }
        }

        await db.SaveChangesAsync();
    }

    private async Task SeedStrangersPostgresClusterAsync(string name)
    {
        Guid strangerEnv = Guid.NewGuid();
        Guid strangerCluster = Guid.NewGuid();

        db.Set<Data.Environment>().Add(new Data.Environment { Id = strangerEnv, TenantId = otherTenantId, Name = "Production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = strangerCluster, TenantId = otherTenantId, EnvironmentId = strangerEnv,
            Name = "their-cluster", ApiServerUrl = "https://k8s.other.example.com",
        });

        db.CnpgClusters.Add(new CnpgCluster
        {
            Id = Guid.NewGuid(), TenantId = otherTenantId, KubernetesClusterId = strangerCluster,
            Name = name, Namespace = "db", PostgresVersion = "16", StorageSize = "10Gi",
            StorageLinkId = linkId,
        });

        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedAppAsync(string name)
    {
        Guid customerId = Guid.NewGuid();
        Guid appId = Guid.NewGuid();

        db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Shop AB" });
        db.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = name });
        await db.SaveChangesAsync();

        return appId;
    }

    private async Task<Guid> SeedDeploymentAsync(string name)
    {
        Guid appId = await SeedAppAsync("shop");
        Guid deploymentId = Guid.NewGuid();

        db.AppDeployments.Add(new AppDeployment
        {
            Id = deploymentId, AppId = appId, Name = name, Type = DeploymentType.Manual,
            ClusterId = clusterId, EnvironmentId = envId, Namespace = "shop",
        });

        await db.SaveChangesAsync();

        return deploymentId;
    }

    private ClusterComponent SeedComponent(string name, string? configuration)
    {
        ClusterComponent component = new()
        {
            Id = Guid.NewGuid(), ClusterId = clusterId, Name = name, ComponentType = "Helm",
            Status = ComponentStatus.Installed, Namespace = name, Configuration = configuration,
        };

        db.ClusterComponents.Add(component);

        return component;
    }

    private RabbitMQCluster NewRabbit(string name, Guid? storageLinkId) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, KubernetesClusterId = clusterId,
        Name = name, Namespace = "mq", RabbitMQVersion = "3.13", StorageSize = "5Gi",
        StorageLinkId = storageLinkId,
    };

    private KeycloakRealm NewRealm(string name, Guid? storageLinkId)
    {
        KeycloakComponentConfig config = new() { Id = Guid.NewGuid(), TenantId = tenantId };
        db.KeycloakComponentConfigs.Add(config);

        return new KeycloakRealm
        {
            Id = Guid.NewGuid(), KeycloakComponentConfigId = config.Id, TenantId = tenantId,
            RealmName = name, DisplayName = name, StorageLinkId = storageLinkId,
        };
    }

    private BareMetalCluster NewBareMetal(Guid? snapshotStorageLinkId) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, ClusterId = clusterId,
        Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.31.0",
        SnapshotStorageLinkId = snapshotStorageLinkId,
    };

    private TicketAttachment NewAttachment(string fileName, bool stored) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, FileName = fileName, Stored = stored,
        StorageLinkId = stored ? linkId : null, ObjectKey = stored ? $"t/{fileName}" : null,
    };

    /// <summary>
    /// The refusal changed nothing: the link is still there and so are both of its keys.
    /// </summary>
    private async Task NothingWasDeletedAsync()
    {
        (await CountAsync<StorageLink>()).Should().Be(1, "the link must survive the refusal");

        List<VaultSecret> keys = await vault.GetStorageLinkSecretsAsync(tenantId, linkId, default);
        keys.Should().HaveCount(2, "the link's vaulted keys must survive the refusal");
    }

    private async Task<int> CountAsync<T>() where T : class
    {
        using ApplicationDbContext check = dbFactory.CreateDbContext();

        return await check.Set<T>().CountAsync();
    }
}
