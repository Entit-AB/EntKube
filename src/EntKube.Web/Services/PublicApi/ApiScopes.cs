namespace EntKube.Web.Services.PublicApi;

/// <summary>
/// One resource a scope lets a caller address, and the exact operations that reach it.
/// </summary>
/// <param name="Label">
/// How the resource is described to the operator deciding whether to grant the scope. Free prose,
/// because a person reads it.
///
/// <para>⚠️ The prose is NOT machine-checked and cannot be. What is checked is the list beside
/// it: <c>ApiScopeAdvertisementTests</c> asserts that the operations declared across a scope are
/// EXACTLY the operations the running app guards with it. So a label can still be badly worded,
/// but it cannot sit next to a set of operations that is wrong — and a reviewer reading a diff
/// that adds <c>DELETE</c> to this list is looking straight at the sentence that has to cover it.</para>
/// </param>
/// <param name="Operations">
/// Method and path, with the route-group prefix removed and every route parameter written
/// <c>{}</c>: <c>GET /clusters</c>, <c>POST /apps/{}/secrets/sync</c>.
///
/// <para>⚠️ Exact operations rather than a path segment, and the difference is the whole
/// assertion. Matching on a segment made the check method-blind and prefix-happy: adding
/// <c>DELETE /advisor/findings/{}</c> under <c>ops:write</c> was satisfied by the already-declared
/// segment <c>advisor</c>, so a token advertised as "Acknowledge advisor findings" could delete
/// them with every test green. Set equality on (method, path) has no such slack.</para>
/// </param>
public sealed record ApiScopeResource(string Label, IReadOnlyList<string> Operations);

/// <summary>What a scope lets a caller do, and to what.</summary>
/// <param name="Action">
/// The verb shown to the operator. <see cref="ReadOnlyAction"/> exactly when the scope grants
/// nothing but <c>GET</c>s, and something else when it can change state.
///
/// <para>⚠️ This is the one piece of the sentence that IS checked, because it is the one prose
/// error a machine can see: a scope granting <c>PUT</c> and <c>DELETE</c> whose sentence begins
/// "Read" is wrong no matter what follows. <c>config:read</c> and <c>config:write</c> declare the
/// same resource and the same label — the verb is the only thing that distinguishes their two
/// sentences, and it had no assertion at all. Which particular verb a mutating scope uses
/// ("Trigger", "Change", "Acknowledge") is prose and is not checked.</para>
/// </param>
public sealed record ApiScopeGrant(string Action, IReadOnlyList<ApiScopeResource> Resources)
{
    /// <summary>The verb a scope must use when it grants reads and nothing else.</summary>
    public const string ReadOnlyAction = "Read";

    /// <summary>Every operation this scope grants, across all its resources.</summary>
    public IEnumerable<string> Operations => Resources.SelectMany(r => r.Operations);

    /// <summary>
    /// True when any declared operation is not a <c>GET</c>. Derived from the operations rather
    /// than declared beside them, so it cannot disagree with them.
    /// </summary>
    public bool Mutates =>
        Operations.Any(o => !o.StartsWith("GET ", StringComparison.Ordinal));

    /// <summary>The sentence the token-creation UI shows beside the scope's checkbox.</summary>
    ///
    /// <para>⚠️ Semicolons once any label carries a comma of its own, and that is not styling.
    /// "A, B and C" attaches its final "and" to whatever immediately precedes it, so a label like
    /// "every user account in this installation, including users of other tenants" followed by
    /// "and SCIM's discovery document" reads as though the tenants and the document are one list.
    /// On consent text a mis-parse is a misstatement.</para>
    public string Describe()
    {
        string[] labels = [.. Resources.Select(r => r.Label)];

        if (labels.Any(l => l.Contains(',', StringComparison.Ordinal)))
        {
            return $"{Action} {string.Join("; ", labels)}";
        }

        string joined = labels.Length switch
        {
            0 => "",
            1 => labels[0],
            _ => string.Join(", ", labels[..^1]) + " and " + labels[^1],
        };

        return $"{Action} {joined}";
    }
}

/// <summary>
/// The scope vocabulary for public API tokens.
///
/// Deliberately small and resource-shaped rather than one scope per endpoint: a
/// vocabulary an operator cannot hold in their head gets granted wholesale, which
/// defeats the point. Read and write are always separate — the common case (a
/// dashboard, a monitoring integration) needs no write access at all.
///
/// <para><b>Updated 2026-11-04. What was wrong.</b> Every scope's description was hand-written
/// prose, and <see cref="Describe"/> is rendered as the label of the checkbox an operator ticks in
/// <c>ApiTokensTab.razor</c> — so it is the consent text, not documentation. Measured against the
/// routes, every one of the eight was wrong, in both directions:</para>
///
/// <list type="bullet">
/// <item><c>apps:write</c> said "Trigger deployment syncs and restarts" and also granted
/// <c>POST /apps/{appId}/secrets/sync</c>, which pushes an app's vaulted secrets into the cluster.
/// An operator issuing a token so CI can restart a pod was also handing it secret delivery, and
/// the label never said so.</item>
/// <item><c>ops:read</c> said "advisor findings, incidents, drift and vulnerability reports" and
/// granted eleven routes — among them <c>/cost</c>, <c>/cost/history</c> and <c>/cost/months</c>,
/// which carry the whole cloud bill with per-customer attribution.</item>
/// <item>In the other direction <c>fleet:read</c> advertised nodes and workloads,
/// <c>apps:read</c> advertised environments, <c>ops:write</c> advertised opening and resolving
/// incidents, and <c>config:read</c> advertised rollout policies. None of those four have a
/// route at all; see docs/api-scope-coverage.md.</item>
/// </list>
///
/// <para>⭐ So the description is no longer written. Each scope declares what it grants as
/// <see cref="ApiScopeResource"/> data, keyed by the route segment that serves it, and
/// <see cref="Describe"/> renders the sentence from that list. The prose and the assertion now
/// read the same field, which is the only arrangement where a wrong description cannot stay
/// green: a ratchet asserts numbers, never explanations, so the explanation has to be built out
/// of something countable.</para>
/// </summary>
public static class ApiScopes
{
    /// <summary>Clusters and the components installed on them.</summary>
    public const string FleetRead = "fleet:read";

    /// <summary>
    /// Read cluster blueprints, their rollouts, and the blueprint runs on clusters. A run is on a
    /// cluster, so this needs Clusters: View beside Lifecycle: View.
    /// </summary>
    public const string BlueprintsRead = "blueprints:read";

    /// <summary>Change a blueprint's steps and variables — the Blueprints page's Edit. No cluster changes.</summary>
    public const string BlueprintsWrite = "blueprints:write";

    /// <summary>
    /// Create and delete blueprints, including capturing one from a cluster — the page's Manage.
    /// Its own scope so a token that tends a recipe cannot remove it.
    /// </summary>
    public const string BlueprintsManage = "blueprints:manage";

    /// <summary>
    /// Bootstrap a cluster with a blueprint — the cluster page's Manage, which is all the bootstrap
    /// panel asks. It puts software on a cluster.
    /// </summary>
    public const string BlueprintsBootstrap = "blueprints:bootstrap";

    /// <summary>
    /// Resume or cancel a blueprint run on a cluster — the cluster page's Edit. Resuming installs the
    /// steps that failed, so it changes the cluster; its own scope so a token that only nurses runs
    /// along cannot start new ones.
    /// </summary>
    public const string BlueprintsRuns = "blueprints:runs";

