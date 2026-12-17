using System.Net;
using System.Net.Http;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using EntKube.Web.Services.Upgrades;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Istio moved house, and EntKube has to follow it — for new clusters and for the ones it already runs.
///
/// <para><b>What happened.</b> On 2026-12-16 at 15:00 UTC Istio permanently shut the Google-hosted places
/// it used to publish from: the chart repository at istio-release.storage.googleapis.com, and the images at
/// registry.istio.io/release and gcr.io/istio-release. All three now answer 403. Charts moved to
/// blob.istio.io; images are on Docker Hub only (docker.io/istio).</para>
///
/// <para><b>What it cost.</b> Production went down the next time its pods were rescheduled onto fresh
/// nodes: istiod and both ingress gateways sat in ImagePullBackOff for nine hours, because nothing told
/// istiod where its images live now and the chart's own default was the retired registry. The gateways
/// take their proxy image from istiod's injection, so one setting on istiod decides all of them.</para>
///
/// <para><b>Why the catalog alone is not enough.</b> A component remembers the chart repository it was
/// registered with. Every cluster installed before today still says the old bucket, so the next upgrade,
/// re-apply or reconcile from EntKube would fail to fetch the chart — or, had it found one, reinstall
/// istiod without a hub and undo the hand fix. So the move is also made at the one place every helm run
/// of a component passes through, and these tests pin both halves.</para>
/// </summary>
public class IstioReleaseLocationsTests : IDisposable
{
    private const string RetiredCharts = "https://istio-release.storage.googleapis.com/charts";
    private const string CurrentCharts = "https://blob.istio.io/istio-release/charts";

    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly ApplicationDbContext db;
    private readonly VaultService vault;
    private readonly Mock<IKubernetesClientFactory> k8s = new();
    private readonly ComponentLifecycleService sut;

    // What the cluster was asked to do, and the values file as it stood while helm ran (the file is
    // deleted the moment helm returns, so it is read inside the call).
    private readonly List<(HelmInvocation Invocation, string? Values)> helm = [];

    private Guid tenantId, clusterId, componentId;

    public IstioReleaseLocationsTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        db = testDb.CreateContext();
        vault = testDb.CreateVaultService();

        k8s.Setup(x => x.RunHelmAsync(It.IsAny<HelmInvocation>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((HelmInvocation i, string _, CancellationToken _) => helm.Add((i, ReadValuesFile(i))))
            .ReturnsAsync(new HelmExecutionResult { Success = true, Output = "release deployed" });

        sut = TestServices.BuildLifecycle(testDb, k8s.Object);
    }

    public void Dispose()
    {
        db.Dispose();
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string? ReadValuesFile(HelmInvocation invocation)
    {
        int flag = invocation.Arguments.ToList().IndexOf("--values");

        return flag >= 0 ? File.ReadAllText(invocation.Arguments[flag + 1]) : null;
    }

    private async Task SeedIstioControlPlaneAsync(string? storedValues = null)
    {
        tenantId = Guid.NewGuid();
        clusterId = Guid.NewGuid();
        componentId = Guid.NewGuid();
        Guid envId = Guid.NewGuid();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
        db.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
            Name = "prod-cluster", ApiServerUrl = "https://k8s.example.com",
        });

        // Exactly what production's row says: registered before the move, so it remembers the old bucket.
        db.ClusterComponents.Add(new ClusterComponent
        {
            Id = componentId, ClusterId = clusterId, Name = "istio-base",
            ComponentType = "HelmChart", Namespace = "istio-system", Status = Data.ComponentStatus.Installed,
            HelmRepoUrl = RetiredCharts, HelmChartName = "base", ReleaseName = "istio-base",
            HelmValues = storedValues,
        });
        await db.SaveChangesAsync();

        await vault.InitializeVaultAsync(tenantId);
        await testDb.SeedKubeconfigAsync(vault, tenantId, clusterId, TestKubeconfig.Valid);
    }

    private static HelmCommand Istiod(string? values, string operation = "upgrade --install") => new()
    {
        Operation = operation,
        ReleaseName = "istiod",
        ChartReference = $"{RetiredCharts}/istiod",
        Namespace = "istio-system",
        RepoUrl = RetiredCharts,
        HasValues = values is not null,
        ValuesYaml = values,
    };

    // ═══════════════════════════ The catalog: new installs ═══════════════════════════

