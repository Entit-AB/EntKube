using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Tests;

/// <summary>
/// Where Mimir keeps its blocks when nobody chose a bucket for it.
///
/// <para>The chart's own answer was a bundled MinIO, and that answer stopped working: on
/// 2026-12-03 quay.io answered "no such manifest" for both images the chart pins, so a Mimir
/// installed without a storage link could never start a pod. The catalog now ships a small
/// SeaweedFS inside Mimir's own release instead, and these tests hold the parts of that which
/// EntKube decides: that MinIO is off, that the store gets a key nobody else has, and that an
/// install from before the change is left exactly as it was.</para>
///
/// <para>What these tests cannot see is whether the store runs. That was checked on a kind
/// cluster, not here.</para>
/// </summary>
public class MimirBundledStorageTests : IDisposable
{
    private static readonly byte[] RootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb = new(RootKey);
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid environmentId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();

    public MimirBundledStorageTests()
    {
        using ApplicationDbContext db = testDb.CreateContext();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "metrics", Slug = $"metrics-{tenantId:N}" });
        db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
            Name = "metrics-cluster", ApiServerUrl = "https://metrics.example",
        });
        db.SaveChanges();
    }

    public void Dispose()
    {
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    private static CatalogEntry Mimir => ComponentCatalog.GetByKey("mimir")!;

    // ── What the catalog hands a new install ────────────────────────────────────────────────

    [Fact]
    public void A_new_mimir_does_not_ask_for_the_charts_minio()
    {
        string defaults = Mimir.DefaultValues!;

        YamlFormMerger.ExtractValue(defaults, "minio.enabled").Should().Be("false");
        YamlFormMerger.ExtractValue(defaults, "objectStore.enabled").Should().Be("true");
        YamlFormMerger.ExtractValue(defaults, "mimir.structuredConfig.common.storage.backend").Should().Be("s3");
    }

    /// <summary>
    /// Mimir refuses to start when its three stores share a bucket without a prefix each, and the
    /// bundled store has one bucket.
    /// </summary>
    [Fact]
    public void The_three_stores_share_the_bundled_bucket_under_a_prefix_each()
    {
        string defaults = Mimir.DefaultValues!;

        YamlFormMerger.ExtractValue(defaults, "mimir.structuredConfig.common.storage.s3.bucket_name").Should().Be("mimir");
        YamlFormMerger.ExtractValue(defaults, "mimir.structuredConfig.blocks_storage.storage_prefix").Should().Be("blocks");
        YamlFormMerger.ExtractValue(defaults, "mimir.structuredConfig.ruler_storage.storage_prefix").Should().Be("ruler");
        YamlFormMerger.ExtractValue(defaults, "mimir.structuredConfig.alertmanager_storage.storage_prefix").Should().Be("alertmanager");
    }

    /// <summary>
    /// Mimir's whole configuration, the bucket's secret key included, is rendered into one object.
    /// The chart makes that a ConfigMap unless told otherwise.
    /// </summary>
    [Fact]
    public void The_configuration_that_holds_the_bucket_key_is_stored_as_a_secret()
    {
        YamlFormMerger.ExtractValue(Mimir.DefaultValues!, "configStorageType").Should().Be("Secret");
    }

    [Fact]
    public void The_form_no_longer_promises_a_bundled_minio()
    {
        ComponentFormField storageLink = Mimir.FormFields.Single(f => f.Key == "storage-link");

        storageLink.HelpText.Should().NotContain("MinIO");
        storageLink.HelpText.Should().Contain("SeaweedFS");
    }

    /// <summary>
    /// Each object of the bundled store is a template of its own, and each one renders nothing
    /// unless the store is switched on and the chart's MinIO is off. The second half matters for
    /// an install from before the change: its values still say <c>minio.enabled: true</c>, and it
    /// must not grow a second, unused store if these objects ever reach it.
    /// </summary>
    [Fact]
    public void Every_object_of_the_bundled_store_is_guarded_by_the_same_two_switches()
    {
        List<string> objects = ExtraObjects(Mimir.DefaultValues!);

        objects.Select(Kind).Should().BeEquivalentTo(["Secret", "Service", "NetworkPolicy", "StatefulSet"]);

        foreach (string template in objects)
        {
            template.TrimStart().Should().StartWith("{{- if and ((.Values.objectStore).enabled) (not .Values.minio.enabled) }}");
            template.TrimEnd().Should().EndWith("{{- end }}");
        }
    }

    /// <summary>
    /// SeaweedFS started with an empty key accepts everybody. So the store's key is taken with
    /// <c>required</c>: a release rendered without one fails instead of starting an open store.
    /// </summary>
    [Fact]
    public void The_bundled_store_cannot_be_rendered_without_a_key()
    {
        string secret = ExtraObjects(Mimir.DefaultValues!).Single(o => Kind(o) == "Secret");

        secret.Should().MatchRegex(@"access-key: \{\{ required ""[^""]+"" \(+\.Values\.mimir\)\.structuredConfig\)\.common\)\.storage\)\.s3\)\.access_key_id\)");
        secret.Should().MatchRegex(@"secret-key: \{\{ required ""[^""]+"" \(+\.Values\.mimir\)\.structuredConfig\)\.common\)\.storage\)\.s3\)\.secret_access_key\)");
    }

    /// <summary>
    /// Only the S3 port asks for a key. Seen on the image itself: its gRPC port (18333) offers
    /// <c>PutIdentity</c> to anyone, and it listens wherever the S3 port does. So the master, the
    /// volume server and the filer stay on loopback, and a NetworkPolicy admits the S3 port alone.
    /// </summary>
    [Fact]
    public void Only_the_s3_port_of_the_bundled_store_is_reachable()
    {
        List<string> objects = ExtraObjects(Mimir.DefaultValues!);
        string workload = objects.Single(o => Kind(o) == "StatefulSet");
        string policy = objects.Single(o => Kind(o) == "NetworkPolicy");

        workload.Should().Contain("- -ip.bind=127.0.0.1");
        workload.Should().Contain("- -s3.ip.bind=0.0.0.0");
        workload.Should().Contain("- -s3.port.iceberg=0");
        workload.Should().Contain("- -s3.port.lance=0");

        policy.Should().Contain("policyTypes: [\"Ingress\"]");
        policy.Should().MatchRegex(@"ports:\s+- protocol: TCP\s+port: 8333\s");
        policy.Split("port:").Should().HaveCount(2, "one admitted port, and it is the S3 one");
    }

    /// <summary>
    /// Mimir checks that its bucket exists before it writes anything and stops if it does not,
    /// so SeaweedFS's habit of creating a bucket on the first write never gets its chance. Seen
    /// on a kind cluster: every Mimir pod that touches storage restarted with "The specified
    /// bucket does not exist" until something created it. A second container in the store's pod
    /// does, and the pod is not ready before the bucket is there.
    /// </summary>
    [Fact]
    public void The_stores_pod_creates_the_bucket_mimir_is_configured_for()
    {
        string workload = ExtraObjects(Mimir.DefaultValues!).Single(o => Kind(o) == "StatefulSet");

        workload.Should().Contain("bucket={{ .Values.mimir.structuredConfig.common.storage.s3.bucket_name | quote }}");
        workload.Should().Contain("s3.bucket.create -name $bucket");
        workload.Should().Contain("command: [\"test\", \"-f\", \"/tmp/bucket-ready\"]");
    }

    /// <summary>
    /// Every save of the form sends the values through the YAML merger, which re-writes the whole
    /// document. A template that came back changed would be a store that renders differently
    /// after the first edit than it did at install.
    /// </summary>
    [Fact]
    public void The_templates_come_back_unchanged_from_a_form_save()
    {
        string saved = YamlFormMerger.MergeFormValues(
            Mimir.DefaultValues!, new Dictionary<string, string> { ["image.tag"] = "3.1.3" });

        ExtraObjects(saved).Should().Equal(ExtraObjects(Mimir.DefaultValues!));
    }

    // ── What EntKube adds when the component is saved ───────────────────────────────────────

    [Fact]
    public async Task A_new_mimir_gets_a_key_for_its_store_that_did_not_exist_before()
    {
        Guid componentId = SeedMimir(Mimir.DefaultValues!, releaseName: "mimir");
        VaultService vault = testDb.CreateVaultService();

        await Build(vault).UseBundledStorageAsync(tenantId, componentId);

        string? accessKey = await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-access-key");
        string? secretKey = await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-secret-key");

        accessKey.Should().MatchRegex("^EK[A-Z2-7]{18}$");
        secretKey.Should().MatchRegex("^EK[A-Z2-7]{38}$");
        secretKey.Should().NotContain(accessKey![2..]);
    }

    /// <summary>
    /// The store keeps the key it was first started with on its volume's behalf: a second key
    /// would lock Mimir out of blocks it has already written.
    /// </summary>
    [Fact]
    public async Task Saving_again_keeps_the_key_the_store_already_has()
    {
        Guid componentId = SeedMimir(Mimir.DefaultValues!, releaseName: "mimir");
        VaultService vault = testDb.CreateVaultService();
        MimirService sut = Build(vault);

        await sut.UseBundledStorageAsync(tenantId, componentId);
        string? first = await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-secret-key");

        await sut.UseBundledStorageAsync(tenantId, componentId);
        string? second = await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-secret-key");

        second.Should().Be(first);
    }

    /// <summary>
    /// The store's Service is named after the release, and Mimir's configuration is not a
    /// template, so the address in it has to be written for the release this component really has.
    /// </summary>
    [Fact]
    public async Task A_release_under_another_name_is_pointed_at_its_own_store()
    {
        Guid componentId = SeedMimir(Mimir.DefaultValues!, releaseName: "metrics-long-term");

        await Build(testDb.CreateVaultService()).UseBundledStorageAsync(tenantId, componentId);

        YamlFormMerger.ExtractValue(StoredValues(componentId), "mimir.structuredConfig.common.storage.s3.endpoint")
            .Should().Be("metrics-long-term-objectstore:8333");
    }

    /// <summary>
    /// A Mimir installed before the change still has <c>minio.enabled: true</c> and no object
    /// store of ours. Its MinIO runs from the image already on the node; taking its storage away
    /// on the next form save would lose every block it holds.
    /// </summary>
    [Fact]
    public async Task A_mimir_from_before_the_change_is_left_on_its_minio()
    {
        const string before = "image:\n  tag: \"3.1.2\"\nkafka:\n  enabled: false\nminio:\n  enabled: true\n";
        Guid componentId = SeedMimir(before, releaseName: "mimir");
        VaultService vault = testDb.CreateVaultService();

        await Build(vault).UseBundledStorageAsync(tenantId, componentId);

        StoredValues(componentId).Should().Be(before);
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-access-key")).Should().BeNull();
    }

    /// <summary>
    /// The same old install, one apply later. Every apply adds the catalog's top-level keys that
    /// a component's values do not mention (<c>FillMissingCatalogDefaults</c>), so it now carries
    /// <c>objectStore.enabled: true</c> beside its <c>minio.enabled: true</c>. The chart's
    /// templates render no store for that pair, so it is still on MinIO, and pointing its
    /// configuration at a store that does not exist would cut it off from its blocks.
    /// </summary>
    [Fact]
    public async Task A_mimir_still_on_minio_is_left_alone_even_once_it_carries_the_new_switch()
    {
        string before = ComponentLifecycleService.FillMissingCatalogDefaults(
            "image:\n  tag: \"3.1.2\"\nkafka:\n  enabled: false\nminio:\n  enabled: true\nmimir:\n  structuredConfig:\n    ingest_storage:\n      enabled: true\n",
            Mimir.DefaultValues)!;
        Guid componentId = SeedMimir(before, releaseName: "mimir");
        VaultService vault = testDb.CreateVaultService();

        YamlFormMerger.ExtractValue(before, "objectStore.enabled").Should().Be("true", "the apply is what adds it");
        YamlFormMerger.ExtractValue(before, "minio.enabled").Should().Be("true");

        await Build(vault).UseBundledStorageAsync(tenantId, componentId);

        StoredValues(componentId).Should().Be(before);
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-access-key")).Should().BeNull();
    }

    /// <summary>
    /// Choosing a bucket of one's own takes Mimir off the bundled store, and the store goes with
    /// it: left running it would be a second copy of nothing, holding a volume.
    /// </summary>
    [Fact]
    public async Task Choosing_a_storage_link_switches_the_bundled_store_off()
    {
        Guid componentId = SeedMimir(Mimir.DefaultValues!, releaseName: "mimir");
        Guid linkId = Guid.NewGuid();
        VaultService vault = testDb.CreateVaultService();

        await using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.StorageLinks.Add(new StorageLink
            {
                Id = linkId, TenantId = tenantId, EnvironmentId = environmentId, Name = "metrics-bucket",
                Provider = StorageProvider.AwsS3, Endpoint = "https://s3.example.com", BucketName = "long-term", Region = "eu-north-1",
            });
            await db.SaveChangesAsync();
        }

        await vault.InitializeVaultAsync(tenantId);
        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "ACCESS_KEY", "outside-access");
        await vault.SetStorageLinkSecretAsync(tenantId, linkId, "SECRET_KEY", "outside-secret");

        await Build(vault).WriteStorageHelmValuesAsync(tenantId, componentId, linkId);

        string values = StoredValues(componentId);
        YamlFormMerger.ExtractValue(values, "objectStore.enabled").Should().Be("false");
        YamlFormMerger.ExtractValue(values, "minio.enabled").Should().Be("false");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.common.storage.s3.bucket_name").Should().Be("long-term");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.common.storage.s3.endpoint").Should().Be("s3.example.com");
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-access-key")).Should().Be("outside-access");
    }

    // ── Moving a Mimir off the chart's MinIO ────────────────────────────────────────────────

    /// <summary>What the catalog gave a Mimir registered before the bundled store existed.</summary>
    private const string RegisteredBefore =
        "image:\n  tag: \"3.0.0\"\nkafka:\n  enabled: false\nminio:\n  enabled: true\nmimir:\n  structuredConfig:\n" +
        "    ingest_storage:\n      enabled: true\n      kafka:\n        address: events-kafka-bootstrap.kafka.svc.cluster.local:9092\n" +
        "        topic: mimir-ingest\n";

    /// <summary>
    /// The chart turns its MinIO on unless told otherwise, so values that never mention it are a
    /// Mimir on MinIO just as much as values that say <c>enabled: true</c>. That is what an
    /// imported release looks like.
    /// </summary>
    [Theory]
    [InlineData("minio:\n  enabled: true\n", true)]
    [InlineData("image:\n  tag: \"3.1.2\"\n", true)]
    [InlineData("", true)]
    [InlineData("minio:\n  enabled: false\n", false)]
    public void A_mimir_is_on_the_charts_minio_unless_its_values_turn_it_off(string values, bool onMinio)
    {
        MimirService.RunsOnChartMinio(values).Should().Be(onMinio);
    }

    [Fact]
    public void A_new_mimir_is_not_on_the_charts_minio()
    {
        MimirService.RunsOnChartMinio(Mimir.DefaultValues).Should().BeFalse();
    }

    /// <summary>
    /// The apply adds the catalog's top-level keys that a component's values lack, and the
    /// catalog now says <c>minio.enabled: false</c>. For an imported Mimir whose values never
    /// mentioned MinIO that would switch its storage off behind its back: Helm deletes MinIO's
    /// volume the moment the switch goes false. So before the fill-in, the chart's own default is
    /// written down where it was only implied.
    /// </summary>
    [Fact]
    public void An_apply_cannot_switch_minio_off_for_a_mimir_that_never_mentioned_it()
    {
        const string imported = "image:\n  tag: \"3.1.2\"\nmimir:\n  structuredConfig:\n    limits:\n      max_global_series_per_user: 0\n";

        string pinned = MimirService.PinChartMinio(imported)!;
        string applied = ComponentLifecycleService.FillMissingCatalogDefaults(pinned, Mimir.DefaultValues)!;

        YamlFormMerger.ExtractValue(applied, "minio.enabled").Should().Be("true");
        MimirService.RunsOnChartMinio(applied).Should().BeTrue();
    }

    [Theory]
    [InlineData("minio:\n  enabled: false\nimage:\n  tag: \"3.1.2\"\n")]
    [InlineData("minio:\n  enabled: true\n")]
    [InlineData("")]
    [InlineData(null)]
    public void Values_that_already_say_where_minio_stands_are_not_touched_by_the_pin(string? values)
    {
        MimirService.PinChartMinio(values).Should().Be(values);
    }

    [Fact]
    public async Task Moving_points_mimir_at_a_store_of_its_own_and_turns_the_charts_minio_off()
    {
        Guid componentId = SeedMimir(RegisteredBefore, releaseName: "metrics");
        VaultService vault = testDb.CreateVaultService();

        string? refusal = await Build(vault).MoveOffChartMinioAsync(tenantId, componentId);

        refusal.Should().BeNull();

        string values = StoredValues(componentId);
        YamlFormMerger.ExtractValue(values, "minio.enabled").Should().Be("false");
        YamlFormMerger.ExtractValue(values, "objectStore.enabled").Should().Be("true");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.common.storage.backend").Should().Be("s3");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.common.storage.s3.endpoint").Should().Be("metrics-objectstore:8333");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.common.storage.s3.bucket_name").Should().Be("mimir");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.common.storage.s3.insecure").Should().Be("true");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.blocks_storage.storage_prefix").Should().Be("blocks");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.ruler_storage.storage_prefix").Should().Be("ruler");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.alertmanager_storage.storage_prefix").Should().Be("alertmanager");

        // The store itself: the same templates a new install gets, and a key to start it with.
        ExtraObjects(values).Should().Equal(ExtraObjects(Mimir.DefaultValues!));
        YamlFormMerger.ExtractValue(values, "objectStore.image").Should().Be("chrislusf/seaweedfs:4.54");
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-access-key")).Should().StartWith("EK");
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-secret-key")).Should().StartWith("EK");
    }

    /// <summary>The move changes where the blocks go and nothing else the operator chose.</summary>
    [Fact]
    public async Task Moving_keeps_everything_else_the_operator_had_set()
    {
        Guid componentId = SeedMimir(RegisteredBefore, releaseName: "mimir");

        await Build(testDb.CreateVaultService()).MoveOffChartMinioAsync(tenantId, componentId);

        string values = StoredValues(componentId);
        YamlFormMerger.ExtractValue(values, "image.tag").Should().Be("3.0.0");
        YamlFormMerger.ExtractValue(values, "kafka.enabled").Should().Be("false");
        YamlFormMerger.ExtractValue(values, "mimir.structuredConfig.ingest_storage.kafka.address")
            .Should().Be("events-kafka-bootstrap.kafka.svc.cluster.local:9092");
    }

    /// <summary>
    /// After the move the component is an ordinary Mimir on the bundled store: the next form save
    /// finds it so, and keeps the key the move made.
    /// </summary>
    [Fact]
    public async Task A_moved_mimir_is_from_then_on_treated_as_one_on_the_bundled_store()
    {
        Guid componentId = SeedMimir(RegisteredBefore, releaseName: "mimir");
        VaultService vault = testDb.CreateVaultService();
        MimirService sut = Build(vault);

        await sut.MoveOffChartMinioAsync(tenantId, componentId);
        string? key = await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-secret-key");
        string moved = StoredValues(componentId);

        await sut.UseBundledStorageAsync(tenantId, componentId);

        MimirService.RunsOnChartMinio(moved).Should().BeFalse();
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-secret-key")).Should().Be(key);
        (await sut.MoveOffChartMinioAsync(tenantId, componentId)).Should().Contain("not on the chart's MinIO");
    }

    /// <summary>
    /// A Mimir on a bucket of its own, or already on the bundled store, has nothing to move, and
    /// "moving" it would take it off the storage it is using.
    /// </summary>
    [Fact]
    public async Task A_mimir_that_is_not_on_minio_is_refused_and_left_as_it_is()
    {
        const string linked = "minio:\n  enabled: false\nobjectStore:\n  enabled: false\nmimir:\n  structuredConfig:\n    common:\n      storage:\n        backend: s3\n        s3:\n          endpoint: s3.example.com\n          bucket_name: long-term\n";
        Guid componentId = SeedMimir(linked, releaseName: "mimir");
        VaultService vault = testDb.CreateVaultService();

        string? refusal = await Build(vault).MoveOffChartMinioAsync(tenantId, componentId);

        refusal.Should().Contain("not on the chart's MinIO");
        StoredValues(componentId).Should().Be(linked);
        (await vault.GetComponentSecretValueAsync(tenantId, componentId, "mimir-s3-access-key")).Should().BeNull();
    }

    /// <summary>
    /// A release imported with no values of its own is one EntKube knows nothing about: which
    /// Kafka it uses, which image. Writing a storage section into that blank would make the next
    /// apply pour every other catalog default in after it.
    /// </summary>
    [Fact]
    public async Task A_mimir_with_no_values_of_its_own_is_refused()
    {
        Guid componentId = SeedMimir("", releaseName: "mimir");

        string? refusal = await Build(testDb.CreateVaultService()).MoveOffChartMinioAsync(tenantId, componentId);

        refusal.Should().Contain("no values");
        StoredValues(componentId).Should().BeEmpty();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────

    private Guid SeedMimir(string helmValues, string releaseName)
    {
        Guid componentId = Guid.NewGuid();
        using ApplicationDbContext db = testDb.CreateContext();

        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = componentId, ClusterId = clusterId, Name = "mimir", ComponentType = "HelmChart",
            HelmChartName = "mimir-distributed", Namespace = "monitoring", ReleaseName = releaseName,
            HelmValues = helmValues, Status = ComponentStatus.NotInstalled,
        });
        db.SaveChanges();

        return componentId;
    }

    private string StoredValues(Guid componentId)
    {
        using ApplicationDbContext db = testDb.CreateContext();

        return db.ClusterComponents.Single(c => c.Id == componentId).HelmValues!;
    }

    private MimirService Build(VaultService vault)
    {
        Mock<IKubernetesClientFactory> k8s = new();
        Mock<IHttpClientFactory> innerHttp = new();
        innerHttp.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());

        AgentRegistry agents = new(testDb.Factory, NullLogger<AgentRegistry>.Instance);
        OpenStackHttpFactory httpFactory = new(innerHttp.Object, agents);
        ClusterEgressTunnel tunnel = new(NullLogger<ClusterEgressTunnel>.Instance);
        OpenStackKeystoneClient keystone = new(httpFactory, vault, tunnel, testDb.Factory);
        EntKube.Web.Services.Clusters.ClusterClientFactory clusters = new(testDb.Factory, k8s.Object);

        StorageService storageService = new(
            testDb.Factory, vault, new OpenStackS3Service(vault, httpFactory, keystone),
            keystone, new ClusterEgressRelay(NullLogger<ClusterEgressRelay>.Instance), tunnel,
            agents, k8s.Object, clusters,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory),
            new StorageLinkClientFactory(vault, testDb.Factory, httpFactory, keystone));

        return new MimirService(
            new EntKube.Web.Modules.Api.DataServicesApi(testDb.Factory), vault, storageService,
            new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory));
    }

    /// <summary>The templates under <c>extraObjects</c>, each as the text the chart will render.</summary>
    private static List<string> ExtraObjects(string valuesYaml)
    {
        YamlStream stream = new();
        stream.Load(new StringReader(valuesYaml));

        YamlMappingNode root = (YamlMappingNode)stream.Documents[0].RootNode;
        YamlSequenceNode objects = (YamlSequenceNode)root.Children[new YamlScalarNode("extraObjects")];

        return objects.Children.Select(node => ((YamlScalarNode)node).Value!).ToList();
    }

    private static string Kind(string template)
    {
        string line = template.Split('\n').First(l => l.StartsWith("kind: ", StringComparison.Ordinal));

        return line["kind: ".Length..].Trim();
    }
}
