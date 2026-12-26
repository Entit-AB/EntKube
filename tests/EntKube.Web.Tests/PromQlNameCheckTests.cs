using Bunit;
using EntKube.Contracts.Catalog;
using EntKube.Contracts.Delivery;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Services;
using EntKube.Web.Services.Clusters;
using EntKube.Web.Services.Telemetry;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The metrics explorer writes PromQL out of words the browser hands it, and this pins that
/// none of those words can become PromQL of their own.
///
/// <para><b>The hole.</b> The metric name came from a <c>&lt;select&gt;</c>, but a Blazor Server
/// select accepts whatever value the browser sends, and the name was pasted into the query as it
/// stood. In the customer portal the explorer is fenced to the customer's namespaces, and a
/// forged name such as <c>kube_pod_info or up</c> (a gauge) or <c>x) or (up</c> (a counter, inside
/// <c>rate(...)</c>) puts a query of its own in front of the fence — one with no namespace
/// matcher — into the sum, so a customer could read the other
/// customers' namespaces on the same cluster. A metric name is now checked against Prometheus's
/// own rule for names and refused, before any query is built or sent, when it is anything else.</para>
///
/// <para><b>The words inside quotes.</b> A label value — the chosen service, the namespaces —
/// sits inside a PromQL string. Backslash and double quote were already escaped; a newline was
/// not, and the namespaces go into a regular-expression matcher, where <c>|</c> or <c>.*</c> in
/// a value would have matched other namespaces. Both now stay literal.</para>
///
/// <para>⚠️ Every refusal is paired with the ordinary case still building exactly the query it
/// built before, so a check that refused everything would not pass.</para>
/// </summary>
public sealed class PromQlNameCheckTests : BunitContext
{
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();

    // The three things PrometheusService asks before it can send a query anywhere. Nothing in
    // these tests sets them up: a test that expects a refusal checks that none of them was asked.
    private readonly Mock<IDeliveryApi> delivery = new();
    private readonly Mock<IClusterClientFactory> clusterClients = new();
    private readonly Mock<ICatalogApi> catalog = new();

    private PromMetricsService RealMetricsService()
    {
        PrometheusService prometheus = new PrometheusService(
            delivery.Object, clusterClients.Object, catalog.Object, new PromQueryCache(),
            NullLogger<PrometheusService>.Instance);

        return new PromMetricsService(prometheus, NullLogger<PromMetricsService>.Instance);
    }

    private void NothingWasAskedOfTheCluster()
    {
        delivery.Invocations.Should().BeEmpty("a refused name must not get as far as finding the cluster");
        clusterClients.Invocations.Should().BeEmpty("a refused name must not get as far as a cluster client");
        catalog.Invocations.Should().BeEmpty("a refused name must not get as far as finding Prometheus");
    }

    // ──────── Metric names that carry PromQL are refused ────────

    public static TheoryData<string> ForgedNames => new TheoryData<string>
    {
        "up{namespace!=\"\"} or vector(1)",
        "x) or (up",
        "up or up",
        "{__name__=\"up\"}",
        "1up",
        "up\n",
        " up",
        "",
    };

    [Theory]
    [MemberData(nameof(ForgedNames))]
    public void BuildSeriesQuery_NameCarryingPromQl_IsRefused(string forged)
    {
        IReadOnlyList<string> customerScope = PromMetricsQueryBuilder.BuildSelectors(["cust-a"], null, null);

        Action build = () => PromMetricsQueryBuilder.BuildSeriesQuery(forged, customerScope, 300, counter: false);

        build.Should().Throw<ArgumentException>().WithMessage("*not a metric name*");
    }

    [Theory]
    [MemberData(nameof(ForgedNames))]
    public void BuildSeriesByQuery_NameCarryingPromQl_IsRefused(string forged)
    {
        IReadOnlyList<string> customerScope = PromMetricsQueryBuilder.BuildSelectors(["cust-a"], null, null);

        Action build = () => PromMetricsQueryBuilder.BuildSeriesByQuery(forged, customerScope, "pod", 300, 24, counter: true);

        build.Should().Throw<ArgumentException>().WithMessage("*not a metric name*");
    }

    [Fact]
    public async Task GetSeriesAsync_ForgedName_IsRefusedBeforeAnyQueryIsSent()
    {
        PromMetricsService service = RealMetricsService();

        KubernetesOperationResult<List<TimeSeriesDataPoint>> result = await service.GetSeriesAsync(
            tenantId, clusterId, "up{namespace!=\"\"} or vector(1)", null,
            DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, namespaces: ["cust-a"]);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("not a metric name");
        NothingWasAskedOfTheCluster();
    }