    [Theory]
    [InlineData("istio")]
    [InlineData("istio-internal")]
    [InlineData("istio-base")]
    public void Every_Istio_chart_in_the_catalog_comes_from_where_Istio_publishes_now(string key)
    {
        ComponentCatalog.GetByKey(key)!.HelmRepoUrl.Should().Be(CurrentCharts);
    }

    [Fact]
    public void A_new_istiod_pulls_its_images_from_Docker_Hub()
    {
        // istiod's own image, and — through injection — the proxy image of every gateway and sidecar.
        ComponentFormField istiod = ComponentCatalog.GetByKey("istio-base")!.FormFields
            .Single(f => f.YamlPath == "subchart:istiod");

        YamlFormMerger.ExtractValue(istiod.SubchartDefaultValues!, "global.hub").Should().Be("docker.io/istio");
    }

    [Fact]
    public void Nothing_in_the_catalog_names_a_location_Istio_has_retired()
    {
        // Not only the three Istio entries: a chart, an image or a values block anywhere that still says one
        // of these hosts installs something that cannot be fetched any more.
        string[] retiredHosts = ["istio-release.storage.googleapis.com", "registry.istio.io", "gcr.io/istio-release"];

        foreach (CatalogEntry entry in ComponentCatalog.Entries)
        {
            IEnumerable<string?> texts = new[] { entry.HelmRepoUrl, entry.DefaultValues }
                .Concat(entry.FormFields.Select(f => f.SubchartDefaultValues));

            foreach (string text in texts.OfType<string>())
            {
                foreach (string host in retiredHosts)
                {
                    text.Should().NotContain(host, $"catalog entry '{entry.Key}' would install from a retired location");
                }
            }
        }
    }

    // ═══════════════════════════ The chart repository ═══════════════════════════

    [Theory]
    [InlineData(RetiredCharts)]
    [InlineData(RetiredCharts + "/")]
    [InlineData("https://ISTIO-RELEASE.storage.googleapis.com/charts")]
    [InlineData("http://istio-release.storage.googleapis.com/charts")]
    public void The_retired_chart_bucket_gives_way_to_its_replacement(string stored)
    {
        IstioReleaseLocations.ChartRepository(stored).Should().Be(CurrentCharts);
    }

    [Theory]
    [InlineData(CurrentCharts)]
    [InlineData("https://charts.jetstack.io")]
    [InlineData("oci://harbor.example.com/mirror/istio")]
    [InlineData(null)]
    public void Any_other_chart_repository_is_left_as_it_is(string? stored)
    {
        IstioReleaseLocations.ChartRepository(stored).Should().Be(stored);
    }

    [Fact]
    public void A_helm_run_from_the_retired_bucket_is_sent_to_the_replacement()
    {
        HelmCommand command = Istiod(values: null);

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        command.RepoUrl.Should().Be(CurrentCharts);
        command.ChartReference.Should().Be($"{CurrentCharts}/istiod");
    }

    // ═══════════════════════════ istiod's image hub ═══════════════════════════

    [Fact]
    public void An_istiod_that_names_no_hub_is_given_Docker_Hub()
    {
        // The chart's own default is the retired registry, so "no hub" means "a hub that answers 403".
        HelmCommand command = Istiod("""
            pilot:
              autoscaleMin: 2
            """);

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        YamlFormMerger.ExtractValue(command.ValuesYaml!, "global.hub").Should().Be("docker.io/istio");
        YamlFormMerger.ExtractValue(command.ValuesYaml!, "pilot.autoscaleMin").Should().Be("2");
    }

    [Fact]
    public void An_istiod_with_no_values_at_all_is_given_Docker_Hub()
    {
        HelmCommand command = Istiod(values: null);

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        command.HasValues.Should().BeTrue("otherwise the values never reach helm");
        YamlFormMerger.ExtractValue(command.ValuesYaml!, "global.hub").Should().Be("docker.io/istio");
    }

    [Theory]
    [InlineData("registry.istio.io/release")]
    [InlineData("gcr.io/istio-release")]
    [InlineData("gcr.io/istio-release/")]
    public void An_istiod_pointed_at_a_retired_registry_is_moved_to_Docker_Hub(string retiredHub)
    {
        HelmCommand command = Istiod($"""
            global:
              hub: {retiredHub}
              logAsJson: true
            """);

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        YamlFormMerger.ExtractValue(command.ValuesYaml!, "global.hub").Should().Be("docker.io/istio");
        YamlFormMerger.ExtractValue(command.ValuesYaml!, "global.logAsJson").Should().Be("true");
    }

