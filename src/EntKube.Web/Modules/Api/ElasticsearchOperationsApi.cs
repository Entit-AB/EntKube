using System.Text.RegularExpressions;
using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Data services' implementation of <see cref="IElasticsearchOperations"/>: the Search tab's
/// Elasticsearch clusters, their users and the apps bound to them, for a caller that has no page.
///
/// <para>The story: an agent asks for something done to a search cluster. First we make sure
/// everything it names belongs to the tenant: the cluster, the Kubernetes cluster under it, the user,
/// the deployment. A user is reached only through its own cluster, and a binding only through its own
/// deployment. Anything else is "not found", exactly as another tenant's would be.</para>
///
/// <para>Then we check the request the way the tab's form does, because
/// <see cref="ElasticsearchService"/> trusts its form, and more strictly where a value is written into a
/// manifest or a Job's script: a name, a version, a quantity, a storage class or an index pattern that
/// could leave its line would rewrite what it is in. Then what would clash: a name taken, no operator
/// to run it, not enough room on the Kubernetes cluster, no way in, a user apps still connect as, a
/// Secret another binding writes. Only then does the service act, and if it refuses, the refusal comes
/// back with its reason.</para>
///
/// <para>Nothing here hands out a password. The <c>elastic</c> superuser's and each user's stay in
/// Secrets in the cluster's namespace; the answer names the Secrets.</para>
/// </summary>
public sealed partial class ElasticsearchOperationsApi(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    ElasticsearchService elastic,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Fleet.IFleetApi fleet,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.Delivery.IDeliveryApi delivery) : IElasticsearchOperations
{
    /// <summary>
    /// The longest name a cluster may have. ECK appends the node set and an ordinal to it, and
    /// Kubernetes caps the result at 63; <see cref="ElasticsearchService.ValidateTopology"/> says so too.
    /// </summary>
    private const int MaxClusterNameLength = 36;

    /// <summary>Most master-eligible nodes anyone runs; more only slows every election.</summary>
    private const int MaxMasters = 9;

    /// <summary>The most nodes one data or ingest tier is given here, which is a lot of Elasticsearch.</summary>
    private const int MaxTierNodes = 50;

    private const int MaxKibanas = 10;

    /// <summary>An index pattern goes into a role's JSON inside the user's Job, so it is held to one line of plain text.</summary>
    private const int MaxIndexPatternLength = 255;

    // ── Reading ──

    public async Task<IReadOnlyList<ElasticsearchClusterView>> ListClustersAsync(
        Guid tenantId, Guid? environmentId, CancellationToken ct = default)
    {
        // The Kubernetes clusters belong to Fleet. We ask Fleet once, for the tenant, for their names
        // and environments, and filter by environment using Fleet's answer.
        Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes = await KubernetesClustersAsync(tenantId, ct);
        Counts counts = await CountsAsync(tenantId, ct);

        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<ElasticsearchCluster> stored = await db.ElasticsearchClusters.AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);