    [Fact]
    public async Task GetSeriesByAsync_ForgedName_IsRefusedBeforeAnyQueryIsSent()
    {
        PromMetricsService service = RealMetricsService();

        KubernetesOperationResult<List<MetricSeriesGroup>> result = await service.GetSeriesByAsync(
            tenantId, clusterId, "x) or (up", null, "namespace",
            DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, namespaces: ["cust-a"]);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("not a metric name");
        NothingWasAskedOfTheCluster();
    }

    /// <summary>
    /// A forged name ending in <c>_count</c> would otherwise reach Prometheus through the
    /// counter check, which asks for the family's siblings before the chart query is built.
    /// </summary>
    [Fact]
    public async Task GetSeriesAsync_ForgedNameShapedLikeAHistogramCount_IsRefusedBeforeTheCounterLookup()
    {
        PromMetricsService service = RealMetricsService();

        KubernetesOperationResult<List<TimeSeriesDataPoint>> result = await service.GetSeriesAsync(
            tenantId, clusterId, "x) or (up_count", null,
            DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, namespaces: ["cust-a"]);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("not a metric name");
        NothingWasAskedOfTheCluster();
    }

    // ──────── Ordinary names build the same query as before ────────

    [Theory]
    [InlineData("http_requests_total", "sum(rate(http_requests_total{k8s_namespace_name=~\"cust-a\"}[300s]) or rate(http_requests_total{namespace=~\"cust-a\"}[300s]))")]
    [InlineData("node:cpu:ratio", "sum(node:cpu:ratio{k8s_namespace_name=~\"cust-a\"} or node:cpu:ratio{namespace=~\"cust-a\"})")]
    [InlineData("_private_gauge", "sum(_private_gauge{k8s_namespace_name=~\"cust-a\"} or _private_gauge{namespace=~\"cust-a\"})")]
    public void BuildSeriesQuery_OrdinaryName_BuildsTheSameQueryAsBefore(string metric, string expected)
    {
        IReadOnlyList<string> customerScope = PromMetricsQueryBuilder.BuildSelectors(["cust-a"], null, null);

        string promql = PromMetricsQueryBuilder.BuildSeriesQuery(
            metric, customerScope, 300, counter: PromMetricsQueryBuilder.IsCounter(metric));

        promql.Should().Be(expected);
    }

    [Fact]
    public void BuildSeriesByQuery_OrdinaryName_BuildsTheSameQueryAsBefore()
        => PromMetricsQueryBuilder.BuildSeriesByQuery(
                "node:cpu:ratio", PromMetricsQueryBuilder.BuildSelectors(["cust-a"], null, null), "namespace", 300, 24, counter: false)
            .Should().Be("topk(24, sum by (k8s_namespace_name, namespace) (node:cpu:ratio{k8s_namespace_name=~\"cust-a\"}"
                         + " or node:cpu:ratio{namespace=~\"cust-a\"}))");

    // ──────── Label values stay literals inside the customer's scope ────────

    /// <summary>
    /// A service name that tries to close its string and open a selector of its own stays one
    /// string, and both branches keep the namespace fence.
    /// </summary>
    [Fact]
    public void BuildSelectors_ServiceWithQuoteAndBackslash_StaysALiteralInsideTheNamespaceScope()
    {
        IReadOnlyList<string> selectors = PromMetricsQueryBuilder.BuildSelectors(
            ["cust-a"], null, "a\"} or up{x=\"\\");

        selectors.Should().Equal(
            """{k8s_namespace_name=~"cust-a",service_name="a\"} or up{x=\"\\"}""",
            """{namespace=~"cust-a",app_kubernetes_io_name="a\"} or up{x=\"\\"}""");
    }

    [Fact]
    public void BuildSelectors_ServiceWithNewline_IsEscapedNotLeftRaw()
    {
        IReadOnlyList<string> selectors = PromMetricsQueryBuilder.BuildSelectors(["cust-a"], null, "a\nb");

        selectors.Should().Equal(
            """{k8s_namespace_name=~"cust-a",service_name="a\nb"}""",
            """{namespace=~"cust-a",app_kubernetes_io_name="a\nb"}""");
    }

    /// <summary>
    /// The namespaces are joined into a regular expression, so a namespace is quoted for the
    /// regex as well as for the string: <c>|</c> and <c>.*</c> in a value match themselves, not
    /// every other namespace.
    /// </summary>
    [Fact]
    public void BuildSelectors_NamespaceWithRegexCharacters_MatchesOnlyItself()
    {
        IReadOnlyList<string> selectors = PromMetricsQueryBuilder.BuildSelectors(["cust-a|.*"], null, null);

        selectors.Should().Equal(
            """{k8s_namespace_name=~"cust-a\\|\\.\\*"}""",
            """{namespace=~"cust-a\\|\\.\\*"}""");
    }