    [Theory]
    [InlineData("entit.azurecr.io/istio")]
    [InlineData("harbor.example.com/cache/docker.io/istio")]
    public void A_hub_an_operator_chose_is_never_overridden(string operatorsHub)
    {
        // A private mirror is a deliberate choice — often the only registry an air-gapped cluster can reach.
        // Production's istiod has pulled from Entit's own registry since the day after the move, mirrored
        // from Docker Hub with identical digests; Docker Hub is only the answer for an istiod with no hub
        // or a retired one.
        string mirrored = $"""
            global:
              hub: {operatorsHub}
            """;
        HelmCommand command = Istiod(mirrored);

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        command.ValuesYaml.Should().Be(mirrored);
    }

    [Fact]
    public void Values_that_cannot_be_read_are_handed_on_untouched()
    {
        // Rewriting what cannot be parsed would replace the whole document with one line; helm is the
        // right place to refuse it, with its own error.
        const string broken = "pilot: [unclosed";
        HelmCommand command = Istiod(broken);

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        command.ValuesYaml.Should().Be(broken);
    }

    [Fact]
    public void Quoted_settings_stay_quoted_when_the_hub_is_added()
    {
        // istiod's environment variables must reach the chart as strings; a bare true would not.
        HelmCommand command = Istiod("""
            pilot:
              env:
                PILOT_ENABLE_GATEWAY_API: "true"
            """);

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        command.ValuesYaml.Should().Contain("PILOT_ENABLE_GATEWAY_API: \"true\"");
    }

    [Fact]
    public void Only_istiod_is_given_a_hub()
    {
        // The gateways take their image from istiod's injection (image: auto); the base chart has none.
        HelmCommand gateway = new()
        {
            Operation = "upgrade --install",
            ReleaseName = "istio-ingress-external",
            ChartReference = $"{RetiredCharts}/gateway",
            Namespace = "istio-system",
            RepoUrl = RetiredCharts,
            HasValues = true,
            ValuesYaml = "service:\n  type: LoadBalancer",
        };

        IstioReleaseLocations.MoveOffRetiredLocations(gateway);

        gateway.ValuesYaml.Should().Be("service:\n  type: LoadBalancer");
        gateway.ChartReference.Should().Be($"{CurrentCharts}/gateway", "its chart still moves");
    }

    [Fact]
    public void Removing_istiod_is_not_handed_values()
    {
        // helm uninstall takes no --values; adding a hub there would add a flag the verb refuses.
        HelmCommand command = Istiod(values: null, operation: "uninstall");
        command.ChartReference = null;
        command.RepoUrl = null;

        IstioReleaseLocations.MoveOffRetiredLocations(command);

        command.HasValues.Should().BeFalse();
        command.ValuesYaml.Should().BeNull();
    }

    // ═══════════════════════════ Clusters already installed ═══════════════════════════

    [Fact]
    public async Task Re_applying_an_installed_istiod_fetches_from_the_new_home_and_pulls_from_Docker_Hub()
    {
        // The path every install, upgrade, re-apply and subchart of a component takes to the cluster. The
        // chart reference carries the retired bucket as the stored row does; the values carry no hub. (No
        // repo URL on this command only so the test does not run `helm repo add` on the machine it runs on —
        // the chart reference alone then reaches the cluster as it is, where the test can read it.)
        await SeedIstioControlPlaneAsync();

        HelmCommand command = Istiod("pilot:\n  autoscaleMin: 2");
        command.RepoUrl = null;

        HelmExecutionResult result = await sut.ExecuteHelmAsync(tenantId, componentId, command);

        result.Success.Should().BeTrue(result.Output);
        (HelmInvocation invocation, string? values) = helm.Should().ContainSingle().Subject;

        invocation.Arguments.Should().Contain($"{CurrentCharts}/istiod")
            .And.NotContain($"{RetiredCharts}/istiod");
        YamlFormMerger.ExtractValue(values!, "global.hub").Should().Be("docker.io/istio");
    }