    /// <summary>
    /// Start a rollout of a changed blueprint and promote it from cluster to cluster. The page asks
    /// Manage on both Lifecycle and Clusters: it decides what runs where, across clusters.
    /// Cancelling one is the page's Lifecycle: Edit and lives in blueprints:write.
    /// </summary>
    public const string BlueprintsRollout = "blueprints:rollout";

    /// <summary>Apps and deployments.</summary>
    /// <summary>
    /// Configure and apply the components on a tenant's clusters — the everyday level of the cluster
    /// page's Clusters permission. An apply that cannot be walked back is not in it.
    /// </summary>
    public const string ComponentsWrite = "components:write";

    /// <summary>
    /// Add components from the catalog, uninstall them, and apply what cannot be walked back: a move
    /// across a major chart version, or one that takes workloads offline. The top level of the
    /// Clusters permission, as on the page; its own scope so a token that keeps components current
    /// does not also hold the power to remove them.
    /// </summary>
    public const string ComponentsManage = "components:manage";

    public const string AppsRead = "apps:read";

    /// <summary>Deployment syncs and restarts — and secret delivery.</summary>
    public const string AppsWrite = "apps:write";

    /// <summary>An environment's Kyverno admission policies and what they found.</summary>
    public const string KyvernoRead = "kyverno:read";

    /// <summary>
    /// Switch an environment's built-in Kyverno policies on, off or between audit and enforce, and
    /// apply them — the Governance tab's Edit. Applying writes into every app namespace of the
    /// environment, so this is its own scope and not apps:write.
    /// </summary>
    public const string KyvernoWrite = "kyverno:write";

    /// <summary>
    /// Add and remove custom Kyverno policies: YAML of the caller's own that every app namespace of
    /// the environment is held to. The tab keeps that at Governance: Manage.
    /// </summary>
    public const string KyvernoManage = "kyverno:manage";

    /// <summary>
    /// The tenant's Postgres clusters (CloudNativePG) and MongoDB clusters (the MongoDB Community
    /// Operator), their databases and live state, and which deployments each database is bound to,
    /// and each cluster's backups, and whether a MongoDB cluster's backup schedule is firing. The
    /// Search tab's Elasticsearch clusters (ECK) too, which it keeps under Databases: their tiers,
    /// users, live state and the deployments bound to each. Names and Secret names only: never a
    /// password, nor an adopted MongoDB cluster's connection string.
    /// </summary>
    public const string DatabasesRead = "databases:read";

    /// <summary>
    /// The everyday work on a Postgres cluster, as the Databases tab's Edit: grow its storage,
    /// restart or re-apply it, add and import databases, rotate their passwords and deliver their
    /// credentials, bind them to a deployment, back it up now, set its backup schedule and limits,
    /// and roll it to a new minor version. On a MongoDB cluster: restart and resize it, create
    /// databases and record the ones already on an adopted cluster, rotate their passwords and
    /// deliver their credentials, bind them to a deployment, back it up now, and set its backup
    /// schedule and limits. On an Elasticsearch cluster: make its users, change and re-apply their
    /// access, take them off, and bind them to a deployment.
    /// </summary>
    public const string DatabasesWrite = "databases:write";

    /// <summary>
    /// Create, import, restore, delete and unregister Postgres clusters, upgrade one to a later major
    /// version, return one to an earlier moment, delete a database, and clean up old backups — what
    /// the tab keeps at Databases: Manage, because each either starts something that costs, takes a
    /// cluster offline, or ends data. The same for MongoDB clusters: create, adopt, delete and
    /// unregister one, delete or unregister a database, and clean up old backups. And creating and
    /// deleting an Elasticsearch cluster, with every index in it.
    /// </summary>
    public const string DatabasesManage = "databases:manage";

    /// <summary>
    /// The tenant's Redis clusters (the OT-Container-Kit Redis Operator), their live state, and which
    /// deployments are bound to each, with the Secret, the user and the key prefix of each binding.
    /// Names only: never the admin password, nor an app's own.
    /// </summary>
    public const string CachesRead = "caches:read";

    /// <summary>
    /// The everyday work on a Redis, as the Cache tab's Edit: bind it to a deployment, which writes
    /// credentials into the deployment's namespace and gives the app a Redis user of its own; unbind,
    /// which revokes that user; sync a binding again; change the keys an app may use; and switch an
    /// older Redis to per-app users, which restarts its pods one at a time.
    /// </summary>
    public const string CachesWrite = "caches:write";

    /// <summary>
    /// Create and delete a Redis cluster — what the tab keeps at Cache: Manage, because one starts
    /// servers and volumes and the other ends everything cached in it.
    /// </summary>
    public const string CachesManage = "caches:manage";

    /// <summary>
    /// The tenant's RabbitMQ brokers, their live state, and which deployments are bound to each, with
    /// the vhost, the Secret and the user of each binding. Names only: never the admin password, nor
    /// an app's own.
    /// </summary>
    public const string MessagingRead = "messaging:read";

    /// <summary>
    /// The everyday work on a broker, as the Messaging tab's Edit: bind it to a deployment, which
    /// gives the app a user of its own on a vhost and writes its credentials into the deployment's
    /// namespace; unbind, which takes that user off the broker; and sync a binding again.
    /// </summary>
    public const string MessagingWrite = "messaging:write";

    /// <summary>
    /// Create and delete a broker — what the tab keeps at Messaging: Manage, because one starts
    /// servers and volumes and the other ends every message queued in it.
    /// </summary>
    public const string MessagingManage = "messaging:manage";

    /// <summary>
    /// The tenant's storage links — the S3 buckets and Azure containers EntKube knows of, on Cleura,
    /// CubeFS, AWS, Azure or MinIO — which deployments each is bound to and the Secret each binding
    /// writes, and, asked of the object store itself, a link's buckets, CORS rules and bucket
    /// policy. Never an access key or a secret key: they stay in the vault.
    /// </summary>
    public const string StorageRead = "storage:read";

    /// <summary>
    /// The everyday work on storage, as the Storage tab's Edit: change a bucket's CORS rules and its
    /// policy, rotate a Cleura link's keys, and bind a link to a deployment, unbind it and sync it
    /// again, which writes the link's keys into the deployment's namespace.
    /// </summary>
    public const string StorageWrite = "storage:write";

    /// <summary>
    /// Create and delete storage links — what the tab keeps at Storage: Manage, because creating one
    /// makes a bucket or hands EntKube a cloud account's keys, and deleting a Cleura bucket ends
    /// every object in it.
    /// </summary>
    public const string StorageManage = "storage:manage";

    /// <summary>An app's autoscalers in an environment, and the ones actually live on its clusters.</summary>
    public const string AutoscalingRead = "autoscaling:read";

    /// <summary>
    /// Change and apply an app's autoscalers — how many replicas its workloads run. Its own scope:
    /// a token minted so CI can sync a deployment was not asked to resize it.
    /// </summary>
    public const string AutoscalingWrite = "autoscaling:write";

    /// <summary>
    /// An app's vault as metadata: names, scopes, sync targets, certificate and OAuth details, and
    /// history. Never a value — no scope reads one back.
    /// </summary>
    public const string SecretsRead = "secrets:read";

    /// <summary>Store, rotate, re-scope, roll back and point an app's secrets at a cluster.</summary>
    public const string SecretsWrite = "secrets:write";

