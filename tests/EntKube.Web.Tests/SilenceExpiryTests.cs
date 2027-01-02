using System.Net;
using Bunit;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Modules.Api;
using EntKube.Web.Services;
using EntKube.Web.Services.Telemetry;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Ending a silence before its time, as Alertmanager's own "Expire" does: from the API, and from
/// the silences list on a cluster's Alerts panel.
///
/// <para>The story: an operator silenced "ApiDown" for a week while a fix was deployed. The fix
/// went out on the first day, and the silence now hides the alert if it comes back. Until now
/// the only way to end it was to wait out the week, or to open Alertmanager itself, which
/// nobody using EntKube has a way in to. Expiring sends Alertmanager
/// <c>DELETE /api/v2/silence/{id}</c>, and the alerts it kept quiet come through again at
/// once.</para>
///
/// <para><b>What a real Alertmanager answers</b> (0.35.1, tried on 2027-01-02): an active silence
/// is ended with 200 and then reads <c>expired</c>; expiring it again is 200 once more; an id it
/// does not hold is 404; an id that is not a UUID is 422. It never says "that was already over",
/// so EntKube reads the silence first: an agent asking to end one that has already ended is told
/// so, in words, rather than "done" for something that did nothing — as with an incident
/// resolved twice.</para>
///
/// <para>The Alertmanager here is in process: the real cluster factory decides whether the
/// cluster resolves for the tenant (tenant, kubeconfig), and only the SDK client it hands out
/// talks to <see cref="FakeAlertmanager"/>, which holds three silences: one active, one pending
/// and one already expired.</para>
/// </summary>
public sealed class SilenceExpiryTests : BunitContext, IDisposable
{
    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly FakeAlertmanager alertmanager = new();

    private readonly Guid activeId = Guid.NewGuid();
    private readonly Guid pendingId = Guid.NewGuid();
    private readonly Guid expiredId = Guid.NewGuid();

    private Guid tenantId;
    private Guid clusterId;
    private Guid strangerTenantId;
    private Guid strangerClusterId;

