using EntKube.Web.Data;
using EntKube.Web.Services;

namespace EntKube.Web.Components.Pages.Tenants;

/// <summary>The permission, and the level of it, that opens one of the tenant page's sections.</summary>
public sealed record TenantSectionPermission(TenantFeature Feature, AccessLevel Level);

/// <summary>
/// Which permission opens each section of the tenant page.
///
/// <para>The page's tree and its router are in <c>TenantExplorer.razor</c>; what each section asks
/// for is here, in code, beside the others, so a test can hold every section the router opens to
/// having an entry. A section with no entry opens for nobody — the safe failure when somebody adds
/// a section and forgets this table.</para>
///
/// <para>Opening a section needs View. What is changed inside it is checked by the section itself,
/// area by area, against the same permission.</para>
/// </summary>
public static class TenantSections
{
    private static TenantSectionPermission Sees(TenantFeature feature) => new(feature, AccessLevel.View);

    /// <summary>Every section the tenant page routes, by its key.</summary>
    public static IReadOnlyDictionary<string, TenantSectionPermission> All { get; } = new Dictionary<string, TenantSectionPermission>
    {
        // The tenant's structure.
        ["environments"] = Sees(TenantFeature.Environments),
        ["clusters"] = Sees(TenantFeature.Clusters),

        // A wizard whose only purpose is to create a cluster opens where creating one does.
        ["new-cluster"] = new(TenantFeature.Clusters, AccessLevel.Manage),
        ["cloud-connections"] = Sees(TenantFeature.Clusters),
        ["groups"] = Sees(TenantFeature.Groups),

        // Services, per environment.
        ["databases"] = Sees(TenantFeature.Databases),
        ["search"] = Sees(TenantFeature.Databases),
        ["cache"] = Sees(TenantFeature.Cache),
        ["storage"] = Sees(TenantFeature.Storage),
        ["messaging"] = Sees(TenantFeature.Messaging),
        ["kafka"] = Sees(TenantFeature.Messaging),
        ["registry"] = Sees(TenantFeature.ContainerRegistry),
        ["identity"] = Sees(TenantFeature.Keycloak),
        ["ldap"] = Sees(TenantFeature.Keycloak),
        ["mail"] = Sees(TenantFeature.Keycloak),
        ["virtual-machines"] = Sees(TenantFeature.VirtualMachines),

        // Secrets and certificates.
        ["vault"] = Sees(TenantFeature.Secrets),
        ["certificates"] = Sees(TenantFeature.Secrets),
        ["secret-expiry"] = Sees(TenantFeature.Secrets),

        // What an operator watches.
        ["ingress"] = Sees(TenantFeature.Monitoring),
        ["overview"] = Sees(TenantFeature.Monitoring),
        ["logs"] = Sees(TenantFeature.Monitoring),
        ["log-analytics"] = Sees(TenantFeature.Monitoring),
        ["errors"] = Sees(TenantFeature.Monitoring),
        ["traces"] = Sees(TenantFeature.Monitoring),
        ["synthetics"] = Sees(TenantFeature.Monitoring),
        ["slos"] = Sees(TenantFeature.Monitoring),
        ["metrics"] = Sees(TenantFeature.Monitoring),
        ["infrastructure"] = Sees(TenantFeature.Monitoring),
        ["dashboards"] = Sees(TenantFeature.Monitoring),
        ["rum"] = Sees(TenantFeature.Monitoring),
        ["analytics"] = Sees(TenantFeature.Monitoring),
        ["telemetry-storage"] = Sees(TenantFeature.Monitoring),
        ["advisor"] = Sees(TenantFeature.Monitoring),
        ["workloads"] = Sees(TenantFeature.Deployments),
        ["cost"] = Sees(TenantFeature.Cost),

        // What fires, and who hears about it.
        ["alerts"] = Sees(TenantFeature.Alerting),
        ["alert-rules"] = Sees(TenantFeature.Alerting),
        ["telemetry-alerts"] = Sees(TenantFeature.Alerting),
        ["alert-routing"] = Sees(TenantFeature.Alerting),
        ["notifications"] = Sees(TenantFeature.Alerting),
        ["notification-providers"] = Sees(TenantFeature.Alerting),
        ["maintenance"] = Sees(TenantFeature.Alerting),

        // What an operator does to the platform over time.
        ["networking"] = Sees(TenantFeature.VPN),
        ["disaster-recovery"] = Sees(TenantFeature.Backups),
        ["blueprints"] = Sees(TenantFeature.Lifecycle),
        ["upgrades"] = Sees(TenantFeature.Lifecycle),
        ["drift"] = Sees(TenantFeature.Lifecycle),
        ["rollouts"] = Sees(TenantFeature.Lifecycle),
        ["supply-chain"] = Sees(TenantFeature.Lifecycle),
        ["jit-access"] = Sees(TenantFeature.JitAccess),
        ["api-tokens"] = Sees(TenantFeature.ApiTokens),
    };

