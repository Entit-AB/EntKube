namespace EntKube.Web.Components.Pages.Portal;

/// <summary>
/// One service an app uses, as a leaf under the app in the portal's tree.
/// </summary>
/// <param name="Key">How the portal names it in its address and its switch.</param>
/// <param name="Label">What the customer reads.</param>
/// <param name="Icon">The Bootstrap icon beside it.</param>
public sealed record PortalAppService(string Key, string Label, string Icon);

/// <summary>
/// What a customer finds when they open one of their apps in the portal.
///
/// <para>The page is split in two. The tabs across the top of an app in an environment are about
/// the app itself: what is deployed, what it runs as, who it talks to and how it performs. Every
/// service the app uses — its secrets, databases, messaging, cache, storage, registry credentials,
/// identity and addresses — is a leaf under the app in the tree instead, with a page of its own.
/// A service used to be in both places, and the app page offered customers a VPN tab; this is the
/// one place that says which is where.</para>
/// </summary>
public static class PortalAppPage
{
    /// <summary>
    /// The tabs the app page shows in the portal. The same page shows more to the tenant's own
    /// people, where their role decides; in the portal only these are offered.
    /// </summary>
    public static readonly IReadOnlySet<string> Tabs =
        new HashSet<string>(StringComparer.Ordinal) { "deployments", "resources", "connectivity", "metrics" };

    /// <summary>
    /// The services chosen per environment: picking one asks which environment (or goes straight in
    /// when the app has only one) and opens that service's page for it.
    /// </summary>
    public static readonly IReadOnlySet<string> EnvironmentServices =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "databases", "messaging", "cache", "storage", "registries", "cluster-access",
        };

    /// <summary>
    /// The services listed under an app, in the order the tree shows them.
    /// </summary>
    /// <param name="hasIdentity">Whether the app has an identity realm of its own.</param>
    /// <param name="hasHarborProject">Whether the app has a project in the tenant's Harbor.</param>
    public static List<PortalAppService> Services(bool hasIdentity, bool hasHarborProject)
    {
        // Every app has a place for its secrets and for each data service, whether or not it uses
        // one yet: the page says so, and says whom to ask.

        List<PortalAppService> services =
        [
            new("secrets", "App Secrets", "bi-key"),
            new("databases", "Databases", "bi-database"),
            new("messaging", "Messaging", "bi-send"),
            new("cache", "Cache", "bi-lightning"),
            new("storage", "Storage", "bi-bucket"),
            new("registries", "Registries", "bi-box-seam"),
        ];

        // An identity realm and a Harbor project exist only for some apps, so they are listed only
        // for those. The Harbor project is named for what it is, so it does not read as a second
        // "Registries"; its key stays "registry", which portal links already carry.

        if (hasIdentity)
        {
            services.Add(new("identity", "Identity", "bi-shield-lock"));
        }

        if (hasHarborProject)
        {
            services.Add(new("registry", "Harbor project", "bi-archive"));
        }

        services.Add(new("urls", "URLs", "bi-globe"));
        services.Add(new("cluster-access", "Cluster access", "bi-terminal"));
        return services;
    }
}
