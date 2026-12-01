using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Moq;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Tests;

/// <summary>
/// The self-heal watchdog as a catalog component: what it is allowed to do in a cluster,
/// which image it runs, and how it reaches clusters.
///
/// The permissions are the part most worth pinning. The watchdog can patch every Deployment
/// in the cluster, which is exactly as much as it needs and already a great deal; these tests
/// are what a reviewer reads to see that it was given nothing beyond that.
/// </summary>
public class SelfHealCatalogTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private static CatalogEntry Entry => ComponentCatalog.GetByKey("entkube-selfheal")!;

    private readonly InterceptingTestDb testDb = new InterceptingTestDb(TestRootKey);

    public void Dispose()
    {
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>The documents of the manifest, by kind.</summary>
    private static ILookup<string, YamlMappingNode> Documents()
    {
        YamlStream stream = new YamlStream();
        stream.Load(new StringReader(Entry.DefaultValues!));

        return stream.Documents
            .Select(d => d.RootNode)
            .OfType<YamlMappingNode>()
            .ToLookup(d => ((YamlScalarNode)d.Children[new YamlScalarNode("kind")]).Value!);
    }

    private static YamlNode At(YamlNode node, params string[] path)
    {
        foreach (string step in path)
        {
            node = ((YamlMappingNode)node).Children[new YamlScalarNode(step)];
        }

        return node;
    }

    private static List<string> Strings(YamlNode sequence) =>
        ((YamlSequenceNode)sequence).Children.Select(c => ((YamlScalarNode)c).Value!).ToList();

    [Fact]
    public void TheWatchdog_IsACatalogComponentAppliedAsManifests()
    {
        ComponentCatalog.GetByKey("entkube-selfheal").Should().NotBeNull();
        Entry.ComponentType.Should().Be("Manifest");
        Entry.DefaultNamespace.Should().Be("entkube-system");
    }

    [Fact]
    public void ItsPermissions_AreExactlyWhatItNeeds()
    {
        YamlMappingNode role = Documents()["ClusterRole"].Should().ContainSingle().Subject;

        List<(string Group, string Resource, string Verbs)> granted = ((YamlSequenceNode)At(role, "rules")).Children
            .Select(rule => (
                Strings(At(rule, "apiGroups")).Single(),
                Strings(At(rule, "resources")).Single(),
                string.Join(",", Strings(At(rule, "verbs")))))
            .ToList();

        // Deployments: read them, and patch — the restart, and its own marks. Not update,
        // not delete, not create.
        // ScaledObjects: only to learn which Deployments KEDA scales.
        // Events: only to leave a note on the Deployment it restarted.
        granted.Should().BeEquivalentTo(new[]
        {
            ("apps", "deployments", "get,list,patch"),
            ("keda.sh", "scaledobjects", "list"),
            ("", "events", "create"),
        });
    }

    [Fact]
    public void ItReadsNoSecrets_AndNothingElseIsBoundToItsAccount()
    {
        Entry.DefaultValues.Should().NotContain("secrets");
        Entry.DefaultValues.Should().NotContain("cluster-admin");
        Documents()["ClusterRoleBinding"].Should().ContainSingle();
    }

    [Fact]
    public void TheOneThingItReadsInKubeSystem_IsTheControllerManagersLeaderLease()
    {
        // Named, single object, read-only: enough to count failovers and nothing more.
        YamlMappingNode role = Documents()["Role"].Should().ContainSingle().Subject;
        YamlNode rule = ((YamlSequenceNode)At(role, "rules")).Children.Should().ContainSingle().Subject;

        ((YamlScalarNode)At(role, "metadata", "namespace")).Value.Should().Be("kube-system");
        Strings(At(rule, "apiGroups")).Should().Equal("coordination.k8s.io");
        Strings(At(rule, "resources")).Should().Equal("leases");
        Strings(At(rule, "resourceNames")).Should().Equal("kube-controller-manager");
        Strings(At(rule, "verbs")).Should().Equal("get");

        Documents()["RoleBinding"].Should().ContainSingle();
    }

    [Fact]
    public void ItsImage_ComesFromEntKubesRegistryAtAPinnedVersion()
    {
        YamlMappingNode deployment = Documents()["Deployment"].Should().ContainSingle().Subject;
        YamlNode container = ((YamlSequenceNode)At(deployment, "spec", "template", "spec", "containers")).Children.Single();

        string image = ((YamlScalarNode)At(container, "image")).Value!;

        // A pinned tag, never "latest": the cluster must run the version this catalog was tested with.
        image.Should().MatchRegex(@"^entit\.azurecr\.io/entkube-selfheal:\d+\.\d+\.\d+$");
        Entry.ImageRegistryHost.Should().Be("entit.azurecr.io");

        // And the pod names the Secret EntKube creates for that registry.
        Strings(new YamlSequenceNode(
                ((YamlSequenceNode)At(deployment, "spec", "template", "spec", "imagePullSecrets")).Children
                    .Select(s => At(s, "name"))))
            .Should().Equal(ComponentLifecycleService.ManagedPullSecretName);
    }

    [Fact]
    public void ThereIsOnlyEverOneWatchdog_AndItIsBounded()
    {
        YamlMappingNode deployment = Documents()["Deployment"].Single();
        YamlNode container = ((YamlSequenceNode)At(deployment, "spec", "template", "spec", "containers")).Children.Single();

        // Two watchdogs would each keep their own stopwatch and could both restart the same
        // Deployment. Recreate means an upgrade never has two running side by side either.
        ((YamlScalarNode)At(deployment, "spec", "replicas")).Value.Should().Be("1");
        ((YamlScalarNode)At(deployment, "spec", "strategy", "type")).Value.Should().Be("Recreate");

        ((YamlScalarNode)At(container, "resources", "limits", "memory")).Value.Should().NotBeNullOrEmpty();
        ((YamlScalarNode)At(container, "securityContext", "allowPrivilegeEscalation")).Value.Should().Be("false");
    }

    [Fact]
    public void TheWatchdog_DoesNotWatchItself()
    {
        // It is a Deployment like any other. If it were restarted by its own hand it would
        // forget every stopwatch it was keeping.
        YamlMappingNode deployment = Documents()["Deployment"].Single();

        ((YamlScalarNode)At(deployment, "metadata", "labels", "entkube.io/self-heal")).Value.Should().Be("false");
    }

    [Fact]
    public void ItIsPartOfTheProductionBaseline()
    {
        ProductionBaseline.Capabilities.SelectMany(c => c.Steps).Select(s => s.CatalogKey)
            .Should().Contain("entkube-selfheal");
    }

    // ── How it reaches a cluster ────────────────────────────────────────────────────

    private async Task<(Guid TenantId, Guid ComponentId)> SeedAsync(string storedManifest)
    {
        Guid tenantId = Guid.NewGuid();
        Guid clusterId = Guid.NewGuid();
        Guid componentId = Guid.NewGuid();
        Guid envId = Guid.NewGuid();

        using ApplicationDbContext db = testDb.CreateContext();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = "prod-cluster", ApiServerUrl = "https://k8s.example.com",
        });
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = componentId, ClusterId = clusterId, Name = "entkube-selfheal",
            ComponentType = "Manifest", Namespace = "entkube-system", ReleaseName = "entkube-selfheal",
            HelmValues = storedManifest, Status = Data.ComponentStatus.Installed,
        });
        await db.SaveChangesAsync();

        VaultService vault = testDb.CreateVaultService();
        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);

        return (tenantId, componentId);
    }

    [Fact]
    public async Task ApplyingIt_UsesTheCatalogsManifest_NotTheCopyStoredAtInstall()
    {
        // The manifest is EntKube's own and carries the image version. A cluster that kept
        // the copy it was installed with would run its first watchdog for ever, and
        // "apply" after an EntKube upgrade would quietly put the old one back.
        (Guid tenantId, Guid componentId) = await SeedAsync(
            "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: what-an-old-install-stored\n");

        ComponentLifecycleService sut = TestServices.BuildLifecycle(testDb, new Mock<IKubernetesClientFactory>().Object);

        HelmCommand command = await sut.GetInstallCommandAsync(tenantId, componentId);

        command.Operation.Should().Be("kubectl-apply");
        command.ValuesYaml.Should().Be(Entry.DefaultValues);
    }

    [Fact]
    public async Task ApplyingIt_GivesTheClusterTheCredentialToPullItsImage()
    {
        // The kubelet pulls the image, not EntKube. Without this Secret the watchdog is
        // installed, reported as installed, and sits in ImagePullBackOff.
        (Guid tenantId, Guid componentId) = await SeedAsync(Entry.DefaultValues!);

        List<(string Name, string Namespace)> secrets = new List<(string, string)>();
        Mock<IKubernetesClientFactory> k8s = new Mock<IKubernetesClientFactory>();
        k8s.Setup(x => x.ReplaceSecretAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string name, string ns, string _, string _, string? _, CancellationToken _) =>
                secrets.Add((name, ns)))
            .ReturnsAsync("secret/entkube-registry replaced");

        ComponentLifecycleService sut = TestServices.BuildLifecycle(testDb, k8s.Object,
            extraConfiguration: new Dictionary<string, string?>
            {
                ["Helm:Registries:entit_azurecr_io:Username"] = "puller",
                ["Helm:Registries:entit_azurecr_io:Password"] = "s3cret",
            });

        await sut.GetInstallCommandAsync(tenantId, componentId);

        secrets.Should().Equal(("entkube-registry", "entkube-system"));
    }
}