    /// <summary>What opens an application's page (<c>?app=</c>).</summary>
    public static TenantSectionPermission App { get; } = Sees(TenantFeature.Apps);

    /// <summary>What opens a cluster's page (<c>?cluster=</c>).</summary>
    public static TenantSectionPermission Cluster { get; } = Sees(TenantFeature.Clusters);

    /// <summary>
    /// The tabs of a cluster's page, and the permission each belongs to. Opening the page needs
    /// Clusters: View; its tabs are other subjects' — its VPN tab is the VPN's, its logs Monitoring's.
    /// </summary>
    public static IReadOnlyDictionary<string, TenantFeature> ClusterTabs { get; } = new Dictionary<string, TenantFeature>
    {
        ["monitoring"] = TenantFeature.Monitoring,
        ["logs"] = TenantFeature.Monitoring,
        ["nodes"] = TenantFeature.Clusters,
        ["components"] = TenantFeature.Clusters,
        ["bootstrap"] = TenantFeature.Clusters,
        ["catrust"] = TenantFeature.Clusters,
        ["workloads"] = TenantFeature.Deployments,
        ["vpn"] = TenantFeature.VPN,
        ["networking"] = TenantFeature.VPN,
        ["policies"] = TenantFeature.Governance,
    };

    /// <summary>
    /// The tabs of an app's page (per environment), and the permission each belongs to. Opening
    /// the page needs Apps: View; its Vault tab is the secrets', its Databases tab the databases'.
    /// </summary>
    public static IReadOnlyDictionary<string, TenantFeature> AppTabs { get; } = new Dictionary<string, TenantFeature>
    {
        ["deployments"] = TenantFeature.Deployments,
        ["resources"] = TenantFeature.Deployments,
        ["autoscaling"] = TenantFeature.Deployments,
        ["metrics"] = TenantFeature.Monitoring,
        ["governance"] = TenantFeature.Governance,
        ["connectivity"] = TenantFeature.Governance,
        ["external-access"] = TenantFeature.Apps,
        ["git-access"] = TenantFeature.GitRepositories,
        ["vault"] = TenantFeature.Secrets,
        ["registries"] = TenantFeature.ContainerRegistry,
        ["databases"] = TenantFeature.Databases,
        ["messaging"] = TenantFeature.Messaging,
        ["cache"] = TenantFeature.Cache,
        ["storage"] = TenantFeature.Storage,
        ["identity"] = TenantFeature.Keycloak,
        ["vpn"] = TenantFeature.VPN,
    };

    /// <summary>Whether a tab of a page opens for this person. An unknown tab, or nothing handed down, opens nothing.</summary>
    public static bool TabOpens(IReadOnlyDictionary<string, TenantFeature> tabs, string? tab, EffectivePermissions? permissions) =>
        tab is not null && tabs.TryGetValue(tab, out TenantFeature feature)
        && (permissions ?? EffectivePermissions.Nothing).Allows(feature, AccessLevel.View);

    /// <summary>The permission a section asks for, or null if the tenant page has no such section.</summary>
    public static TenantSectionPermission? Find(string? key) =>
        key is not null && All.TryGetValue(key, out TenantSectionPermission? needs) ? needs : null;

    /// <summary>Whether this person may open the section. A key the table does not know opens for nobody.</summary>
    public static bool OpensFor(string? key, EffectivePermissions permissions) =>
        Find(key) is TenantSectionPermission needs && permissions.Allows(needs.Feature, needs.Level);

    /// <summary>What a refusal says: the permission, by the name the roles page uses.</summary>
    public static string Needs(TenantSectionPermission needs) =>
        $"{PermissionCatalog.Describe(needs.Feature).Label}: {needs.Level}";
}