    [Fact]
    public void BuildSelectors_SeveralOrdinaryNamespaces_StillJoinAsAlternatives()
        => PromMetricsQueryBuilder.BuildSelectors(["cust-a", "cust-a-staging"], null, null)
            .Should().Equal(
                """{k8s_namespace_name=~"cust-a|cust-a-staging"}""",
                """{namespace=~"cust-a|cust-a-staging"}""");

    /// <summary>
    /// The breakdown is the one label name a caller picks, and it is chosen from a fixed list:
    /// anything else falls back to the pod labels rather than reaching the query.
    /// </summary>
    [Fact]
    public void BuildSeriesByQuery_ForgedBreakdown_GroupsByThePodLabels()
        => PromMetricsQueryBuilder.BuildSeriesByQuery(
                "queue_depth", [], "pod) or (up", 300, 24, counter: false)
            .Should().Be("topk(24, sum by (k8s_pod_name, pod) (queue_depth))");

    // ──────── The page shows the refusal ────────

    /// <summary>
    /// The page end to end: discovery offers one ordinary metric, the browser sends a forged one
    /// in its place, and the chart is asked of the real <see cref="PromMetricsService"/>. The
    /// refusal is shown as the page's own warning, nothing reaches the cluster, and the page
    /// stays up.
    /// </summary>
    [Fact]
    public void MetricsExplorer_ForgedMetric_ShowsTheRefusalAndAsksNothing()
    {
        DiscoveryThenRealCharts metrics = new DiscoveryThenRealCharts(RealMetricsService(), "http_requests_total");
        Services.AddSingleton<IMetricsQuery>(metrics);

        IRenderedComponent<MetricsExplorer> cut = Render<MetricsExplorer>(ps => ps
            .Add(p => p.TenantId, tenantId)
            .Add(p => p.ClusterId, clusterId)
            .Add(p => p.Namespaces, ["cust-a"]));
        cut.WaitForState(() => cut.FindAll("select").Count == 4, TimeSpan.FromSeconds(10));

        cut.FindAll("select")[0].Change("up{namespace!=\"\"} or vector(1)");
        cut.Find("button").Click();

        cut.WaitForAssertion(
            () => cut.Markup.Should().Contain("not a metric name"),
            TimeSpan.FromSeconds(10));
        NothingWasAskedOfTheCluster();
    }

    /// <summary>
    /// Answers the dropdowns itself (no Prometheus in a unit test) and hands every chart
    /// question to the real service, which is the code under test.
    /// </summary>
    private sealed class DiscoveryThenRealCharts(PromMetricsService real, string offeredMetric) : IMetricsQuery
    {
        public Task<bool> HasDataAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<KubernetesOperationResult<List<string>>> GetMetricNamesAsync(
            Guid tenantId, Guid clusterId, CancellationToken ct = default,
            IReadOnlyList<string>? namespaces = null, string? podPattern = null)
            => Task.FromResult(KubernetesOperationResult<List<string>>.Success([offeredMetric]));

        public Task<KubernetesOperationResult<List<string>>> GetServicesAsync(
            Guid tenantId, Guid clusterId, CancellationToken ct = default,
            IReadOnlyList<string>? namespaces = null, string? podPattern = null)
            => Task.FromResult(KubernetesOperationResult<List<string>>.Success([]));

        public Task<KubernetesOperationResult<List<TimeSeriesDataPoint>>> GetSeriesAsync(
            Guid tenantId, Guid clusterId, string name, string? service, DateTime from, DateTime to,
            int buckets = 60, CancellationToken ct = default,
            IReadOnlyList<string>? namespaces = null, string? podPattern = null)
            => real.GetSeriesAsync(tenantId, clusterId, name, service, from, to, buckets, ct, namespaces, podPattern);

        public Task<KubernetesOperationResult<List<MetricSeriesGroup>>> GetSeriesByAsync(
            Guid tenantId, Guid clusterId, string name, string? service, string dimension,
            DateTime from, DateTime to, int buckets = 60, int maxSeries = 24,
            CancellationToken ct = default,
            IReadOnlyList<string>? namespaces = null, string? podPattern = null)
            => real.GetSeriesByAsync(tenantId, clusterId, name, service, dimension, from, to, buckets, maxSeries, ct, namespaces, podPattern);
    }
}