        return [.. stored
            .Where(c => environmentId is null
                || (kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k) && k.EnvironmentId == environmentId))
            .Select(c => View(c, kubernetes, counts))];
    }

    public async Task<ElasticsearchClusterDetailView?> GetClusterAsync(
        Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct = default)
    {
        ElasticsearchCluster? stored = await FindClusterAsync(tenantId, elasticsearchClusterId, ct);

        if (stored is null)
        {
            return null;
        }

        // What EntKube recorded: the cluster, its users, and the apps bound to it.
        ElasticsearchClusterView view = await ViewOfAsync(tenantId, stored, ct);
        IReadOnlyList<ElasticsearchUserView> users = await UsersAsync(tenantId, stored.Id, ct);
        IReadOnlyList<ElasticsearchBindingView> bindings = await BindingsAsync(tenantId, b => b.ElasticsearchClusterId == stored.Id, ct);
        string? kibanaEndpoint = stored.KibanaEnabled ? stored.KibanaEndpoint : null;

        // The live half needs a way into the cluster. Without one we say so, rather than let "did not
        // answer" stand for every reason there is.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new ElasticsearchClusterDetailView(view, stored.HttpEndpoint, kibanaEndpoint, users, bindings, null,
                "EntKube has no stored kubeconfig for the Kubernetes cluster this runs on, so its live state cannot be read.");
        }

        // What the operator says of the cluster and its pods, as the tab shows it.
        ElasticsearchClusterDetail? live = await elastic.GetClusterDetailAsync(tenantId, elasticsearchClusterId, ct);

        if (live is null || live.Phase == "Unable to reach cluster")
        {
            return new ElasticsearchClusterDetailView(view, stored.HttpEndpoint, kibanaEndpoint, users, bindings, null,
                "The Kubernetes cluster did not answer, so the live state could not be read.");
        }

        return new ElasticsearchClusterDetailView(view, stored.HttpEndpoint, kibanaEndpoint, users, bindings,
            new ElasticsearchLiveState(live.Ready, live.Health, live.Phase, live.AvailableNodes,
                live.Pods.Count(p => p.Ready), live.Pods.Count, live.KibanaHealth),
            null);
    }

    public async Task<IReadOnlyList<ElasticsearchUserView>?> ListUsersAsync(
        Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct = default)
    {
        if (await FindClusterAsync(tenantId, elasticsearchClusterId, ct) is null)
        {
            return null;
        }

        return await UsersAsync(tenantId, elasticsearchClusterId, ct);
    }

    public async Task<IReadOnlyList<ElasticsearchBindingView>?> ListBindingsAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return null;
        }

        return await BindingsAsync(tenantId, b => b.AppDeploymentId == deploymentId, ct);
    }

    // ── Creating and deleting a cluster ──

    public async Task<ElasticsearchChange<ElasticsearchClusterView>> CreateClusterAsync(
        Guid tenantId, NewElasticsearchCluster request, CancellationToken ct = default)
    {
        // Where it is to run must belong to the tenant.
        if (await fleet.GetClusterAsync(tenantId, request.KubernetesClusterId, ct) is null)
        {
            return ElasticsearchChange<ElasticsearchClusterView>.NotFound;
        }

        // What the form would have offered, with the form's defaults where nothing was said. The
        // entity's own initial values are the form's, so a fresh one is the starting point.
        ElasticsearchCluster planned = new()
        {
            TenantId = tenantId,
            KubernetesClusterId = request.KubernetesClusterId,
            Name = (request.Name ?? "").Trim(),
            Namespace = string.IsNullOrWhiteSpace(request.Namespace) ? "search" : request.Namespace.Trim(),
        };

        if (!string.IsNullOrWhiteSpace(request.Version))
        {
            planned.Version = request.Version.Trim();
        }

        planned.StorageClass = string.IsNullOrWhiteSpace(request.StorageClass) ? null : request.StorageClass.Trim();
        planned.AllowMmap = request.AllowMmap ?? true;
        planned.ZoneAware = request.ZoneAware ?? false;

        // Each tier takes what was asked for and keeps the form's default for the rest.
        (planned.MasterCount, planned.MasterCpuRequest, planned.MasterMemory, planned.MasterStorageSize) =
            Tier(request.Master, planned.MasterCount, planned.MasterCpuRequest, planned.MasterMemory, planned.MasterStorageSize);
        (planned.HotCount, planned.HotCpuRequest, planned.HotMemory, planned.HotStorageSize) =
            Tier(request.Hot, planned.HotCount, planned.HotCpuRequest, planned.HotMemory, planned.HotStorageSize);
        (planned.WarmCount, planned.WarmCpuRequest, planned.WarmMemory, planned.WarmStorageSize) =
            Tier(request.Warm, planned.WarmCount, planned.WarmCpuRequest, planned.WarmMemory, planned.WarmStorageSize);
        (planned.ColdCount, planned.ColdCpuRequest, planned.ColdMemory, planned.ColdStorageSize) =
            Tier(request.Cold, planned.ColdCount, planned.ColdCpuRequest, planned.ColdMemory, planned.ColdStorageSize);
        (planned.IngestCount, planned.IngestCpuRequest, planned.IngestMemory, planned.IngestStorageSize) =
            Tier(request.Ingest, planned.IngestCount, planned.IngestCpuRequest, planned.IngestMemory, planned.IngestStorageSize);

        if (request.Kibana is { } kibana)
        {
            planned.KibanaEnabled = kibana.Enabled ?? planned.KibanaEnabled;
            planned.KibanaCount = kibana.Count ?? planned.KibanaCount;
            planned.KibanaCpuRequest = string.IsNullOrWhiteSpace(kibana.Cpu) ? planned.KibanaCpuRequest : kibana.Cpu.Trim();
            planned.KibanaMemory = string.IsNullOrWhiteSpace(kibana.Memory) ? planned.KibanaMemory : kibana.Memory.Trim();
        }

        // Each of these is written into the Elasticsearch or Kibana manifest line by line, so a value
        // that is not exactly what it claims to be could add lines of its own. Then the shape itself,
        // as the page refuses it: an even quorum, warm data with no hot tier, a node below 1Gi.
        string? wrong = WhyNotWritable(planned);

        if (wrong is null)
        {
            try
            {
                ElasticsearchService.ValidateTopology(planned);
            }
            catch (InvalidOperationException refused)
            {
                wrong = refused.Message;
            }
        }

        if (wrong is not null)
        {
            return new ElasticsearchChange<ElasticsearchClusterView>(ElasticsearchOutcome.Invalid, wrong, null);
        }

        if (await NameTakenAsync(planned.KubernetesClusterId, planned.Namespace, planned.Name, ct) is { } taken)
        {
            return new ElasticsearchChange<ElasticsearchClusterView>(ElasticsearchOutcome.Refused, taken, null);
        }

        // The ECK operator runs the cluster; without it the manifest would not even be accepted.
        // Asked of this Kubernetes cluster, under the names the tab accepts it by.
        bool operatorInstalled = (await catalog.GetComponentsForClusterAsync(tenantId, request.KubernetesClusterId, ct))
            .Any(c => c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed
                && (c.Name == "eck-operator" || c.ReleaseName == "elastic-operator" || (c.HelmChartName ?? "") == "eck-operator"));

        if (!operatorInstalled)
        {
            return new ElasticsearchChange<ElasticsearchClusterView>(ElasticsearchOutcome.Refused,
                "The ECK operator is not installed on this Kubernetes cluster. Install the 'eck-operator' component first.",
                null);
        }

        // Will it fit? The page asks before it creates, and so do we, so that "not enough room" comes
        // back as a clash the caller can act on (a smaller topology, or acknowledgeCapacity when the
        // cluster is about to grow) rather than as pods that stay Pending.
        if (!request.AcknowledgeCapacity)
        {
            ElasticsearchCapacityCheck room = await elastic.CheckCapacityAsync(tenantId, planned.KubernetesClusterId, planned, null, ct);

            if (!room.Fits)
            {
                return new ElasticsearchChange<ElasticsearchClusterView>(ElasticsearchOutcome.Refused,
                    "The Kubernetes cluster has not the room for this topology:\n- " + string.Join("\n- ", room.Blocking)
                    + "\nAsk for less, or send acknowledgeCapacity: true when the cluster is about to grow.",
                    null);
            }
        }

        // The service asks for a way into the cluster before it records anything, and answers with
        // the record — Failed, with the reason, when applying the manifests did not go through.
        // Capacity has been asked above, or acknowledged by the caller.
        return await AttemptAsync(async () =>
        {
            ElasticsearchCluster made = await elastic.CreateClusterAsync(tenantId, planned, acknowledgeCapacity: true, ct);
            return await ViewOfAsync(tenantId, made, ct);
        });
    }

    public async Task<ElasticsearchChange> DeleteClusterAsync(
        Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct = default)
    {
        ElasticsearchCluster? stored = await FindClusterAsync(tenantId, elasticsearchClusterId, ct);

        if (stored is null)
        {
            return ElasticsearchChange.NotFound;
        }

        // Without a way into the Kubernetes cluster the service changes nothing and says so; asked
        // here first, a delete that could never start is a clash, not a failure.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new ElasticsearchChange(ElasticsearchOutcome.Refused,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {stored.Name} runs on, so it cannot delete it there. Nothing was changed.");
        }

        return await AttemptAsync(() => elastic.DeleteClusterAsync(tenantId, elasticsearchClusterId, ct));
    }

    // ── Users ──

    public async Task<ElasticsearchChange<ElasticsearchUserView>> CreateUserAsync(
        Guid tenantId, Guid elasticsearchClusterId, NewElasticsearchUser request, CancellationToken ct = default)
    {
        ElasticsearchCluster? cluster = await FindClusterAsync(tenantId, elasticsearchClusterId, ct);

        if (cluster is null)
        {
            return ElasticsearchChange<ElasticsearchUserView>.NotFound;
        }

        // The username names a Secret and a file in the user's Job; the access is what the form offers.
        string username = (request.Username ?? "").Trim();

        string? wrongAccess = WhyNotAccess(request.IndexPattern, request.Access, request.KibanaAccess, request.KibanaSpaceId,
            out string indexPattern, out ElasticsearchAccess access, out ElasticsearchKibanaAccess kibanaAccess, out string? spaceId);
        string? wrong = WhyNotAUsername(username) ?? wrongAccess;

        if (wrong is not null)
        {
            return new ElasticsearchChange<ElasticsearchUserView>(ElasticsearchOutcome.Invalid, wrong, null);
        }

        // A name that is someone else's: one of Elasticsearch's own users, EntKube's exporter's, or
        // another user's on this cluster.
        string? taken = ElasticsearchService.UsernameTakenBySomeoneElse(cluster, username);

        if (taken is null && (await UsersAsync(tenantId, cluster.Id, ct)).Any(u => u.Username == username))
        {
            taken = $"There is already a user named '{username}' on {cluster.Name}.";
        }

        if (taken is not null)
        {
            return new ElasticsearchChange<ElasticsearchUserView>(ElasticsearchOutcome.Refused, taken, null);
        }

        // The service needs a way in before it writes anything, and records the user even when its Job
        // did not go through, with the reason, so it can be applied again.
        return await AttemptAsync(async () =>
        {
            ElasticsearchUser made = await elastic.CreateUserAsync(
                tenantId, cluster.Id, username, indexPattern, access, kibanaAccess, spaceId, ct);

            return View(made);
        });
    }

    public async Task<ElasticsearchChange<ElasticsearchUserView>> SetUserAccessAsync(
        Guid tenantId, Guid elasticsearchClusterId, Guid userId, ElasticsearchUserAccess request, CancellationToken ct = default)
    {
        if (await FindUserAsync(tenantId, elasticsearchClusterId, userId, ct) is null)
        {
            return ElasticsearchChange<ElasticsearchUserView>.NotFound;
        }

        string? wrong = WhyNotAccess(request.IndexPattern, request.Access, request.KibanaAccess, request.KibanaSpaceId,
            out string indexPattern, out ElasticsearchAccess access, out ElasticsearchKibanaAccess kibanaAccess, out string? spaceId);

        if (wrong is not null)
        {
            return new ElasticsearchChange<ElasticsearchUserView>(ElasticsearchOutcome.Invalid, wrong, null);
        }

        // The service keeps the old access when Elasticsearch did not take the new one.
        return await AttemptAsync(async () =>
        {
            await elastic.UpdateUserAccessAsync(tenantId, userId, indexPattern, access, kibanaAccess, spaceId, ct);
            return View((await FindUserAsync(tenantId, elasticsearchClusterId, userId, ct))!);
        });
    }

    public async Task<ElasticsearchChange> ApplyUserAsync(
        Guid tenantId, Guid elasticsearchClusterId, Guid userId, CancellationToken ct = default)
    {
        if (await FindUserAsync(tenantId, elasticsearchClusterId, userId, ct) is null)
        {
            return ElasticsearchChange.NotFound;
        }

        return await AttemptAsync(() => elastic.ApplyUserAsync(tenantId, userId, ct));
    }

    public async Task<ElasticsearchChange> DeleteUserAsync(
        Guid tenantId, Guid elasticsearchClusterId, Guid userId, CancellationToken ct = default)
    {
        ElasticsearchUser? user = await FindUserAsync(tenantId, elasticsearchClusterId, userId, ct);

        if (user is null)
        {
            return ElasticsearchChange.NotFound;
        }

        // Apps connecting as it would be left holding a password that quietly stops working.
        int bound = await BoundToUserAsync(userId, ct);

        if (bound > 0)
        {
            return new ElasticsearchChange(ElasticsearchOutcome.Refused,
                $"{bound} app binding(s) still connect as '{user.Username}'. Unbind them first: deleting the user "
                + "would leave them with credentials that quietly stop working.");
        }

        // The service keeps the user when Elasticsearch could not take it off.
        return await AttemptAsync(() => elastic.DeleteUserAsync(tenantId, userId, ct));
    }

    // ── Bindings ──

    public async Task<ElasticsearchChange<ElasticsearchBindingView>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, NewElasticsearchBinding request, CancellationToken ct = default)
    {
        // Every end must be the tenant's: the deployment the credentials go to, the cluster, and a user
        // on that very cluster.
        EntKube.Contracts.Delivery.DeploymentSummary? deployment = await delivery.GetDeploymentAsync(tenantId, deploymentId, ct);
        ElasticsearchCluster? cluster = await FindClusterAsync(tenantId, request.ElasticsearchClusterId, ct);

        if (deployment is null || cluster is null
            || await FindUserAsync(tenantId, cluster.Id, request.UserId, ct) is null)
        {
            return ElasticsearchChange<ElasticsearchBindingView>.NotFound;
        }

        // The Secret must be one Kubernetes takes.
        string secret = string.IsNullOrWhiteSpace(request.SecretName) ? "elasticsearch" : request.SecretName.Trim();

        if (!(secret.Length <= 253 && DnsSubdomain().IsMatch(secret)))
        {
            return new ElasticsearchChange<ElasticsearchBindingView>(ElasticsearchOutcome.Invalid,
                "secretName is a Kubernetes Secret name: lower-case letters, digits, '-' and '.', starting and ending with a letter or digit.",
                null);
        }

        // Two bindings of one deployment writing one Secret would overwrite each other's
        // ELASTICSEARCH_* keys, and unbinding one would take the other's away.
        bool secretTaken = (await BindingsAsync(tenantId, b => b.AppDeploymentId == deploymentId, ct))
            .Any(b => b.SecretName == secret);

        if (secretTaken)
        {
            return new ElasticsearchChange<ElasticsearchBindingView>(ElasticsearchOutcome.Refused,
                $"Another Elasticsearch binding of this deployment already writes the Secret '{secret}'. Give this one a Secret of its own.",
                null);
        }

        // The service checks both Kubernetes clusters can be reached before it records anything.
        return await AttemptAsync(async () =>
        {
            ElasticsearchBinding made = await elastic.CreateBindingAsync(
                tenantId, cluster.Id, deploymentId, request.UserId, secret, ct);

            return (await BindingsAsync(tenantId, b => b.Id == made.Id, ct)).Single();
        });
    }

    public async Task<ElasticsearchChange> RemoveBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return ElasticsearchChange.NotFound;
        }

        // The service takes the keys out of the app's Secret first, and keeps the binding when it cannot.
        return await AttemptAsync(() => elastic.DeleteBindingAsync(tenantId, bindingId, ct));
    }

    public async Task<ElasticsearchChange> SyncBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return ElasticsearchChange.NotFound;
        }

        return await AttemptAsync(() => elastic.SyncBindingAsync(tenantId, bindingId, ct));
    }

    // ── What every request asks first ──

    private async Task<ElasticsearchCluster?> FindClusterAsync(Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.ElasticsearchClusters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == elasticsearchClusterId && c.TenantId == tenantId, ct);
    }

    /// <summary>
    /// A user of this tenant's, reached through the cluster it is on; null for any other, so a user
    /// cannot be reached through a cluster it is not on.
    /// </summary>
    private async Task<ElasticsearchUser?> FindUserAsync(Guid tenantId, Guid elasticsearchClusterId, Guid userId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.ElasticsearchUsers.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId && u.ElasticsearchClusterId == elasticsearchClusterId
                && u.TenantId == tenantId && u.ElasticsearchCluster.TenantId == tenantId, ct);
    }

    /// <summary>
    /// A binding of this tenant's, reached through the deployment it belongs to, on a cluster and as a
    /// user of the tenant's own; null for any other.
    /// </summary>
    private async Task<ElasticsearchBinding?> FindBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.ElasticsearchBindings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.AppDeploymentId == deploymentId
                && b.TenantId == tenantId && b.ElasticsearchCluster.TenantId == tenantId
                && b.ElasticsearchUser.TenantId == tenantId, ct);
    }

    private async Task<IReadOnlyList<ElasticsearchUserView>> UsersAsync(Guid tenantId, Guid elasticsearchClusterId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<ElasticsearchUser> users = await db.ElasticsearchUsers.AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.ElasticsearchClusterId == elasticsearchClusterId)
            .OrderBy(u => u.Username)
            .ToListAsync(ct);

        return [.. users.Select(View)];
    }

    /// <summary>
    /// The tenant's bindings that match, each to a cluster and a user of the tenant's own: a row that
    /// joins one of its deployments to anyone else's cluster is left out.
    /// </summary>
    private async Task<IReadOnlyList<ElasticsearchBindingView>> BindingsAsync(
        Guid tenantId, System.Linq.Expressions.Expression<Func<ElasticsearchBinding, bool>> which, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<ElasticsearchBinding> bindings = await db.ElasticsearchBindings.AsNoTracking()
            .Include(b => b.ElasticsearchCluster)
            .Include(b => b.ElasticsearchUser)
            .Include(b => b.AppDeployment)
            .Where(b => b.TenantId == tenantId && b.ElasticsearchCluster.TenantId == tenantId
                && b.ElasticsearchUser.TenantId == tenantId)
            .Where(which)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);

        return [.. bindings.Select(View)];
    }

    private async Task<int> BoundToUserAsync(Guid userId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.ElasticsearchBindings.CountAsync(b => b.ElasticsearchUserId == userId, ct);
    }

    /// <summary>A cluster already of that name in that namespace, said as a refusal; null when free.</summary>
    private async Task<string?> NameTakenAsync(Guid kubernetesClusterId, string ns, string name, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        bool taken = await db.ElasticsearchClusters.AnyAsync(
            c => c.KubernetesClusterId == kubernetesClusterId && c.Namespace == ns && c.Name == name, ct);

        return taken ? $"There is already an Elasticsearch cluster named '{name}' in namespace '{ns}' on that Kubernetes cluster." : null;
    }

    private async Task<Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary>> KubernetesClustersAsync(Guid tenantId, CancellationToken ct)
        => (await fleet.GetClustersAsync(tenantId, ct)).ToDictionary(c => c.Id);

    /// <summary>How many users and bindings each of the tenant's clusters has.</summary>
    private sealed record Counts(Dictionary<Guid, int> Users, Dictionary<Guid, int> Bindings);

    private async Task<Counts> CountsAsync(Guid tenantId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        Dictionary<Guid, int> users = await db.ElasticsearchUsers.AsNoTracking()
            .Where(u => u.TenantId == tenantId)
            .GroupBy(u => u.ElasticsearchClusterId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

        Dictionary<Guid, int> bindings = await db.ElasticsearchBindings.AsNoTracking()
            .Where(b => b.TenantId == tenantId)
            .GroupBy(b => b.ElasticsearchClusterId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

        return new Counts(users, bindings);
    }

    private async Task<ElasticsearchClusterView> ViewOfAsync(Guid tenantId, ElasticsearchCluster cluster, CancellationToken ct)
        => View(cluster, await KubernetesClustersAsync(tenantId, ct), await CountsAsync(tenantId, ct));

    /// <summary>
    /// The service's answer, or its refusal. It says no by throwing <see cref="InvalidOperationException"/>
    /// with the reason (no kubeconfig, a Job Elasticsearch failed, keys that could not be taken out of
    /// an app's Secret), and by then every check of ours has passed, so the reason is the caller's to read.
    /// </summary>
    private static async Task<ElasticsearchChange<T>> AttemptAsync<T>(Func<Task<T>> act) where T : class
    {
        try
        {
            return new ElasticsearchChange<T>(ElasticsearchOutcome.Done, null, await act());
        }
        catch (InvalidOperationException refused)
        {
            return new ElasticsearchChange<T>(ElasticsearchOutcome.Failed, refused.Message, null);
        }
    }

    private static async Task<ElasticsearchChange> AttemptAsync(Func<Task> act)
    {
        try
        {
            await act();
            return ElasticsearchChange.Done;
        }
        catch (InvalidOperationException refused)
        {
            return new ElasticsearchChange(ElasticsearchOutcome.Failed, refused.Message);
        }
    }

    // ── Names, versions, quantities and access ──

    /// <summary>A tier as asked for, with the form's default for whatever was left out.</summary>
    private static (int Count, string Cpu, string Memory, string Storage) Tier(
        NewElasticsearchTier? asked, int count, string cpu, string memory, string storage)
        => asked is null
            ? (count, cpu, memory, storage)
            : (asked.Count ?? count,
                string.IsNullOrWhiteSpace(asked.Cpu) ? cpu : asked.Cpu.Trim(),
                string.IsNullOrWhiteSpace(asked.Memory) ? memory : asked.Memory.Trim(),
                string.IsNullOrWhiteSpace(asked.Storage) ? storage : asked.Storage.Trim());

    /// <summary>
    /// Why a planned cluster could not be written into its manifests as it is; null when it can. The
    /// name becomes StatefulSets and Services, the version the image tag, each quantity a resource or a
    /// volume claim, and the storage class the claims' class.
    /// </summary>
    private static string? WhyNotWritable(ElasticsearchCluster c)
    {
        if (!(c.Name.Length is > 0 and <= MaxClusterNameLength && ServiceLabel().IsMatch(c.Name)))
        {
            return "name is lower-case letters, digits and '-', starting with a letter and ending with a letter or digit, "
                + $"at most {MaxClusterNameLength} characters, so the StatefulSets ECK names after it fit.";
        }

        if (!(c.Namespace.Length <= 63 && NamespaceLabel().IsMatch(c.Namespace)))
        {
            return "namespace is lower-case letters, digits and '-', starting and ending with a letter or digit, at most 63 characters.";
        }

        if (!ElasticsearchVersion().IsMatch(c.Version))
        {
            return "version is an Elasticsearch 8 or 9 version, such as 9.5.0.";
        }

        if (c.StorageClass is { } storageClass && !(storageClass.Length <= 253 && DnsSubdomain().IsMatch(storageClass)))
        {
            return "storageClass is a StorageClass name: lower-case letters, digits, '-' and '.'.";
        }

        // How many of each: the master quorum's ceiling, then the data, ingest and Kibana tiers'.
        if (c.MasterCount is < 1 or > MaxMasters)
        {
            return $"master.count is 1 to {MaxMasters}.";
        }

        foreach ((string tier, int count) in new[] { ("hot", c.HotCount), ("warm", c.WarmCount), ("cold", c.ColdCount), ("ingest", c.IngestCount) })
        {
            if (count is < 0 or > MaxTierNodes)
            {
                return $"{tier}.count is 0 to {MaxTierNodes}.";
            }
        }

        if (c.KibanaCount is < 0 or > MaxKibanas)
        {
            return $"kibana.count is 0 to {MaxKibanas}.";
        }

        // Every quantity, each in its own shape: CPU in cores or millicores, memory and storage in bytes.
        (string Field, string Value)[] cpus =
        [
            ("master.cpu", c.MasterCpuRequest), ("hot.cpu", c.HotCpuRequest), ("warm.cpu", c.WarmCpuRequest),
            ("cold.cpu", c.ColdCpuRequest), ("ingest.cpu", c.IngestCpuRequest), ("kibana.cpu", c.KibanaCpuRequest),
        ];

        foreach ((string field, string value) in cpus)
        {
            if (!CpuQuantity().IsMatch(value))
            {
                return $"{field} '{value}' is not a CPU quantity. Use cores or millicores, such as 1 or 500m.";
            }
        }

        (string Field, string Value)[] sizes =
        [
            ("master.memory", c.MasterMemory), ("master.storage", c.MasterStorageSize),
            ("hot.memory", c.HotMemory), ("hot.storage", c.HotStorageSize),
            ("warm.memory", c.WarmMemory), ("warm.storage", c.WarmStorageSize),
            ("cold.memory", c.ColdMemory), ("cold.storage", c.ColdStorageSize),
            ("ingest.memory", c.IngestMemory), ("ingest.storage", c.IngestStorageSize),
            ("kibana.memory", c.KibanaMemory),
        ];

        foreach ((string field, string value) in sizes)
        {
            if (!ByteQuantity().IsMatch(value))
            {
                return $"{field} '{value}' is not a size. Use a Kubernetes quantity such as 4Gi or 100Gi.";
            }
        }

        return null;
    }

    /// <summary>
    /// The username names a Secret and a file in the user's Job, so it is held to a DNS label,
    /// lower-case, as the page holds it.
    /// </summary>
    private static string? WhyNotAUsername(string username)
        => username.Length is > 0 and <= 63 && NamespaceLabel().IsMatch(username)
            ? null
            : "username is lower-case letters, digits and '-', starting and ending with a letter or digit, at most 63 characters; it also names a Kubernetes Secret.";

    /// <summary>
    /// Why an access as asked for is not one the form would send; null when it is, with what it means.
    /// The index pattern and the Kibana space go into the role's JSON inside the user's Job, so they are
    /// held to one line without quotes, backslashes or blanks.
    /// </summary>
    private static string? WhyNotAccess(
        string? indexPatternAsked, string? accessAsked, string? kibanaAccessAsked, string? kibanaSpaceAsked,
        out string indexPattern, out ElasticsearchAccess access, out ElasticsearchKibanaAccess kibanaAccess, out string? kibanaSpaceId)
    {
        indexPattern = (indexPatternAsked ?? "").Trim();
        access = ElasticsearchAccess.Viewer;
        kibanaAccess = ElasticsearchKibanaAccess.None;
        kibanaSpaceId = string.IsNullOrWhiteSpace(kibanaSpaceAsked) ? null : kibanaSpaceAsked.Trim();

        if (indexPattern.Length is 0 or > MaxIndexPatternLength
            || indexPattern.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '"' or '\\'))
        {
            return $"indexPattern is required: the indices the user may reach, such as shop-*, at most {MaxIndexPatternLength} characters, "
                + "without blanks, quotes or backslashes. A user with access to everything is the superuser this exists to avoid.";
        }

        // By name only, as the form sends them: Enum.TryParse would also take "1" or "Viewer, Writer".
        if (!Enum.GetNames<ElasticsearchAccess>().Contains(accessAsked))
        {
            return "access is Viewer, Writer or Manager.";
        }

        access = Enum.Parse<ElasticsearchAccess>(accessAsked!);

        if (kibanaAccessAsked is not null)
        {
            if (!Enum.GetNames<ElasticsearchKibanaAccess>().Contains(kibanaAccessAsked))
            {
                return "kibanaAccess is None, Read or All.";
            }

            kibanaAccess = Enum.Parse<ElasticsearchKibanaAccess>(kibanaAccessAsked);
        }

        if (kibanaSpaceId is not null && !KibanaSpace().IsMatch(kibanaSpaceId))
        {
            return "kibanaSpaceId is a Kibana space id: lower-case letters, digits, '_' and '-', at most 100 characters.";
        }

        return null;
    }

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex ServiceLabel();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex NamespaceLabel();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex DnsSubdomain();

    [GeneratedRegex(@"^(8|9)\.[0-9]{1,2}\.[0-9]{1,2}$")]
    private static partial Regex ElasticsearchVersion();

    [GeneratedRegex(@"^([0-9]{1,4}(\.[0-9]{1,3})?|[0-9]{1,6}m)$")]
    private static partial Regex CpuQuantity();

    [GeneratedRegex(@"^[0-9]{1,6}(Ki|Mi|Gi|Ti|Pi|k|M|G|T|P)?$")]
    private static partial Regex ByteQuantity();

    [GeneratedRegex("^[a-z0-9_-]{1,100}$")]
    private static partial Regex KibanaSpace();

    private static ElasticsearchTierView TierView(int count, string cpu, string memory, string storage)
        => new(count, cpu, memory, storage);

    private static ElasticsearchClusterView View(
        ElasticsearchCluster c, Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes, Counts counts)
    {
        kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k);

        return new ElasticsearchClusterView(
            c.Id, c.Name, c.Namespace,
            c.KubernetesClusterId, k?.Name ?? "", k?.EnvironmentId ?? Guid.Empty, k?.EnvironmentName ?? "",
            c.Version,
            TierView(c.MasterCount, c.MasterCpuRequest, c.MasterMemory, c.MasterStorageSize),
            TierView(c.HotCount, c.HotCpuRequest, c.HotMemory, c.HotStorageSize),
            TierView(c.WarmCount, c.WarmCpuRequest, c.WarmMemory, c.WarmStorageSize),
            TierView(c.ColdCount, c.ColdCpuRequest, c.ColdMemory, c.ColdStorageSize),
            TierView(c.IngestCount, c.IngestCpuRequest, c.IngestMemory, c.IngestStorageSize),
            c.StorageClass,
            new ElasticsearchKibanaView(c.KibanaEnabled, c.KibanaCount, c.KibanaCpuRequest, c.KibanaMemory),
            c.Status.ToString(), c.Health, c.LastError,
            counts.Users.GetValueOrDefault(c.Id), counts.Bindings.GetValueOrDefault(c.Id), c.CreatedAt);
    }

    /// <summary>A user as the tab shows it: its access and the Secret its password is in. Never the password.</summary>
    private static ElasticsearchUserView View(ElasticsearchUser u)
        => new(u.Id, u.ElasticsearchClusterId, u.Username, u.IndexPattern, u.Access.ToString(),
            u.KibanaAccess.ToString(), u.KibanaSpaceId, u.CredentialsSecretName,
            u.PasswordSetAt, u.LastAppliedAt, u.LastError, u.CreatedAt);

    private static ElasticsearchBindingView View(ElasticsearchBinding b)
        => new(b.Id, b.ElasticsearchClusterId, b.ElasticsearchCluster.Name, b.AppDeploymentId, b.AppDeployment.Name,
            b.ElasticsearchUserId, b.ElasticsearchUser.Username, b.KubernetesSecretName,
            b.SyncEnabled, b.LastSyncedAt, b.CreatedAt);
}