    /// <summary>Delete an app's secrets. Its own scope, as Secrets: Manage is on the page.</summary>
    public const string SecretsManage = "secrets:manage";

    /// <summary>
    /// Power actions on KubeVirt virtual machines. Its own scope: stopping a customer's VM is not what a
    /// token minted to sync a deployment was asked to do, and apps:write is advertised as exactly that.
    /// </summary>
    public const string VmsWrite = "vms:write";

    /// <summary>
    /// The tenant's incidents one at a time, as the Incidents page opens them: the alert, who has
    /// it, the notes written on it, and which notification channels it was sent to, by name — never
    /// a channel's webhook address or token — and the open incidents grouped by cause.
    /// </summary>
    public const string IncidentsRead = "incidents:read";

    /// <summary>
    /// Working an incident, as the Incidents page's Edit: acknowledge it, resolve it, hand it to
    /// somebody, write a note on it, and send it to the tenant's notification channels again.
    /// </summary>
    public const string IncidentsWrite = "incidents:write";

    /// <summary>
    /// Deciding who is paged, as the On-Call page's Manage: add, rename, take out of service and
    /// delete on-call schedules, and put people on the rota or take them off it.
    /// </summary>
    public const string IncidentsManage = "incidents:manage";

    /// <summary>
    /// What keeps alerts quiet and where they go: the tenant's maintenance windows, a cluster's
    /// Alertmanager — the alerts it holds now and its silences — the alert routing rules, the
    /// telemetry alert rules, and the tenant's notification channels. A channel is told by what it
    /// is and how it sends, never by its address, token or signing secret.
    /// </summary>
    public const string AlertsRead = "alerts:read";

    /// <summary>
    /// Deciding who is told about what, and what nobody is, as the Alerting tab's Edit: schedule and
    /// end maintenance windows, add silences to a cluster's Alertmanager and end them early, add, change and delete
    /// alert routing rules and telemetry alert rules, and switch a notification channel on or off
    /// or send a test message through it.
    /// </summary>
    public const string AlertsWrite = "alerts:write";

    /// <summary>
    /// Add and delete notification channels — what the Notification Channels page keeps at
    /// Alerting: Manage, because adding one sends the tenant's alerts somewhere new and stores that
    /// place's webhook address or token, and deleting one deletes the routing rules that send to it.
    /// </summary>
    public const string AlertsManage = "alerts:manage";

    /// <summary>The operational reports, cost among them.</summary>
    public const string OpsRead = "ops:read";

    /// <summary>
    /// Read the contents of application logs. Separate from ops:read, whose reports are summaries:
    /// log lines carry whatever the application printed, and a token issued to read the cost report
    /// must not gain that when a route is added.
    /// </summary>
    public const string LogsRead = "logs:read";

    /// <summary>Acknowledge advisor findings.</summary>
    public const string OpsWrite = "ops:write";

    /// <summary>Read EntKube's own configuration — the cluster price sheets.</summary>
    public const string ConfigRead = "config:read";

    /// <summary>
    /// Change EntKube's own configuration. Separate from ops:write because that scope is
    /// about reacting to incidents, while this one reshapes how the platform behaves —
    /// a Terraform run holds it, an on-call responder does not need it.
    /// </summary>
    public const string ConfigWrite = "config:write";

    /// <summary>
    /// Provision and deprovision users over SCIM. Its own scope rather than folded into
    /// a broader one: a token that can disable people's accounts is handed to a directory
    /// connector, and that connector has no business reading clusters or syncing apps.
    /// </summary>
    public const string ScimProvision = "scim:provision";

    public const string TicketsRead = "tickets:read";

    public const string TicketsWrite = "tickets:write";