    [Fact]
    public async Task The_upgrade_report_looks_for_new_Istio_versions_where_Istio_publishes_now()
    {
        // Otherwise every cluster installed before the move would show Istio as "repository unreachable"
        // for ever, and no upgrade would ever be offered.
        using SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();
        TestDbContextFactory factory = new(connection);

        using (ApplicationDbContext seed = factory.CreateDbContext())
        {
            seed.Database.EnsureCreated();
            tenantId = Guid.NewGuid();
            Guid envId = Guid.NewGuid();
            clusterId = Guid.NewGuid();
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "TestCo", Slug = $"testco-{tenantId:N}" });
            seed.Set<Data.Environment>().Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "production" });
            seed.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = envId,
                Name = "prod-cluster", ApiServerUrl = "https://k8s.example.com",
            });
            seed.ClusterComponents.Add(new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = clusterId, Name = "istio-base",
                ComponentType = "HelmChart", Namespace = "istio-system", Status = Data.ComponentStatus.Installed,
                HelmRepoUrl = RetiredCharts, HelmChartName = "base", HelmChartVersion = "1.30.3",
            });
            seed.SaveChanges();
        }

        List<Uri?> asked = [];
        Mock<IHttpClientFactory> http = new();
        http.Setup(h => h.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new RecordingIndex(asked)));

        ComponentUpgradeService upgrades = new(
            factory,
            new HelmRepoIndexClient(http.Object, NullLogger<HelmRepoIndexClient>.Instance),
            NullLogger<ComponentUpgradeService>.Instance);

        UpgradeReport report = await upgrades.GetTenantReportAsync(tenantId, DateTime.UtcNow);

        asked.Should().ContainSingle().Which!.Host.Should().Be("blob.istio.io");
        report.Components.Single().RepoUrl.Should().Be(CurrentCharts);
    }

    // ═══════════════════════════ The registry, chosen per cluster ═══════════════════════════
    //
    // Production pulls Istio's images from Entit's own mirror (entit.azurecr.io/istio). Docker Hub is the
    // default, but a cluster's operator can choose another registry, and that choice is stored with the
    // cluster's istio-base component — beside its "# subchart:istiod=true" marker — and reaches istiod on
    // every install, upgrade and re-apply. Without it, the next apply would put Docker Hub back.

    private const string IstioBaseWithMirror = """
        # subchart:istiod=true
        # subchart:istiod:global:hub=entit.azurecr.io/istio
        """;

    private static ClusterComponent IstioBaseRow(string? storedValues) => new()
    {
        Id = Guid.NewGuid(), ClusterId = Guid.NewGuid(), Name = "istio-base",
        ComponentType = "HelmChart", Namespace = "istio-system", Status = Data.ComponentStatus.Installed,
        HelmRepoUrl = RetiredCharts, HelmChartName = "base", ReleaseName = "istio-base",
        HelmValues = storedValues,
    };

    private static CatalogEntry IstioBase => ComponentCatalog.GetByKey("istio-base")!;

    [Fact]
    public void The_control_plane_asks_which_registry_Istio_images_come_from()
    {
        ComponentFormField registry = IstioBase.FormFields.Single(f => f.Key == "istio-image-registry");

        registry.Label.Should().Be("Istio image registry");
        registry.Type.Should().Be(FormFieldType.Text);
        registry.DefaultValue.Should().Be("docker.io/istio");

        // istiod's global.hub, not the base chart's: the base chart pulls no image at all. Written with colons
        // throughout, because a pseudo-path never carries a dot (ComponentFormReadBackTests).
        registry.YamlPath.Should().Be("subchart:istiod:global:hub");
        registry.SubchartValuePath.Should().Be("global.hub");
        registry.HelpText.Should().Contain("Docker Hub by default");
    }

    [Fact]
    public void The_registry_chosen_for_a_cluster_reaches_istiod()
    {
        IReadOnlyList<HelmCommand> commands =
            ComponentLifecycleService.SubchartInstallCommands(IstioBaseRow(IstioBaseWithMirror), IstioBase);

        HelmCommand istiod = commands.Should().ContainSingle(
            "the registry field sets a value in istiod; it is not a chart of its own").Subject;
        istiod.ReleaseName.Should().Be("istiod");
        YamlFormMerger.ExtractValue(istiod.ValuesYaml!, "global.hub").Should().Be("entit.azurecr.io/istio");

        // The rest of istiod's catalog values still arrive with it.
        YamlFormMerger.ExtractValue(istiod.ValuesYaml!, "pilot.autoscaleMin").Should().Be("2");
    }

    [Theory]
    [InlineData("# subchart:istiod=true")]
    [InlineData("# subchart:istiod=true\n# subchart:istiod:global:hub=")]
    [InlineData(null)]
    public void A_cluster_that_chose_no_registry_pulls_from_Docker_Hub(string? storedValues)
    {
        // Production's row today, an emptied field, and a row with no values at all.
        HelmCommand istiod = ComponentLifecycleService
            .SubchartInstallCommands(IstioBaseRow(storedValues), IstioBase).Single();

        YamlFormMerger.ExtractValue(istiod.ValuesYaml!, "global.hub").Should().Be("docker.io/istio");
    }

    [Fact]
    public void A_control_plane_without_istiod_installs_no_subchart()
    {
        ComponentLifecycleService
            .SubchartInstallCommands(IstioBaseRow("# subchart:istiod=false\n# subchart:istiod:global:hub=entit.azurecr.io/istio"), IstioBase)
            .Should().BeEmpty();
    }

    [Fact]
    public void The_registry_field_is_not_mistaken_for_a_subchart_release()
    {
        // A scan pairs each subchart release on a cluster with its parent; "istiod:global:hub" is no release.
        ComponentCatalog.GetSubchartParents().Keys.Should().NotContain(name => name.Contains(':'));
    }

    [Fact]
    public async Task Removing_the_control_plane_removes_istiod_and_nothing_named_after_the_registry_field()
    {
        await SeedIstioControlPlaneAsync(IstioBaseWithMirror);

        await sut.UninstallSubchartsAsync(tenantId, componentId);

        helm.Select(h => h.Invocation.ReleaseName).Should().Equal("istiod");
    }

    [Fact]
    public async Task A_mirror_chosen_for_the_cluster_reaches_helm_exactly_as_written()
    {
        // From the stored row to the values file helm reads. (The repo URL is cleared only so the test does
        // not run `helm repo add` on the machine it runs on.)
        await SeedIstioControlPlaneAsync(IstioBaseWithMirror);
        ClusterComponent row = await db.ClusterComponents.SingleAsync(c => c.Id == componentId);

        HelmCommand istiod = ComponentLifecycleService.SubchartInstallCommands(row, IstioBase).Single();
        istiod.RepoUrl = null;

        HelmExecutionResult result = await sut.ExecuteHelmAsync(tenantId, componentId, istiod);

        result.Success.Should().BeTrue(result.Output);
        (HelmInvocation invocation, string? values) = helm.Should().ContainSingle().Subject;
        invocation.Arguments.Should().Contain($"{CurrentCharts}/istiod");
        values.Should().Contain("hub: entit.azurecr.io/istio");
        YamlFormMerger.ExtractValue(values!, "global.hub").Should().Be("entit.azurecr.io/istio");
    }

    [Fact]
    public async Task A_retired_registry_typed_into_the_field_still_gives_way_to_Docker_Hub()
    {
        await SeedIstioControlPlaneAsync("# subchart:istiod=true\n# subchart:istiod:global:hub=registry.istio.io/release");
        ClusterComponent row = await db.ClusterComponents.SingleAsync(c => c.Id == componentId);

        HelmCommand istiod = ComponentLifecycleService.SubchartInstallCommands(row, IstioBase).Single();
        istiod.RepoUrl = null;

        await sut.ExecuteHelmAsync(tenantId, componentId, istiod);

        YamlFormMerger.ExtractValue(helm.Single().Values!, "global.hub").Should().Be("docker.io/istio");
    }

    // ═══════════════════════════ Istio deployed as an app ═══════════════════════════

    [Fact]
    public void An_app_installed_from_the_retired_bucket_is_fetched_from_the_replacement()
    {
        AppChartSource source = KubernetesOperationsService.ChartSourceFor(RetiredCharts, "istiod", "istio-cp");

        source.RepositoryUrl.Should().Be(CurrentCharts);
        source.ChartReference.Should().Be("entkube-istio-cp/istiod");
    }

    [Theory]
    [InlineData("https://charts.jetstack.io", "entkube-certs/cert-manager", "https://charts.jetstack.io")]
    [InlineData("oci://ghcr.io/istio/release/charts", "oci://ghcr.io/istio/release/charts/cert-manager", null)]
    [InlineData(null, "cert-manager", null)]
    public void An_app_from_anywhere_else_is_fetched_as_before(string? repoUrl, string chartReference, string? repositoryToAdd)
    {
        AppChartSource source = KubernetesOperationsService.ChartSourceFor(repoUrl, "cert-manager", "certs");

        source.ChartReference.Should().Be(chartReference);
        source.RepositoryUrl.Should().Be(repositoryToAdd);
    }

    private sealed class RecordingIndex(List<Uri?> asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked.Add(request.RequestUri);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    apiVersion: v1
                    entries:
                      base:
                        - name: base
                          version: 1.30.3
                          created: "2026-12-01T10:00:00.000Z"
                    """),
            });
        }
    }
}
