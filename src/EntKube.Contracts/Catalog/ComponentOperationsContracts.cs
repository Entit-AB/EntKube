namespace EntKube.Contracts.Catalog;

/// <summary>How an operation on a component ended.</summary>
public enum ComponentOutcome
{
    /// <summary>It was done: values stored, or Helm ran and succeeded.</summary>
    Done,

    /// <summary>No such component or cluster in this tenant — including one that is another tenant's.</summary>
    NotFound,

    /// <summary>
    /// Well asked, but not now or not here: the component is busy, the change needs the top level,
    /// a dependency is missing, the component is already there. Nothing was changed.
    /// </summary>
    Refused,

    /// <summary>The request itself is wrong: an unknown catalog key, nothing to change.</summary>
    Invalid,

    /// <summary>Helm (or kubectl) ran and failed. The component records the failure.</summary>
    Failed,
}

/// <summary>What a component is configured to deploy: its chart version and its Helm values.</summary>
public sealed record ComponentValues(string? ChartVersion, string? HelmValues);

/// <summary>
/// A change to a component's stored values, with what it replaced — so a caller that changed the
/// wrong thing can put it back with the same call.
/// </summary>
public sealed record ComponentValuesEdit(
    ComponentOutcome Outcome, string? Refusal, ComponentValues? Previous, ComponentValues? Current)
{
    public static ComponentValuesEdit NotFound() => new(ComponentOutcome.NotFound, null, null, null);

    public static ComponentValuesEdit Refused(string why) => new(ComponentOutcome.Refused, why, null, null);

    public static ComponentValuesEdit Invalid(string why) => new(ComponentOutcome.Invalid, why, null, null);

    public static ComponentValuesEdit Changed(ComponentValues previous, ComponentValues current) =>
        new(ComponentOutcome.Done, null, previous, current);
}

/// <summary>
/// One run against a cluster — an install, an apply, an uninstall — and how it ended.
/// </summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Refusal">Why it did not run or did not succeed, in words for the caller.</param>
/// <param name="Output">Helm's and the hooks' transcript, empty when nothing ran.</param>
/// <param name="ComponentId">
/// The component acted on. For an install it is the one just registered, so a caller whose install
/// failed can find it to retry, rather than being told "already exists" by its next attempt.
/// </param>
/// <param name="ChartVersion">The chart version the component is pinned to afterwards.</param>
public sealed record ComponentRun(
    ComponentOutcome Outcome, string? Refusal, string Output, Guid? ComponentId, string? ChartVersion)
{
    public static ComponentRun NotFound() => new(ComponentOutcome.NotFound, null, "", null, null);

    public static ComponentRun Refused(string why, Guid? componentId = null) =>
        new(ComponentOutcome.Refused, why, "", componentId, null);

    public static ComponentRun Invalid(string why) => new(ComponentOutcome.Invalid, why, "", null, null);
}

/// <summary>
/// A catalog component to put on a cluster. Omitted fields take the catalog's defaults — and the
/// values default to the catalog entry's starting values, which is what the page's form opens with.
/// </summary>
public sealed record ComponentInstallRequest(
    string CatalogKey, string? HelmValues, string? Namespace, string? ReleaseName, string? ChartVersion);

/// <summary>
/// How far an apply may go. Everything it does not allow is refused before anything changes, with
/// the reason — never quietly narrowed.
/// </summary>
/// <param name="AcrossMajorVersion">
/// It may move the chart across a major version, which expects breaking changes and migrates data
/// forward only.
/// </param>
/// <param name="Downtime">
/// It may take a workload holding a volume no second pod can mount to zero replicas for the
/// duration — downtime, accepted up front.
/// </param>
public sealed record ApplyLatitude(bool AcrossMajorVersion, bool Downtime)
{
    /// <summary>The everyday apply: neither.</summary>
    public static ApplyLatitude Everyday { get; } = new(false, false);
}

/// <summary>
/// What can be done to the components on a tenant's clusters: configure them, apply them, add them
/// from the catalog and remove them — the cluster page's actions, for callers that have no page.
///
/// <para><b>Why apart from <see cref="ICatalogApi"/>.</b> That contract answers questions and stores
/// values; this one runs Helm. Running Helm means the install orchestrator and the upgrade runner,
/// and they reach Keycloak, Harbor and the rest — several of which ask <see cref="ICatalogApi"/>
/// themselves. Putting these on <see cref="ICatalogApi"/> would make its implementation depend on its
/// own callers.</para>
///
/// <para>Every method takes the tenant and the cluster. The cluster is part of the address: a
/// component asked for under a cluster it is not on is not found, as is one that is another
/// tenant's.</para>
/// </summary>
public interface IComponentOperations
{
    /// <summary>
    /// Stores new Helm values and/or a new chart version. Changes nothing on the cluster: the next
    /// apply deploys them. A version across a major is refused — that is a breaking apply's to make.
    /// </summary>
    Task<ComponentValuesEdit> SetValuesAsync(
        Guid tenantId, Guid clusterId, Guid componentId, string? helmValues, string? chartVersion,
        CancellationToken ct = default);

    /// <summary>
    /// Applies a component — a values change, a re-apply, or with <paramref name="chartVersion"/> an
    /// upgrade — through the same path as the cluster page and the fleet upgrade report.
    /// </summary>
    Task<ComponentRun> ApplyAsync(
        Guid tenantId, Guid clusterId, Guid componentId, string? chartVersion, ApplyLatitude latitude,
        CancellationToken ct = default);

    /// <summary>
    /// Adds a catalog component to a cluster and installs it. Refused, with nothing registered, for a
    /// component only the cluster page can set up, one whose dependencies are not on the cluster, and
    /// one that is already there.
    /// </summary>
    Task<ComponentRun> InstallAsync(
        Guid tenantId, Guid clusterId, ComponentInstallRequest request, CancellationToken ct = default);

    /// <summary>
    /// Uninstalls a component from its cluster. The registration stays, NotInstalled, so it can be
    /// installed again with its configuration.
    /// </summary>
    Task<ComponentRun> UninstallAsync(
        Guid tenantId, Guid clusterId, Guid componentId, CancellationToken ct = default);
}