    /// <summary>
    /// The role permission somebody needs to hand a token this scope, or null where none is
    /// enforced yet. A token acts for whoever minted it, so it can carry no more than they hold:
    /// <c>tickets:read</c> reads what "Tickets: View" reads, and <c>tickets:write</c> can merge
    /// tickets, which the support desk keeps at "Tickets: Manage".
    /// </summary>
    public static IReadOnlyList<(EntKube.Web.Data.TenantFeature Feature, EntKube.Web.Data.AccessLevel Level)> RolesNeededFor(string scope) => scope switch
    {
        TicketsRead => [(EntKube.Web.Data.TenantFeature.SupportTickets, EntKube.Web.Data.AccessLevel.View)],
        TicketsWrite => [(EntKube.Web.Data.TenantFeature.SupportTickets, EntKube.Web.Data.AccessLevel.Manage)],

        // The platform's: each scope needs what the role would need to see or do the same on the
        // page — every part of it. fleet:read also lists virtual machines.
        FleetRead => [(EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.View), (EntKube.Web.Data.TenantFeature.VirtualMachines, EntKube.Web.Data.AccessLevel.View)],
        ComponentsWrite => [(EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.Edit)],
        ComponentsManage => [(EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.Manage)],
        BlueprintsRead => [(EntKube.Web.Data.TenantFeature.Lifecycle, EntKube.Web.Data.AccessLevel.View), (EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.View)],
        BlueprintsWrite => [(EntKube.Web.Data.TenantFeature.Lifecycle, EntKube.Web.Data.AccessLevel.Edit)],
        // Capturing a cluster reads what the cluster runs, so the cluster has to be visible too.
        BlueprintsManage => [(EntKube.Web.Data.TenantFeature.Lifecycle, EntKube.Web.Data.AccessLevel.Manage), (EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.View)],
        // The three run scopes are split exactly where the page's checks are: the bootstrap panel asks
        // Clusters: Manage to start a run and Clusters: Edit to resume or cancel one; the rollout panel
        // asks Manage on both Lifecycle and Clusters to start or promote a rollout.
        BlueprintsBootstrap => [(EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.Manage)],
        BlueprintsRuns => [(EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.Edit)],
        BlueprintsRollout => [(EntKube.Web.Data.TenantFeature.Lifecycle, EntKube.Web.Data.AccessLevel.Manage), (EntKube.Web.Data.TenantFeature.Clusters, EntKube.Web.Data.AccessLevel.Manage)],
        AppsRead => [(EntKube.Web.Data.TenantFeature.Apps, EntKube.Web.Data.AccessLevel.View)],
        AppsWrite => [(EntKube.Web.Data.TenantFeature.Deployments, EntKube.Web.Data.AccessLevel.Edit)],

        // The Governance tab's levels: reading at View, the built-in policies and applying at Edit,
        // custom YAML at Manage. Autoscaling is reached from an app's deployments and kept at the
        // same levels the Autoscaling tab asks for.
        KyvernoRead => [(EntKube.Web.Data.TenantFeature.Governance, EntKube.Web.Data.AccessLevel.View)],
        KyvernoWrite => [(EntKube.Web.Data.TenantFeature.Governance, EntKube.Web.Data.AccessLevel.Edit)],
        KyvernoManage => [(EntKube.Web.Data.TenantFeature.Governance, EntKube.Web.Data.AccessLevel.Manage)],
        AutoscalingRead => [(EntKube.Web.Data.TenantFeature.Deployments, EntKube.Web.Data.AccessLevel.View)],
        // The Databases tab's levels. Binding a database to a deployment is asked on the app's
        // page, and at Databases: Edit there too.
        DatabasesRead => [(EntKube.Web.Data.TenantFeature.Databases, EntKube.Web.Data.AccessLevel.View)],
        DatabasesWrite => [(EntKube.Web.Data.TenantFeature.Databases, EntKube.Web.Data.AccessLevel.Edit)],
        DatabasesManage => [(EntKube.Web.Data.TenantFeature.Databases, EntKube.Web.Data.AccessLevel.Manage)],

        // The Cache tab's levels. Binding a Redis to a deployment is asked on the tab, at Cache: Edit.
        CachesRead => [(EntKube.Web.Data.TenantFeature.Cache, EntKube.Web.Data.AccessLevel.View)],
        CachesWrite => [(EntKube.Web.Data.TenantFeature.Cache, EntKube.Web.Data.AccessLevel.Edit)],
        CachesManage => [(EntKube.Web.Data.TenantFeature.Cache, EntKube.Web.Data.AccessLevel.Manage)],
        MessagingRead => [(EntKube.Web.Data.TenantFeature.Messaging, EntKube.Web.Data.AccessLevel.View)],
        MessagingWrite => [(EntKube.Web.Data.TenantFeature.Messaging, EntKube.Web.Data.AccessLevel.Edit)],
        MessagingManage => [(EntKube.Web.Data.TenantFeature.Messaging, EntKube.Web.Data.AccessLevel.Manage)],

        // The Storage tab's levels. Binding a link to a deployment is asked on the app's page, at
        // Storage: Edit there too.
        StorageRead => [(EntKube.Web.Data.TenantFeature.Storage, EntKube.Web.Data.AccessLevel.View)],
        StorageWrite => [(EntKube.Web.Data.TenantFeature.Storage, EntKube.Web.Data.AccessLevel.Edit)],
        StorageManage => [(EntKube.Web.Data.TenantFeature.Storage, EntKube.Web.Data.AccessLevel.Manage)],

        AutoscalingWrite => [(EntKube.Web.Data.TenantFeature.Deployments, EntKube.Web.Data.AccessLevel.Edit)],

        SecretsRead => [(EntKube.Web.Data.TenantFeature.Secrets, EntKube.Web.Data.AccessLevel.View)],
        SecretsWrite => [(EntKube.Web.Data.TenantFeature.Secrets, EntKube.Web.Data.AccessLevel.Edit)],
        SecretsManage => [(EntKube.Web.Data.TenantFeature.Secrets, EntKube.Web.Data.AccessLevel.Manage)],
        VmsWrite => [(EntKube.Web.Data.TenantFeature.VirtualMachines, EntKube.Web.Data.AccessLevel.Edit)],
        // The Incidents page's levels: every acknowledge, resolve, assign, note and re-send there
        // (and on the Fleet advisor and the Alerts tab) asks Incidents: Edit. Maintenance windows and
        // silences are the Alerting tab's, at Alerting: Edit, whichever panel they are made from.
        IncidentsRead => [(EntKube.Web.Data.TenantFeature.Incidents, EntKube.Web.Data.AccessLevel.View)],
        IncidentsWrite => [(EntKube.Web.Data.TenantFeature.Incidents, EntKube.Web.Data.AccessLevel.Edit)],
        IncidentsManage => [(EntKube.Web.Data.TenantFeature.Incidents, EntKube.Web.Data.AccessLevel.Manage)],
        AlertsRead => [(EntKube.Web.Data.TenantFeature.Alerting, EntKube.Web.Data.AccessLevel.View)],
        AlertsWrite => [(EntKube.Web.Data.TenantFeature.Alerting, EntKube.Web.Data.AccessLevel.Edit)],
        AlertsManage => [(EntKube.Web.Data.TenantFeature.Alerting, EntKube.Web.Data.AccessLevel.Manage)],
        OpsRead or LogsRead => [(EntKube.Web.Data.TenantFeature.Monitoring, EntKube.Web.Data.AccessLevel.View)],
        OpsWrite => [(EntKube.Web.Data.TenantFeature.Monitoring, EntKube.Web.Data.AccessLevel.Edit)],
        ConfigRead => [(EntKube.Web.Data.TenantFeature.Cost, EntKube.Web.Data.AccessLevel.View)],
        ConfigWrite => [(EntKube.Web.Data.TenantFeature.Cost, EntKube.Web.Data.AccessLevel.Manage)],

        // SCIM provisions accounts installation-wide; a tenant role says nothing about it.
        _ => [],
    };

    /// <summary>The scopes, of those asked for, that this person's role does not let them hand out.</summary>
    public static IReadOnlyList<string> NotGrantableBy(EffectivePermissions permissions, IEnumerable<string> scopes) =>
        [.. scopes.Where(s => RolesNeededFor(s).Any(needed => !permissions.Allows(needed.Feature, needed.Level)))];

    /// <summary>Every scope, in the order they should be presented.</summary>
    // Declared before All: static field initializers run in declaration order, so
    // assigning All from a field declared below it would leave All null at runtime.
    private static readonly string[] AllScopes =
        [FleetRead, ComponentsWrite, ComponentsManage, BlueprintsRead, BlueprintsWrite, BlueprintsManage, BlueprintsBootstrap, BlueprintsRuns, BlueprintsRollout, AppsRead, AppsWrite, SecretsRead, SecretsWrite, SecretsManage, KyvernoRead, KyvernoWrite, KyvernoManage, AutoscalingRead, AutoscalingWrite, DatabasesRead, DatabasesWrite, DatabasesManage, CachesRead, CachesWrite, CachesManage, MessagingRead, MessagingWrite, MessagingManage, StorageRead, StorageWrite, StorageManage, VmsWrite, IncidentsRead, IncidentsWrite, IncidentsManage, AlertsRead, AlertsWrite, AlertsManage, OpsRead, LogsRead, OpsWrite, ConfigRead, ConfigWrite, TicketsRead, TicketsWrite, ScimProvision];

    public static readonly IReadOnlyList<string> All = AllScopes;

