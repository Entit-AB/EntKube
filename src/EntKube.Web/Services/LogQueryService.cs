using System.Collections.Concurrent;
using EntKube.Web.Data;
using EntKube.Web.Services.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Backend-agnostic log query facade the log viewers inject instead of a concrete backend.
/// For each cluster it routes to the native Postgres telemetry store when that store holds
/// recent data for the cluster, otherwise to Loki. The decision is data-driven, so:
///   • paid/BYO-Loki clusters (which ship to Loki, not the native store) → Loki,
///   • clusters not yet cut over → Loki,
///   • clusters shipping to the native store → Postgres,
/// all with no per-cluster flag or configuration. The method surface mirrors LokiService and
/// PgLogService exactly, so switching a viewer's injection to this type is a drop-in.
/// </summary>
public class LogQueryService(
    ITelemetryBackends backends,
    LokiService loki,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    ILogger<LogQueryService> logger)
{
    /// <summary>
    /// How long a backend probe may take before the viewer stops waiting on it and treats it as a no.
    ///
    /// Probing is not the work — it only decides which store to ask — but it runs before the first thing
    /// the operator sees, so a slow probe is indistinguishable from a broken page: the namespace picker
    /// sits on "Loading namespaces…" with nothing to say. Both probes reach out of the process (a cluster's
    /// API server for Loki, the segment store for the native side), so both can be slow for reasons that
    /// have nothing to do with the cluster being looked at. A probe that overruns is left running — its
    /// result still lands in the cache for the next load — and this one answers "no".
    /// </summary>
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(8);

    // The routing probes (component check + HasDataAsync) would otherwise run before EVERY facade
    // call — ~5 extra round-trips per log-panel load. Memoize per cluster for a few seconds: long
    // enough for one page render to share a single probe, short enough to pick up newly-arriving
    // native data. The service is scoped (per circuit), so this cache is per user session.
    //
    // Concurrent, because the viewers deliberately issue facade calls in parallel — a search and its
    // histogram together, every deployment's pod and container dropdowns at once — and every one of
    // those routes through here first. A plain Dictionary written from two of them at the same moment
    // is not merely a lost entry: it can corrupt the bucket chain and throw, or spin, on a later read.
    //
    // Keyed on (tenant, cluster) rather than cluster alone, now that the collector probe is asked
    // as a tenant. A cluster has one owner, so the pair looks redundant — but a tenant who may
    // NOT see it gets an empty component list and therefore "no collector", and caching that
    // under the cluster id alone would answer the owner's next question with the stranger's
    // result. The two answers are about different questions and must not share a key.
    private readonly ConcurrentDictionary<(Guid TenantId, Guid ClusterId), (bool UseNative, DateTime At)> _routeCache = new();
    private readonly ConcurrentDictionary<(Guid TenantId, Guid ClusterId), (bool Installed, DateTime At)> _installedCache = new();

    /// <summary>
    /// True when the EntKube telemetry collector (otel-collector) is installed on the cluster.
    /// This is the signal that EntKube native telemetry OWNS logs/traces for the cluster — so it
    /// takes over even before the first batch lands, and even when Loki is also installed.
    ///
    /// <para>Public because it is the whole of the routing decision that depends on the tenant,
    /// and therefore the part worth asserting on its own: the rest of this facade cannot be
    /// exercised without both backends constructed, while this answers from Catalog alone.</para>
    /// </summary>
    public async Task<bool> NativeCollectorInstalledAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        if (_installedCache.TryGetValue((tenantId, clusterId), out (bool Installed, DateTime At) c)
            && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(5))
            return c.Installed;

        // Asked of Catalog rather than read out of its table. The predicate is deliberately
        // asymmetric and is kept exactly as it was: the chart name is the upstream chart, the
        // release name and the name are EntKube's own, and matching all three uniformly is how
        // this kind of lookup goes wrong.
        bool installed = (await catalog.GetComponentsForClusterAsync(tenantId, clusterId, ct))
            .Any(x => x.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed
                && ((x.HelmChartName != null && x.HelmChartName.Contains("opentelemetry-collector"))
                    || (x.ReleaseName != null && x.ReleaseName.Contains("otel-collector"))
                    || x.Name.Contains("otel-collector")));

        _installedCache[(tenantId, clusterId)] = (installed, DateTime.UtcNow);
        return installed;
    }

    /// <summary>
    /// The native backend as the asking tenant sees it. Obtained per call rather than injected,
    /// because the routing underneath it (in-cluster node vs management-plane store) asks Catalog a
    /// tenant-scoped question — see <see cref="ITelemetryBackends"/> for why that tenant arrives
    /// through a factory instead of on <see cref="ILogBackend"/>'s own methods.
    /// </summary>
    private ILogBackend Native(Guid tenantId) => backends.LogsFor(tenantId);

    // Auto = policy default; Native/Loki = the viewer's explicit override (a cluster can have both).
    private async Task<bool> UseNativeAsync(
        Guid tenantId, Guid clusterId, LogBackendKind backend, CancellationToken ct)
    {
        if (!Native(tenantId).IsEnabled) return false;
        if (backend == LogBackendKind.Native) return true;
        if (backend == LogBackendKind.Loki) return false;

        if (_routeCache.TryGetValue((tenantId, clusterId), out (bool UseNative, DateTime At) c)
            && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(5))
            return c.UseNative;

        // Auto: EntKube takes over when its collector is installed (even before data arrives);
        // otherwise use native only if it already holds data, else fall back to Loki.
        bool useNative = await NativeCollectorInstalledAsync(tenantId, clusterId, ct)
            || await WithinBudgetAsync(Native(tenantId).HasDataAsync(clusterId, ct), clusterId, "EntKube telemetry");
        _routeCache[(tenantId, clusterId)] = (useNative, DateTime.UtcNow);
        return useNative;
    }

    /// <summary>Which log backends are usable for this cluster — drives the viewer's source picker.
    /// Native counts as usable when its collector is installed (it owns the cluster) or it already
    /// holds data; Loki when its component is installed.</summary>
    /// <remarks>
    /// The two probes run together. Neither depends on the other — the native one reads the component
    /// list and, only if no collector is registered, asks the store whether it holds anything; the Loki
    /// one resolves that cluster's Loki Service — and this call sits directly in front of the first
    /// namespace query on every log view, so awaiting them one after the other put a whole round-trip
    /// between opening the page and starting the work. Only the native probe touches this service's
    /// caches, so there is nothing to synchronise.
    /// </remarks>
    public async Task<(bool Native, bool Loki)> ProbeBackendsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        Task<bool> nativeProbe = Native(tenantId).IsEnabled
            ? NativeUsableAsync(tenantId, clusterId, ct)
            : Task.FromResult(false);
        Task<bool> lokiProbe = loki.IsAvailableAsync(tenantId, clusterId, ct);
        return (await WithinBudgetAsync(nativeProbe, clusterId, "EntKube telemetry"),
                await WithinBudgetAsync(lokiProbe, clusterId, "Loki"));
    }

    /// <summary>Waits <see cref="ProbeBudget"/> for a probe and answers "no" if it overruns, so a slow or
    /// wedged backend costs the viewer a source rather than the whole page.</summary>
    private async Task<bool> WithinBudgetAsync(Task<bool> probe, Guid clusterId, string what)
    {
        if (probe == await Task.WhenAny(probe, Task.Delay(ProbeBudget))) return await probe;

        // Nobody awaits the overrunning probe, so its exceptions would be unobserved; and its result is
        // still worth having — it populates the route/endpoint caches for the next load.
        _ = probe.ContinueWith(t => logger.LogDebug(t.Exception, "{Backend} probe for cluster {ClusterId} "
            + "finished after the viewer stopped waiting.", what, clusterId), TaskScheduler.Default);

        logger.LogWarning(
            "{Backend} availability probe for cluster {ClusterId} exceeded {Budget}s; treating it as "
            + "unavailable for this page load so the log viewer can open.", what, clusterId, ProbeBudget.TotalSeconds);
        return false;
    }

    private async Task<bool> NativeUsableAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
        => await NativeCollectorInstalledAsync(tenantId, clusterId, ct)
            || await Native(tenantId).HasDataAsync(clusterId, ct);

    public async Task<bool> IsAvailableAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
        => await UseNativeAsync(tenantId, clusterId, LogBackendKind.Auto, ct)
            || await loki.IsAvailableAsync(tenantId, clusterId, ct);

    public async Task<KubernetesOperationResult<List<string>>> GetNamespacesAsync(
        Guid tenantId, Guid clusterId, LogBackendKind backend = LogBackendKind.Auto, int windowMinutes = 60, CancellationToken ct = default)
        => await UseNativeAsync(tenantId, clusterId, backend, ct)
            ? await Native(tenantId).GetNamespacesAsync(clusterId, windowMinutes, ct)
            : await loki.GetNamespacesAsync(tenantId, clusterId, ct);

    public async Task<KubernetesOperationResult<List<string>>> GetPodsAsync(
        Guid tenantId, Guid clusterId, string namespaceName, LogBackendKind backend = LogBackendKind.Auto, int windowMinutes = 60, CancellationToken ct = default)
        => await UseNativeAsync(tenantId, clusterId, backend, ct)
            ? await Native(tenantId).GetPodsAsync(clusterId, namespaceName, windowMinutes, ct)
            : await loki.GetPodsAsync(tenantId, clusterId, namespaceName, ct);

    public async Task<KubernetesOperationResult<List<string>>> GetContainersAsync(
        Guid tenantId, Guid clusterId, string namespaceName, LogBackendKind backend = LogBackendKind.Auto, int windowMinutes = 60, CancellationToken ct = default)
        => await UseNativeAsync(tenantId, clusterId, backend, ct)
            ? await Native(tenantId).GetContainersAsync(clusterId, namespaceName, windowMinutes, ct)
            : await loki.GetContainersAsync(tenantId, clusterId, namespaceName, ct);

    public async Task<KubernetesOperationResult<List<LokiLogStream>>> QueryAsync(
        Guid tenantId, Guid clusterId, LogQueryFilter filter, DateTime from, DateTime to, int limit = 200,
        LogBackendKind backend = LogBackendKind.Auto, CancellationToken ct = default)
    {
        KubernetesOperationResult<List<LokiLogStream>> result = await UseNativeAsync(tenantId, clusterId, backend, ct)
            ? await Native(tenantId).QueryAsync(clusterId, filter, from, to, limit, ct)
            // Loki path: minLevel is re-applied client-side by the viewer; attribute filters are native-only.
            : await loki.QueryRangeMultiAsync(
                tenantId, clusterId, filter.Namespaces, filter.Pod, filter.Container, filter.Text, from, to, limit, ct,
                filter.Workload);

        // Every store was asked for the one workload already. What it answered is checked here all
        // the same, because the stores are not equally able to keep to it: the pattern they are
        // given is slightly wider than the workload, and an in-cluster node older than this filter
        // ignores it and answers with the whole namespace.
        if (filter.Workload is not null && result.IsSuccess && result.Data is not null)
        {
            return KubernetesOperationResult<List<LokiLogStream>>.Success(filter.Workload.StreamsOf(result.Data));
        }

        return result;
    }

    /// <summary>
    /// Log-volume histogram for the native store; returns an empty set for Loki-backed clusters
    /// (the viewer then simply omits the volume strip). Attribute filters are native-only.
    /// </summary>
    public async Task<KubernetesOperationResult<List<LogHistogramBucket>>> GetHistogramAsync(
        Guid tenantId, Guid clusterId, LogQueryFilter filter, DateTime from, DateTime to, int buckets = 48,
        LogBackendKind backend = LogBackendKind.Auto, CancellationToken ct = default)
        => await UseNativeAsync(tenantId, clusterId, backend, ct)
            ? await Native(tenantId).GetHistogramAsync(clusterId, filter, from, to, buckets, ct)
            : await loki.GetHistogramAsync(tenantId, clusterId, filter, from, to, buckets, ct);
}

/// <summary>Which log backend the viewer queries. Auto picks by where the data is.</summary>
public enum LogBackendKind { Auto, Native, Loki }