    public SilenceExpiryTests()
    {
        DateTime now = DateTime.UtcNow;

        alertmanager.Hold(activeId, "active", now.AddHours(-1), now.AddDays(6), "Deploying the ApiDown fix");
        alertmanager.Hold(pendingId, "pending", now.AddHours(2), now.AddHours(4), "Tonight's database failover");
        alertmanager.Hold(expiredId, "expired", now.AddDays(-2), now.AddDays(-1), "Last week's node upgrades");
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── Through the API's operations ──

    /// <summary>
    /// An active silence is ended: Alertmanager is asked to expire exactly that one, and reads it
    /// as expired afterwards. A pending one can be ended too, before it ever starts.
    /// </summary>
    [Fact]
    public async Task An_active_or_pending_silence_is_ended_on_the_tenants_Alertmanager()
    {
        IncidentOperationsApi api = await ApiAsync();

        IncidentChange active = await api.ExpireSilenceAsync(tenantId, clusterId, activeId);
        IncidentChange pending = await api.ExpireSilenceAsync(tenantId, clusterId, pendingId);

        active.Outcome.Should().Be(IncidentOutcome.Done, active.Refusal);
        pending.Outcome.Should().Be(IncidentOutcome.Done, pending.Refusal);
        alertmanager.Expired.Should().Equal(activeId, pendingId);
        alertmanager.StateOf(activeId).Should().Be("expired");
    }

    /// <summary>
    /// A silence that has already ended is a clash, said in words, and Alertmanager is not asked:
    /// it would answer 200 and the agent would be told "done".
    /// </summary>
    [Fact]
    public async Task A_silence_that_has_already_ended_is_a_clash_and_nothing_is_sent()
    {
        IncidentOperationsApi api = await ApiAsync();

        IncidentChange again = await api.ExpireSilenceAsync(tenantId, clusterId, expiredId);

        again.Outcome.Should().Be(IncidentOutcome.Refused);
        again.Refusal.Should().Contain("already ended");
        alertmanager.Expired.Should().BeEmpty();
    }

    /// <summary>
    /// A silence the cluster's Alertmanager does not hold is not found — whether it never existed or
    /// has been dropped since it expired — and nothing is sent.
    /// </summary>
    [Fact]
    public async Task A_silence_the_Alertmanager_does_not_hold_is_not_found()
    {
        IncidentOperationsApi api = await ApiAsync();

        IncidentChange missing = await api.ExpireSilenceAsync(tenantId, clusterId, Guid.NewGuid());

        missing.Outcome.Should().Be(IncidentOutcome.NotFound);
        alertmanager.Expired.Should().BeEmpty();
    }

    /// <summary>
    /// Another tenant's cluster is not found, with a silence id that is real on it, and its
    /// Alertmanager is never asked anything — not even for its list.
    /// </summary>
    [Fact]
    public async Task Another_tenants_cluster_is_not_found_and_is_never_asked()
    {
        IncidentOperationsApi api = await ApiAsync();
        alertmanager.Requests.Clear();

        IncidentChange theirs = await api.ExpireSilenceAsync(tenantId, strangerClusterId, activeId);
        IncidentChange askedAsThem = await api.ExpireSilenceAsync(strangerTenantId, clusterId, activeId);

        theirs.Outcome.Should().Be(IncidentOutcome.NotFound);
        askedAsThem.Outcome.Should().Be(IncidentOutcome.NotFound);
        alertmanager.Requests.Should().BeEmpty();
    }

    /// <summary>When Alertmanager refuses the expiry, the refusal comes back with its reason.</summary>
    [Fact]
    public async Task An_Alertmanager_that_refuses_is_answered_with_its_reason()
    {
        IncidentOperationsApi api = await ApiAsync();
        alertmanager.RefuseExpiry = true;

        IncidentChange refused = await api.ExpireSilenceAsync(tenantId, clusterId, activeId);

        refused.Outcome.Should().Be(IncidentOutcome.Failed);
        refused.Refusal.Should().Contain("500");
        alertmanager.StateOf(activeId).Should().Be("active");
    }

    // ── On the Alerts panel ──

    /// <summary>
    /// Each active silence in the panel's list has an Expire button; for someone at Alerting: Edit
    /// it ends that silence, and the list is read again.
    /// </summary>
    [Fact]
    public async Task The_panels_Expire_button_ends_the_silence_for_someone_who_edits_alerting()
    {
        IRenderedComponent<AlertPanel> panel = await PanelAsync(AccessLevel.Edit);

        panel.Find($"[data-expire-silence='{activeId}']").Click();

        panel.WaitForAssertion(() => alertmanager.Expired.Should().Equal(activeId));
        panel.WaitForAssertion(() => panel.FindAll($"[data-expire-silence='{activeId}']").Should().BeEmpty(
            "the list is read again, and an expired silence is not among the active ones shown"));
    }

    /// <summary>
    /// Someone who may only look at alerting is refused in the handler, whatever the page drew: a
    /// Blazor event reaches the server all the same.
    /// </summary>
    [Fact]
    public async Task The_panels_Expire_button_sends_nothing_for_someone_who_only_views_alerting()
    {
        IRenderedComponent<AlertPanel> panel = await PanelAsync(AccessLevel.View);

        panel.Find($"[data-expire-silence='{activeId}']").Click();

        alertmanager.Expired.Should().BeEmpty();
        alertmanager.StateOf(activeId).Should().Be("active");
    }

    // ── Helpers ──

    /// <summary>
    /// Two tenants, each with a cluster running kube-prometheus-stack and a kubeconfig in the vault.
    /// Both clusters' SDK clients reach the same in-process Alertmanager, so a request that got
    /// through to the stranger's would be seen.
    /// </summary>
    private async Task<PrometheusService> PrometheusAsync()
    {
        VaultService vault = testDb.CreateVaultService();
        (tenantId, clusterId) = await SeedClusterAsync(vault, "shop");
        (strangerTenantId, strangerClusterId) = await SeedClusterAsync(vault, "stranger");

        return new PrometheusService(
            new DeliveryApi(testDb.Factory),
            new AlertmanagerClients(
                new EntKube.Web.Services.Clusters.ClusterClientFactory(testDb.Factory, new Mock<IKubernetesClientFactory>().Object),
                alertmanager),
            new CatalogApi(testDb.Factory),
            new PromQueryCache(),
            NullLogger<PrometheusService>.Instance);
    }

    private async Task<IncidentOperationsApi> ApiAsync()
    {
        PrometheusService prometheus = await PrometheusAsync();
        DeliveryApi delivery = new(testDb.Factory);
        IncidentService incidents = new(testDb.Factory, delivery);
        NotificationService notifications = new(
            new Mock<IHttpClientFactory>().Object, testDb.Factory, new ConfigurationBuilder().Build(),
            NullLogger<NotificationService>.Instance);

        return new IncidentOperationsApi(
            testDb.Factory, incidents, new IncidentCorrelationService(incidents), notifications, prometheus,
            new CatalogApi(testDb.Factory));
    }

    /// <summary>The panel, opened on its silences list, for someone at <paramref name="alerting"/>.</summary>
    private async Task<IRenderedComponent<AlertPanel>> PanelAsync(AccessLevel alerting)
    {
        PrometheusService prometheus = await PrometheusAsync();
        Services.AddSingleton(new ToastService());
        JSInterop.Mode = JSRuntimeMode.Loose;

        EffectivePermissions permissions = EffectivePermissions.Granting(
            new Dictionary<TenantFeature, AccessLevel> { [TenantFeature.Alerting] = alerting });

        IRenderedComponent<AlertPanel> panel = Render<AlertPanel>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.ClusterId, clusterId)
            .Add(c => c.PrometheusService, prometheus)
            .AddCascadingValue(permissions));