    /// <summary>
    /// What each scope grants, as the data both the operator's sentence and the route assertion
    /// are derived from.
    ///
    /// <para>⚠️ Adding a route under an existing scope means adding its resource here. That is
    /// the point, not an inconvenience: a route reachable with a scope whose label does not
    /// mention it is a grant nobody consented to, and that is how
    /// <c>/apps/{appId}/secrets/sync</c> came to be reachable with a token advertised as
    /// restarting pods.</para>
    /// </summary>
    private static readonly Dictionary<string, ApiScopeGrant> Grants = new(StringComparer.Ordinal)
    {
        [FleetRead] = new("Read", [
            new("clusters", ["GET /clusters"]),
            new("the components installed on a cluster", ["GET /clusters/{}/components"]),
            // ⚠️ Spelled out as the deployments' are: a component's Helm values are its configuration
            // and can hold whatever whoever configured it typed there.
            new("each component's chart version, Helm values and last error", ["GET /clusters/{}/components/{}"]),
            new("the component catalog with each entry's default values and form fields",
                ["GET /catalog", "GET /catalog/{}"]),
            new("the virtual machines on a cluster and their state", ["GET /clusters/{}/virtual-machines"]),
        ]),

        // ⚠️ A step's parameters are configuration and can hold whatever was typed there; passwords and
        // vaulted fields are withheld, which the label says so a reader does not assume everything is.
        [BlueprintsRead] = new("Read", [
            new("cluster blueprints with their steps, parameters (passwords withheld) and variables per environment",
                ["GET /blueprints", "GET /blueprints/{}", "GET /blueprints/{}/preview/{}"]),
            new("blueprint rollouts", ["GET /blueprints/{}/rollouts"]),
            new("the blueprint runs on a cluster with each step's output and error",
                ["GET /clusters/{}/bootstrap-runs", "GET /clusters/{}/bootstrap-runs/{}"]),
        ]),

        [BlueprintsWrite] = new("Change", [
            new("the name, steps and variables of cluster blueprints, without running them", [
                "PUT /blueprints/{}",
                "POST /blueprints/{}/steps", "PUT /blueprints/{}/steps/{}", "POST /blueprints/{}/steps/{}/move",
                "DELETE /blueprints/{}/steps/{}",
                "POST /blueprints/{}/variables", "PUT /blueprints/{}/variables/{}", "DELETE /blueprints/{}/variables/{}",
                "PUT /blueprints/{}/variables/{}/environments/{}",
            ]),
            // The page's Lifecycle: Edit, as here: stopping a rollout skips the clusters not yet
            // started and installs nothing.
            new("a rollout in progress, by cancelling it", ["POST /blueprints/{}/rollouts/{}/cancel"]),
        ]),

        [BlueprintsManage] = new("Create and delete", [
            new("cluster blueprints, including one captured from what a cluster runs",
                ["POST /blueprints", "DELETE /blueprints/{}", "POST /clusters/{}/blueprint"]),
        ]),

        // "Install" is what a run does to a cluster, and each sentence says so rather than "apply".
        [BlueprintsBootstrap] = new("Install software on", [
            new("a cluster by bootstrapping it with a blueprint", ["POST /clusters/{}/bootstrap-runs"]),
        ]),

        // Resuming re-runs the failed steps, so it installs too; the sentence leads with that.
        [BlueprintsRuns] = new("Resume, which installs the failed steps again, or cancel", [
            new("a blueprint run on a cluster",
                ["POST /clusters/{}/bootstrap-runs/{}/resume", "POST /clusters/{}/bootstrap-runs/{}/cancel"]),
        ]),

        [BlueprintsRollout] = new("Install software on clusters by starting and promoting", [
            new("rollouts of a changed blueprint to the clusters built from it",
                ["POST /blueprints/{}/rollouts", "POST /blueprints/{}/rollouts/{}/promote"]),
        ]),

        // Deleting is not here and has no route: it destroys the VM's imported disks, and the page
        // refuses it while the VM has published ports.
        [VmsWrite] = new("Start, stop, restart, pause, unpause and live-migrate", [
            new("virtual machines", [
                "POST /clusters/{}/virtual-machines/{}/{}/start", "POST /clusters/{}/virtual-machines/{}/{}/stop",
                "POST /clusters/{}/virtual-machines/{}/{}/restart", "POST /clusters/{}/virtual-machines/{}/{}/pause",
                "POST /clusters/{}/virtual-machines/{}/{}/unpause", "POST /clusters/{}/virtual-machines/{}/{}/migrate",
            ]),
        ]),

        [ComponentsWrite] = new("Change and apply", [
            new("the Helm values and chart version of a cluster's components, within a major version",
                ["PUT /clusters/{}/components/{}/values", "POST /clusters/{}/components/{}/apply"]),
        ]),

        // ⚠️ "Install" leads: this is the scope that puts software on a cluster and takes it off,
        // and the breaking apply is named for what it does rather than folded into "change".
        [ComponentsManage] = new("Install, uninstall and apply breaking changes to", [
            new("a cluster's components, breaking meaning a move across a major chart version or one that takes workloads offline",
                [
                    "POST /clusters/{}/components", "POST /clusters/{}/components/{}/uninstall",
                    "POST /clusters/{}/components/{}/apply-breaking",
                ]),
        ]),

        // `/apps` returns `customer = a.CustomerName` for every app, so this scope enumerates the
        // tenant's customer roster. ops:read was worded to admit per-customer attribution; this
        // discloses the same class of identity and had said only "apps".
        [AppsRead] = new("Read", [
            new("apps and the customer each one belongs to", ["GET /apps"]),
            new("deployments and their status", ["GET /deployments"]),
            // ⚠️ Spelled out because it is more than status: a deployment's Helm values and
            // manifests are its configuration, and can hold whatever its authors put in them.
            new("each deployment's chart, Helm values, Git source and manifests", ["GET /deployments/{}"]),
            new("the Kubernetes resources each deployment runs and their health", ["GET /deployments/{}/resources"]),
        ]),

        // ⚠️ The secret delivery is spelled out as its own resource, not folded into
        // "deployments", because it is a different privilege: the route pushes vaulted secret
        // material into a live cluster. An operator minting a token so CI could restart a pod was
        // granting that too, and the sentence did not say so.
        // ⚠️ "Change" leads, not "Trigger": this scope now also rewrites what a deployment
        // deploys — its chart version, values, Git source and manifests — and an operator minting a
        // token for CI to press Sync must be told that, as they were not told about secret delivery.
        [AppsWrite] = new("Change and trigger", [
            new("a deployment's chart version, Helm values, Git source and manifests", [
                "PUT /deployments/{}/chart", "PUT /deployments/{}/helm-values",
                "PUT /deployments/{}/git", "PUT /deployments/{}/manifests/{}",
            ]),
            new("a deployment sync or a restart",
                ["POST /deployments/{}/sync", "POST /deployments/{}/restart"]),
            new("delivery of an app's vaulted secrets into its cluster",
                ["POST /apps/{}/secrets/sync"]),
        ]),

        [KyvernoRead] = new("Read", [
            new("an environment's Kyverno admission policies, custom policies' YAML among them",
                ["GET /environments/{}/kyverno-policies"]),
            new("the policy results Kyverno recorded for the environment's app namespaces, naming each failing resource",
                ["GET /environments/{}/kyverno-policies/results"]),
        ]),

        // Detecting reads the clusters and stores what it finds, so it is a change too, and sits here.
        [KyvernoWrite] = new("Switch on, change, switch off, detect and apply", [
            new("an environment's built-in Kyverno policies, applied into every app namespace of the environment",
                [
                    "PUT /environments/{}/kyverno-policies/{}", "DELETE /environments/{}/kyverno-policies/{}",
                    "POST /environments/{}/kyverno-policies/detect", "POST /environments/{}/kyverno-policies/apply",
                ]),
        ]),

        [KyvernoManage] = new("Add and remove", [
            new("custom Kyverno validating policies written as YAML, which every app namespace of the environment is held to",
                ["POST /environments/{}/kyverno-policies/custom", "DELETE /environments/{}/kyverno-policies/custom/{}"]),
        ]),

        [DatabasesRead] = new("Read", [
            new("Postgres clusters, their databases and owners, and their live pods, storage and drift",
                ["GET /postgres-clusters", "GET /postgres-clusters/{}"]),
            new("which Postgres databases a deployment is bound to, and the Secret each is delivered in",
                ["GET /deployments/{}/postgres-bindings"]),
            new("a Postgres cluster's backups, as the cluster holds them", ["GET /postgres-clusters/{}/backups"]),
            new("MongoDB clusters, their databases and owners, and their live phase and member pods",
                ["GET /mongo-clusters", "GET /mongo-clusters/{}"]),
            new("which MongoDB databases a deployment is bound to, and the Secret each is delivered in",
                ["GET /deployments/{}/mongo-bindings"]),
            new("a MongoDB cluster's backups, and whether its scheduled-backup CronJob is there and firing",
                ["GET /mongo-clusters/{}/backups", "GET /mongo-clusters/{}/backup-schedule"]),
            new("Elasticsearch clusters, their tiers and users, their live state, and the apps bound to each",
                ["GET /elasticsearch-clusters", "GET /elasticsearch-clusters/{}", "GET /elasticsearch-clusters/{}/users"]),
            new("which Elasticsearch clusters a deployment is bound to, with the user and Secret of each",
                ["GET /deployments/{}/elasticsearch-bindings"]),
        ]),

        // ⚠️ Rotating and syncing write database credentials into live Secrets, and binding sends
        // them into a deployment's namespace: spelled out, as secret delivery is under apps:write.
        [DatabasesWrite] = new("Change, restart, add and deliver", [
            new("a Postgres cluster's storage size, a restart of it and a re-apply of its configuration",
                [
                    "POST /postgres-clusters/{}/storage", "POST /postgres-clusters/{}/restart",
                    "POST /postgres-clusters/{}/reapply",
                ]),
            new("new and imported databases in a Postgres cluster",
                ["POST /postgres-clusters/{}/databases", "POST /postgres-clusters/{}/databases/import"]),
            new("a database's password rotated, and its credentials delivered into its cluster and every bound deployment",
                [
                    "POST /postgres-clusters/{}/databases/{}/rotate-password",
                    "POST /postgres-clusters/{}/databases/{}/sync-credentials",
                ]),
            new("a deployment's bindings to Postgres databases, which put the credentials in its namespace",
                ["POST /deployments/{}/postgres-bindings", "DELETE /deployments/{}/postgres-bindings/{}"]),
            new("a backup of a Postgres cluster taken now, and its backup schedule and how many backups it keeps",
                ["POST /postgres-clusters/{}/backups", "PUT /postgres-clusters/{}/backup-settings"]),
            new("a rolling upgrade of a Postgres cluster within its major version",
                ["POST /postgres-clusters/{}/upgrade"]),
            new("a MongoDB cluster restarted member by member, and its storage, CPU and memory resized",
                ["POST /mongo-clusters/{}/restart", "POST /mongo-clusters/{}/resize"]),
            new("new databases in a MongoDB cluster, and existing ones on an adopted cluster recorded",
                ["POST /mongo-clusters/{}/databases", "POST /mongo-clusters/{}/databases/register"]),
            new("a MongoDB database's password rotated, and its credentials delivered into its cluster and every bound deployment",
                [
                    "POST /mongo-clusters/{}/databases/{}/rotate-password",
                    "POST /mongo-clusters/{}/databases/{}/sync-credentials",
                ]),
            new("a deployment's bindings to MongoDB databases, which put the credentials in its namespace",
                ["POST /deployments/{}/mongo-bindings", "DELETE /deployments/{}/mongo-bindings/{}"]),
            new("a backup of a MongoDB cluster taken now, and its backup schedule and how many backups it keeps",
                ["POST /mongo-clusters/{}/backups", "PUT /mongo-clusters/{}/backup-settings"]),
            new("users on an Elasticsearch cluster, each confined to an index pattern: made, their access changed and re-applied, and taken off",
                [
                    "POST /elasticsearch-clusters/{}/users", "PUT /elasticsearch-clusters/{}/users/{}/access",
                    "POST /elasticsearch-clusters/{}/users/{}/apply", "DELETE /elasticsearch-clusters/{}/users/{}",
                ]),
            new("a deployment's bindings to Elasticsearch clusters, which put a user's credentials in its namespace",
                [
                    "POST /deployments/{}/elasticsearch-bindings", "DELETE /deployments/{}/elasticsearch-bindings/{}",
                    "POST /deployments/{}/elasticsearch-bindings/{}/sync",
                ]),
        ]),

        [DatabasesManage] = new("Create, import, restore, upgrade a major version, delete and unregister", [
            new("Postgres clusters, deleting one with all its databases and data",
                [
                    "POST /postgres-clusters", "POST /postgres-clusters/import",
                    "DELETE /postgres-clusters/{}", "POST /postgres-clusters/{}/unregister",
                ]),
            new("a Postgres database, dropping it and its owner on the server",
                ["DELETE /postgres-clusters/{}/databases/{}"]),
            new("a Postgres cluster's oldest backups deleted beyond its limit, after which they cannot be restored from",
                ["POST /postgres-clusters/{}/backups/cleanup"]),
            new("a new Postgres cluster restored from another's backups",
                ["POST /postgres-clusters/{}/restore"]),
            new("a Postgres cluster upgraded to a later major version, offline while pg_upgrade runs",
                ["POST /postgres-clusters/{}/major-upgrade"]),
            new("a running Postgres cluster deleted and recovered to an earlier moment, losing everything written since",
                ["POST /postgres-clusters/{}/restore-in-place"]),
            new("MongoDB clusters, deleting one with all its databases and data",
                [
                    "POST /mongo-clusters", "POST /mongo-clusters/import",
                    "DELETE /mongo-clusters/{}", "POST /mongo-clusters/{}/unregister",
                ]),
            new("a MongoDB database, dropping its owner on the server, or one on an adopted cluster let go",
                ["DELETE /mongo-clusters/{}/databases/{}", "POST /mongo-clusters/{}/databases/{}/unregister"]),
            new("a MongoDB cluster's oldest backups deleted beyond its limit, after which the portal cannot restore from them",
                ["POST /mongo-clusters/{}/backups/cleanup"]),
            new("Elasticsearch clusters, deleting one with every index in it",
                ["POST /elasticsearch-clusters", "DELETE /elasticsearch-clusters/{}"]),
        ]),

        [CachesRead] = new("Read", [
            new("Redis clusters, their live leaders, followers and pods, and the apps bound to each",
                ["GET /redis-clusters", "GET /redis-clusters/{}"]),
            new("which Redis clusters a deployment is bound to, with the Secret, user and key prefix of each",
                ["GET /deployments/{}/redis-bindings"]),
        ]),

        // ⚠️ Binding and syncing write credentials into a deployment's namespace, and the switch
        // restarts a running Redis: spelled out, as secret delivery is under apps:write.
        [CachesWrite] = new("Bind, unbind, sync, confine and switch", [
            new("a deployment's bindings to Redis clusters, which give the app a Redis user and put its credentials in its namespace",
                [
                    "POST /deployments/{}/redis-bindings", "DELETE /deployments/{}/redis-bindings/{}",
                    "POST /deployments/{}/redis-bindings/{}/sync",
                ]),
            new("the keys an app may use in its Redis", ["PUT /deployments/{}/redis-bindings/{}/key-prefix"]),
            new("an older Redis switched to a user per app, restarting its pods one at a time",
                ["POST /redis-clusters/{}/per-app-users"]),
        ]),

        [CachesManage] = new("Create and delete", [
            new("Redis clusters, deleting one with everything cached in it",
                ["POST /redis-clusters", "DELETE /redis-clusters/{}"]),
        ]),

        [MessagingRead] = new("Read", [
            new("RabbitMQ brokers, their live state, and the apps bound to each",
                ["GET /rabbitmq-clusters", "GET /rabbitmq-clusters/{}"]),
            new("which RabbitMQ brokers a deployment is bound to, with the vhost, Secret and user of each",
                ["GET /deployments/{}/rabbitmq-bindings"]),
        ]),

        // ⚠️ Binding and syncing write credentials into a deployment's namespace: spelled out, as
        // secret delivery is under apps:write.
        [MessagingWrite] = new("Bind, unbind and sync", [
            new("a deployment's bindings to RabbitMQ brokers, which give the app a user on a vhost and put its credentials in its namespace",
                [
                    "POST /deployments/{}/rabbitmq-bindings", "DELETE /deployments/{}/rabbitmq-bindings/{}",
                    "POST /deployments/{}/rabbitmq-bindings/{}/sync",
                ]),
        ]),

        [MessagingManage] = new("Create and delete", [
            new("RabbitMQ brokers, deleting one EntKube made with every message in it, or forgetting one it adopted",
                ["POST /rabbitmq-clusters", "DELETE /rabbitmq-clusters/{}"]),
        ]),

        [StorageRead] = new("Read", [
            new("storage links, and the apps bound to each",
                ["GET /storage-links", "GET /storage-links/{}"]),
            new("a link's buckets, CORS rules and bucket policy, as the object store reports them",
                ["GET /storage-links/{}/buckets", "GET /storage-links/{}/cors", "GET /storage-links/{}/policy"]),
            new("which storage links a deployment is bound to, with the Secret of each",
                ["GET /deployments/{}/storage-bindings"]),
        ]),

        // ⚠️ Binding and syncing write a link's keys into a deployment's namespace, and rotating
        // breaks whatever still holds the old keys: spelled out, as secret delivery is under
        // apps:write.
        [StorageWrite] = new("Configure, rotate, bind, unbind and sync", [
            new("a bucket's CORS rules and bucket policy", ["PUT /storage-links/{}/cors", "PUT /storage-links/{}/policy"]),
            new("a Cleura link's keys, replaced by new ones while the old ones stop working",
                ["POST /storage-links/{}/rotate-credentials"]),
            new("a deployment's bindings to storage links, which put a link's keys in its namespace",
                [
                    "POST /deployments/{}/storage-bindings", "DELETE /deployments/{}/storage-bindings/{}",
                    "POST /deployments/{}/storage-bindings/{}/sync",
                ]),
        ]),

        [StorageManage] = new("Create and delete", [
            new("storage links, registering an AWS or Azure account's keys, or making a Cleura or CubeFS bucket",
                ["POST /storage-links", "POST /storage-links/cleura-buckets", "POST /storage-links/cubefs-buckets"]),
            new("storage links, and a Cleura bucket with every object in it",
                ["DELETE /storage-links/{}", "DELETE /storage-links/{}/bucket"]),
        ]),

        [AutoscalingRead] = new("Read", [
            new("an app's autoscalers in an environment", ["GET /apps/{}/environments/{}/autoscalers"]),
            new("the autoscalers live in the app's namespaces, including ones EntKube did not write",
                ["GET /apps/{}/environments/{}/autoscalers/scan"]),
        ]),

        [AutoscalingWrite] = new("Create, change, delete and apply", [
            new("an app's autoscalers, which decide how many replicas its workloads run",
                [
                    "POST /apps/{}/environments/{}/autoscalers", "PUT /apps/{}/environments/{}/autoscalers/{}",
                    "DELETE /apps/{}/environments/{}/autoscalers/{}", "POST /apps/{}/environments/{}/autoscalers/apply",
                ]),
        ]),

        // ⚠️ "as metadata" is the promise: a value, a private key or a client secret is never in
        // what these routes answer. Revealing one is a person's act on the page.
        [SecretsRead] = new("Read", [
            new("an app's vaulted secrets as metadata, never their values", ["GET /apps/{}/secrets"]),
            new("the history of an app's secret, without values", ["GET /apps/{}/secrets/{}/versions"]),
        ]),

        [SecretsWrite] = new("Store and change", [
            new("an app's secrets, certificates and OAuth clients",
                ["PUT /apps/{}/secrets", "PUT /apps/{}/certificates", "PUT /apps/{}/oauth-clients"]),
            new("which environment an app's secret belongs to", ["PUT /apps/{}/secrets/{}/scope"]),
            new("which cluster an app's secret is written to", ["PUT /apps/{}/secrets/{}/sync"]),
            new("an app's secret, back to an earlier value or to what its cluster holds",
                ["POST /apps/{}/secrets/{}/rollback", "POST /apps/{}/secrets/{}/refresh"]),
        ]),

        [SecretsManage] = new("Delete", [
            new("an app's secrets", ["DELETE /apps/{}/secrets/{}"]),
        ]),

        // Says what an incident carries and what it does not: a delivery names its channel, never
        // the channel's webhook address or token.
        [IncidentsRead] = new("Read", [
            new("incidents one at a time, with their notes and the notification channels each was sent to, by name",
                ["GET /incidents/{}"]),
            new("the open incidents grouped by cause", ["GET /incidents/groups"]),
            // A shift carries a phone number and a Teams handle: the rota is how somebody is reached.
            new("on-call schedules and their shifts, with how to reach whoever is on each, and who is on call now",
                ["GET /on-call/schedules", "GET /on-call/schedules/{}", "GET /on-call/now"]),
        ]),

        // ⚠️ Re-sending pages people: spelled out, so a token minted to acknowledge from a chat bot
        // is seen to be able to wake the on-call too.
        [IncidentsWrite] = new("Acknowledge, resolve, assign, annotate and re-send", [
            new("incidents, one or many at once",
                [
                    "POST /incidents/{}/acknowledge", "POST /incidents/{}/resolve",
                    "POST /incidents/acknowledge", "POST /incidents/resolve",
                    "PUT /incidents/{}/assignee", "POST /incidents/{}/notes",
                ]),
            new("an incident to the tenant's notification channels again, which pages people",
                ["POST /incidents/{}/renotify"]),
            new("a shift's handover note, which whoever is on next acts on", ["PUT /on-call/shifts/{}/handover"]),
        ]),

        // ⚠️ All of it decides who is woken: a rota out of service or a shift taken off leaves
        // hours with nobody paged.
        [IncidentsManage] = new("Add, change, take out of service and delete", [
            new("on-call schedules, including taking one out of service so nobody on it is paged",
                ["POST /on-call/schedules", "PUT /on-call/schedules/{}", "DELETE /on-call/schedules/{}"]),
            new("shifts on the rota, naming subconsultants from the §18 register",
                ["POST /on-call/schedules/{}/shifts", "DELETE /on-call/shifts/{}"]),
        ]),

        [AlertsRead] = new("Read", [
            new("maintenance windows", ["GET /maintenance-windows"]),
            new("the alerts and silences a cluster's Alertmanager holds", ["GET /clusters/{}/alerts", "GET /clusters/{}/silences"]),
            // Names each rule's channel, never its configuration, which holds webhook addresses and tokens.
            new("alert routing rules, and which one would catch a given alert",
                ["GET /alert-routing-rules", "GET /alert-routing-rules/{}", "GET /alert-routing-rules/match"]),
            new("telemetry alert rules", ["GET /telemetry-alert-rules", "GET /telemetry-alert-rules/{}"]),
            // What each channel is and how it sends, never its address, token or signing secret.
            new("notification channels and their latest deliveries",
                ["GET /notification-channels", "GET /notification-channels/{}"]),
            // The host, port and username, the directory and client id; never the password or client secret.
            new("the tenant's mail server and Microsoft Graph registration", ["GET /notification-providers"]),
        ]),

        // ⚠️ Both decide what nobody will be told about, and deleting a past window counts its
        // downtime against the agreement again.
        [AlertsWrite] = new("Schedule, add, change, switch on or off and delete", [
            new("maintenance windows, which quiet a cluster's alerts and keep its downtime out of availability",
                ["POST /maintenance-windows", "DELETE /maintenance-windows/{}"]),
            new("silences on a cluster's Alertmanager, which keep alerts from reaching anyone for up to a week, and ending one early",
                ["POST /clusters/{}/silences", "DELETE /clusters/{}/silences/{}"]),
            // A routing rule can drop alerts before they become incidents, or send them all to one channel.
            new("alert routing rules, which decide which channel hears of an alert and which alerts are dropped",
                ["POST /alert-routing-rules", "PUT /alert-routing-rules/{}", "DELETE /alert-routing-rules/{}"]),
            new("telemetry alert rules, which raise incidents from EntKube's own logs, traces and browser data",
                ["POST /telemetry-alert-rules", "PUT /telemetry-alert-rules/{}", "PUT /telemetry-alert-rules/{}/enabled",
                    "DELETE /telemetry-alert-rules/{}"]),
            // Off, the routing rules that send to it are passed over and what they catch goes to every channel.
            new("notification channels, switched on or off", ["PUT /notification-channels/{}/enabled"]),
            new("a test message through a notification channel, which reaches whoever reads it",
                ["POST /notification-channels/{}/test"]),
            // Saving one stores its password or client secret; switching it off sends e-mail through
            // the installation's mail server, or nowhere, and stops Teams posts through Graph.
            new("the tenant's mail server and Microsoft Graph registration, which every e-mail and Graph-posted Teams channel sends through",
                ["PUT /notification-providers/smtp", "PUT /notification-providers/teams-graph"]),
            new("a test of either: one real e-mail to a given recipient, or a token asked of Entra ID",
                ["POST /notification-providers/smtp/test", "POST /notification-providers/teams-graph/test"]),
        ]),

        [AlertsManage] = new("Add and delete", [
            new("notification channels, storing where each sends — its webhook address, token or signing secret",
                ["POST /notification-channels"]),
            new("notification channels, and the routing rules that send to each", ["DELETE /notification-channels/{}"]),
            new("the tenant's mail server and Microsoft Graph registration, with their saved password and client secret",
                ["DELETE /notification-providers/smtp", "DELETE /notification-providers/teams-graph"]),
        ]),

        [LogsRead] = new("Read", [
            new("the contents of application logs, through log queries", ["GET /logs/query"]),
        ]),

        [OpsRead] = new("Read", [
            new("advisor findings", ["GET /advisor/findings"]),
            new("incidents, and the alerting figures over a window", ["GET /incidents", "GET /incidents/stats"]),
            // Carries what anonymous visitors wrote and any address they typed.
            new("in-app feedback, including messages and contact addresses", ["GET /feedback"]),
            new("synthetic checks and their uptime", ["GET /synthetic-checks"]),
            new("service level objectives and their error budgets", ["GET /slos"]),
            // Carries a sample of the log line, so this scope does reach log text for error lines.
            new("error issues, including a sample of each error's message", ["GET /error-issues"]),
            // customerId and customer per deployment, beside achieved availability and breach
            // state — the figure a support agreement is invoiced against.
            new("per-customer SLA attainment and error budgets", ["GET /error-budgets"]),
            new("available component upgrades", ["GET /upgrades"]),
            new("configuration drift", ["GET /drift"]),
            new("vulnerability and supply-chain reports", ["GET /supply-chain"]),
            // /cost and /cost/history carry customerId and customer names; /cost/history groups
            // BY CUSTOMER by default. This is the cloud bill, attributed.
            new("cost reports, including per-customer and per-environment attribution",
                ["GET /cost", "GET /cost/history", "GET /cost/months"]),
            new("rollout history", ["GET /rollouts"]),
            new("disaster-recovery readiness", ["GET /disaster-recovery"]),
        ]),

        [OpsWrite] = new("Acknowledge", [
            new("advisor findings", ["POST /advisor/findings/{}/acknowledge"]),
        ]),

        [ConfigRead] = new("Read", [
            new("the cluster price sheets", ["GET /cost-rates", "GET /cost-rates/{}"]),
        ]),

        // Same resource and same label as config:read — only the verb differs, which is why the
        // verb is asserted against the methods rather than left as prose.
        [ConfigWrite] = new("Change", [
            new("the cluster price sheets", ["PUT /cost-rates/{}", "DELETE /cost-rates/{}"]),
        ]),

        // ⚠️ Says what is in a ticket, because that is the privilege: customers' own words, which
        // for this agreement include patient data. Minting a token for "the ticket list" must not
        // read as minting one for titles only.
        [TicketsRead] = new("Read", [
            new("support tickets, including customers' correspondence and internal notes, which may contain personal and patient data",
                ["GET /tickets", "GET /tickets/search", "GET /tickets/{}"]),
        ]),

        [TicketsWrite] = new("Change", [
            new("support tickets' tags, links, reminders and notes, merge duplicates, and write notes the customer can see",
                [
                    "POST /tickets/{}/tags", "DELETE /tickets/{}/tags/{}",
                    "POST /tickets/{}/links", "DELETE /tickets/{}/links/{}",
                    "POST /tickets/{}/merge",
                    "PUT /tickets/{}/reminder", "DELETE /tickets/{}/reminder",
                    "POST /tickets/{}/notes",
                ]),
        ]),

        // ⚠️ This scope is NOT confined to the token's tenant, and it is the one grant on this
        // form which is not. ScimUserService queries db.ApplicationUsers with no tenant
        // predicate and no SCIM method accepts a tenant id, because ApplicationUser has no
        // tenant column at all — tenancy lives in TenantMembership. So a token minted here can
        // read, rename, disable and delete users of every other tenant, platform administrators
        // among them. See docs/api-scope-coverage.md; whether that reach is intended is an open
        // question for the product owner, but the label has to say so either way.
        [ScimProvision] = new("Read, create, rename, disable and delete", [
            new("every user account in this installation, including users of other tenants",
                [
                    "GET /Users", "GET /Users/{}", "POST /Users",
                    "PUT /Users/{}", "PATCH /Users/{}", "DELETE /Users/{}",
                ]),
            new("SCIM's discovery document", ["GET /ServiceProviderConfig"]),
        ]),
    };

    /// <summary>What the scope grants, or null for a scope this build does not know.</summary>
    public static ApiScopeGrant? Grant(string scope) =>
        Grants.TryGetValue(scope, out ApiScopeGrant? grant) ? grant : null;

    /// <summary>
    /// The sentence shown beside the scope's checkbox in the token-creation UI, rendered from
    /// <see cref="Grant"/> rather than written out.
    /// </summary>
    public static string Describe(string scope) => Grant(scope)?.Describe() ?? scope;

    /// <summary>True when the scope is one this build understands.</summary>
    public static bool IsKnown(string scope) => All.Contains(scope);

    /// <summary>
    /// Parses a stored scope string. Unknown scopes are dropped rather than kept:
    /// a scope this build does not understand cannot be enforced, so treating it as
    /// held would grant access no check governs.
    /// </summary>
    public static HashSet<string> Parse(string? scopes) =>
        scopes is null
            ? []
            : [.. scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .Where(IsKnown)];

    public static string Serialize(IEnumerable<string> scopes) =>
        string.Join(' ', scopes.Where(IsKnown).Distinct().OrderBy(s => Array.IndexOf(AllScopes, s)));
}