        panel.FindAll("button").First(b => b.TextContent.Contains("Silences")).Click();
        panel.WaitForAssertion(() => panel.FindAll($"[data-expire-silence='{activeId}']").Should().ContainSingle());

        return panel;
    }

    private async Task<(Guid TenantId, Guid ClusterId)> SeedClusterAsync(VaultService vault, string name)
    {
        Tenant tenant = new() { Id = Guid.NewGuid(), Name = name, Slug = $"{name}-{Guid.NewGuid():N}" };
        Data.Environment env = new() { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = "production" };
        KubernetesCluster cluster = new()
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, EnvironmentId = env.Id,
            Name = $"{name}-k8s", ApiServerUrl = "https://k8s.example.com",
        };

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Set<Tenant>().Add(tenant);
            db.Set<Data.Environment>().Add(env);
            db.KubernetesClusters.Add(cluster);
            db.SaveChanges();

            db.ClusterComponents.Add(new ClusterComponent
            {
                Id = Guid.NewGuid(), ClusterId = cluster.Id, Name = "kube-prometheus-stack", ComponentType = "HelmChart",
                HelmChartName = "kube-prometheus-stack", ReleaseName = "prom", Namespace = "monitoring",
                Status = ComponentStatus.Installed, InstalledAt = DateTime.UtcNow.AddDays(-30),
            });
            db.SaveChanges();
        }

        await vault.InitializeVaultAsync(tenant.Id);
        await testDb.SeedKubeconfigAsync(vault, tenant.Id, cluster.Id, TestKubeconfig.Valid);

        return (tenant.Id, cluster.Id);
    }

    /// <summary>
    /// The API server, in process, with one Alertmanager behind it: any endpoints named for an
    /// Alertmanager lead to pod <c>am-0</c>, and through that pod's proxy it lists the silences it
    /// holds and expires them, as the real one does. Everything else is 404.
    /// </summary>
    private sealed class FakeAlertmanager
    {
        private const string Pod = "am-0";
        private const int Port = 9093;
        private readonly Dictionary<Guid, (string State, DateTime StartsAt, DateTime EndsAt, string Comment)> silences = [];

        /// <summary>Every request, as "METHOD path", in order.</summary>
        public List<string> Requests { get; } = [];

        /// <summary>The silences asked to expire, in order.</summary>
        public List<Guid> Expired { get; } = [];

        /// <summary>Answer every expiry with 500, as an Alertmanager that cannot write its state.</summary>
        public bool RefuseExpiry { get; set; }

        public void Hold(Guid id, string state, DateTime startsAt, DateTime endsAt, string comment) =>
            silences[id] = (state, startsAt, endsAt, comment);

        public string StateOf(Guid id) => silences[id].State;

        public HttpResponseMessage Answer(HttpRequestMessage request)
        {
            string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            Requests.Add($"{request.Method} {path}");

            if (request.Method == HttpMethod.Get && path.StartsWith("/api/v1/namespaces/monitoring/endpoints/", StringComparison.Ordinal)
                && path.Contains("alertmanager", StringComparison.Ordinal))
            {
                string name = path[(path.LastIndexOf('/') + 1)..];

                return Json($$$"""
                    {"apiVersion":"v1","kind":"Endpoints","metadata":{"name":"{{{name}}}","namespace":"monitoring"},
                     "subsets":[{"addresses":[{"ip":"10.0.0.9","targetRef":{"kind":"Pod","name":"{{{Pod}}}","namespace":"monitoring"}}],
                                 "ports":[{"port":{{{Port}}},"protocol":"TCP"}]}]}
                    """);
            }

            string proxy = $"/api/v1/namespaces/monitoring/pods/{Pod}:{Port}/proxy";

            if (request.Method == HttpMethod.Get && path == $"{proxy}/-/healthy")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") };
            }

            if (request.Method == HttpMethod.Get && path == $"{proxy}/api/v2/silences")
            {
                return Json("[" + string.Join(",", silences.Select(s => $$$"""
                    {"id":"{{{s.Key}}}","status":{"state":"{{{s.Value.State}}}"},"comment":"{{{s.Value.Comment}}}","createdBy":"maria",
                     "startsAt":"{{{s.Value.StartsAt:o}}}","endsAt":"{{{s.Value.EndsAt:o}}}",
                     "matchers":[{"name":"alertname","value":"ApiDown","isRegex":false,"isEqual":true}]}
                    """)) + "]");
            }

            if (request.Method == HttpMethod.Delete && path.StartsWith($"{proxy}/api/v2/silence/", StringComparison.Ordinal))
            {
                if (RefuseExpiry)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("\"cannot write state\"") };
                }

                if (!Guid.TryParse(path[(path.LastIndexOf('/') + 1)..], out Guid id) || !silences.TryGetValue(id, out (string State, DateTime StartsAt, DateTime EndsAt, string Comment) held))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                // As the real one: 200 whatever the silence's state, and from now on it reads expired.
                Expired.Add(id);
                silences[id] = ("expired", held.StartsAt, DateTime.UtcNow, held.Comment);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(
                    """{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"NotFound","code":404}""",
                    System.Text.Encoding.UTF8, "application/json"),
            };
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>The last handler in an SDK client's chain: answers from the fake and never calls through.</summary>
    private sealed class AnsweredBy(FakeAlertmanager server) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpResponseMessage response = server.Answer(request);

            // The SDK builds its result from the response's request; a real handler always sets it.
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// The real factory's resolution — so tenant scoping and the kubeconfig gate are the
    /// production ones — with only the SDK client swapped for one that talks to the fake.
    /// </summary>
    private sealed class AlertmanagerClients(
        EntKube.Web.Services.Clusters.IClusterClientFactory real, FakeAlertmanager server)
        : EntKube.Web.Services.Clusters.IClusterClientFactory
    {
        public async Task<EntKube.Web.Services.Clusters.IClusterClient?> ForAsync(
            Guid tenantId, Guid clusterId, CancellationToken ct = default)
        {
            EntKube.Web.Services.Clusters.IClusterClient? resolved = await real.ForAsync(tenantId, clusterId, ct);

            if (resolved is null)
            {
                return null;
            }

            Mock<EntKube.Web.Services.Clusters.IClusterClient> client = new(MockBehavior.Strict);
            client.SetupGet(c => c.ClusterId).Returns(resolved.ClusterId);
            client.SetupGet(c => c.ClusterName).Returns(resolved.ClusterName);
            client.Setup(c => c.GetPooledSdkClient()).Returns(() => new k8s.Kubernetes(
                new k8s.KubernetesClientConfiguration { Host = "https://k8s.example.com" },
                new AnsweredBy(server)));
            return client.Object;
        }
    }
}
