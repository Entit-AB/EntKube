using System.Text.RegularExpressions;
using EntKube.Contracts.DataServices;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Data services' implementation of <see cref="IRabbitMQOperations"/>: the Messaging tab's RabbitMQ
/// brokers and the apps bound to them, for a caller that has no page.
///
/// <para>The story: an agent asks for something done to a broker. First we make sure everything it
/// names belongs to the tenant: the broker, the Kubernetes cluster under it, the deployment. A binding
/// named through a deployment must really be that deployment's. Anything else is "not found", exactly
/// as another tenant's would be.</para>
///
/// <para>Then we check the request the way the tab's form does, because <see cref="RabbitMQService"/>
/// trusts its form, and more strictly where a value is written into a manifest: a name, a version, a
/// size, a storage class or a vhost that could leave its line would rewrite the object it is in. Then
/// what would clash: a name taken, no operator to run it, no way into the cluster, a Secret another
/// binding writes, apps still bound to a broker EntKube would only forget. Only then does the service
/// act, and if it refuses, the refusal comes back with its reason.</para>
///
/// <para>Nothing here hands out a password. The broker's admin password and each app's own stay in
/// the vault and in Secrets; the answer names the Secrets and the user an app connects as.</para>
/// </summary>
public sealed partial class RabbitMQOperationsApi(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    RabbitMQService rabbit,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters,
    EntKube.Contracts.Fleet.IFleetApi fleet,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.Delivery.IDeliveryApi delivery) : IRabbitMQOperations
{
    /// <summary>The AMQP port every broker answers on.</summary>
    private const int AmqpPort = 5672;

    /// <summary>
    /// The longest name a new broker may have. The operator names its StatefulSet <c>{name}-server</c>,
    /// and Kubernetes labels each pod with its StatefulSet's name and an eleven-character revision
    /// suffix, which must fit in 63. So <c>{name}-server</c> is at most 52.
    /// </summary>
    private const int MaxNewClusterNameLength = 45;

    /// <summary>The longest name AMQP gives a queue or an exchange.</summary>
    private const int MaxAmqpNameLength = 255;

    // ── Reading ──

    public async Task<IReadOnlyList<RabbitMQClusterView>> ListClustersAsync(
        Guid tenantId, Guid? environmentId, CancellationToken ct = default)
    {
        // The Kubernetes clusters belong to Fleet. We ask Fleet once, for the tenant, for their names
        // and environments, and filter by environment using Fleet's answer.
        Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes = await KubernetesClustersAsync(tenantId, ct);
        Dictionary<Guid, int> bindingCounts = await BindingCountsAsync(tenantId, ct);

        List<RabbitMQCluster> stored = await rabbit.GetClustersAsync(tenantId, ct);

        return [.. stored
            .Where(c => environmentId is null
                || (kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k) && k.EnvironmentId == environmentId))
            .Select(c => View(c, kubernetes, bindingCounts))];
    }

    public async Task<RabbitMQClusterDetailView?> GetClusterAsync(Guid tenantId, Guid rabbitMQClusterId, CancellationToken ct = default)
    {
        RabbitMQCluster? stored = await FindClusterAsync(tenantId, rabbitMQClusterId, ct);

        if (stored is null)
        {
            return null;
        }

        // The apps bound to it, as the tab lists them under the broker.
        IReadOnlyList<RabbitMQBindingView> bindings = await BindingsAsync(tenantId, b => b.RabbitMQClusterId == stored.Id, ct);
        string host = $"{stored.AmqpServiceName}.{stored.Namespace}.svc.cluster.local";
        RabbitMQClusterView view = await ViewOfAsync(tenantId, stored, ct);

        // The live half needs a way into the cluster. Without one we say so, rather than let "did not
        // answer" stand for every reason there is.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new RabbitMQClusterDetailView(view, host, AmqpPort, bindings, null,
                "EntKube has no stored kubeconfig for the Kubernetes cluster this runs on, so its live state cannot be read.");
        }

        // What the operator says of the broker, or for an adopted one, what its StatefulSet says.
        RabbitMQClusterInfo? live = await rabbit.GetLiveStatusAsync(tenantId, rabbitMQClusterId, ct);

        if (live is null)
        {
            return new RabbitMQClusterDetailView(view, host, AmqpPort, bindings, null,
                "The Kubernetes cluster did not answer, so the live state could not be read.");
        }

        return new RabbitMQClusterDetailView(view, host, AmqpPort, bindings,
            new RabbitMQLiveState(live.ClusterAvailable, live.AllReplicasReady, live.ReadyReplicas), null);
    }

    public async Task<IReadOnlyList<RabbitMQBindingView>?> ListBindingsAsync(
        Guid tenantId, Guid deploymentId, CancellationToken ct = default)
    {
        if (await delivery.GetDeploymentAsync(tenantId, deploymentId, ct) is null)
        {
            return null;
        }

        return await BindingsAsync(tenantId, b => b.AppDeploymentId == deploymentId, ct);
    }

    // ── Creating and deleting a broker ──

    public async Task<RabbitMQChange<RabbitMQClusterView>> CreateClusterAsync(
        Guid tenantId, NewRabbitMQCluster request, CancellationToken ct = default)
    {
        // Where it is to run must belong to the tenant.
        if (await fleet.GetClusterAsync(tenantId, request.KubernetesClusterId, ct) is null)
        {
            return RabbitMQChange<RabbitMQClusterView>.NotFound;
        }

        // What the form would have offered, with the form's defaults where nothing was said.
        string name = (request.Name ?? "").Trim();
        string ns = string.IsNullOrWhiteSpace(request.Namespace) ? "rabbitmq" : request.Namespace.Trim();
        string version = string.IsNullOrWhiteSpace(request.RabbitMQVersion) ? "3.13" : request.RabbitMQVersion.Trim();
        int replicas = request.Replicas ?? 3;
        string storage = string.IsNullOrWhiteSpace(request.StorageSize) ? "10Gi" : request.StorageSize.Trim();
        string? storageClass = string.IsNullOrWhiteSpace(request.StorageClass) ? null : request.StorageClass.Trim();

        // Each of these is written into the RabbitmqCluster manifest line by line, so a value that is
        // not exactly what it claims to be could add lines of its own.
        string? wrong =
            WhyNotANewClusterName(name)
            ?? WhyNotANamespace(ns)
            ?? (replicas is < 1 or > 9 ? "replicas is 1 to 9." : null)
            ?? WhyNotAVersion(version)
            ?? (!CnpgStorage.IsValidSize(storage) ? $"storageSize '{storage}' is not a storage size. Use a Kubernetes quantity such as 10Gi." : null)
            ?? (storageClass is not null && !(storageClass.Length <= 253 && DnsSubdomain().IsMatch(storageClass))
                ? "storageClass is a StorageClass name: lower-case letters, digits, '-' and '.'." : null);

        if (wrong is not null)
        {
            return new RabbitMQChange<RabbitMQClusterView>(RabbitMQOutcome.Invalid, wrong, null);
        }

        if (await NameTakenAsync(request.KubernetesClusterId, ns, name, ct) is { } taken)
        {
            return new RabbitMQChange<RabbitMQClusterView>(RabbitMQOutcome.Refused, taken, null);
        }

        // The Cluster Operator runs the broker; without it the manifest would not even be accepted.
        // Asked of this Kubernetes cluster, under the names the tab accepts it by.
        bool operatorInstalled = (await catalog.GetComponentsForClusterAsync(tenantId, request.KubernetesClusterId, ct))
            .Any(c => (c.Name == "rabbitmq-cluster-operator" || c.ReleaseName == "rabbitmq-cluster-operator")
                && c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed);

        if (!operatorInstalled)
        {
            return new RabbitMQChange<RabbitMQClusterView>(RabbitMQOutcome.Refused,
                "The RabbitMQ Cluster Operator is not installed on this Kubernetes cluster. "
                + "Install the 'rabbitmq-cluster-operator' component first.",
                null);
        }

        // The service asks for a way into the cluster before it records anything, and answers with
        // the record — Failed, with the reason, when applying the manifest did not go through.
        return await AttemptAsync(async () =>
        {
            RabbitMQCluster made = await rabbit.CreateClusterAsync(
                tenantId, request.KubernetesClusterId, name, ns, version, replicas, storage, storageClass,
                storageLinkId: null, ct);

            return await ViewOfAsync(tenantId, made, ct);
        });
    }

    public async Task<RabbitMQChange<RabbitMQClusterRemoved>> DeleteClusterAsync(
        Guid tenantId, Guid rabbitMQClusterId, CancellationToken ct = default)
    {
        RabbitMQCluster? stored = await FindClusterAsync(tenantId, rabbitMQClusterId, ct);

        if (stored is null)
        {
            return RabbitMQChange<RabbitMQClusterRemoved>.NotFound;
        }

        if (!stored.IsOperatorManaged)
        {
            // A broker EntKube only adopted keeps running when it is forgotten: its Helm release owns
            // it. Its bindings and their passwords would go from EntKube with the record, while the
            // apps' users stayed on the broker with their rights. So the apps are unbound first, which
            // takes each user off.
            int bound = (await BindingsAsync(tenantId, b => b.RabbitMQClusterId == stored.Id, ct)).Count;

            if (bound > 0)
            {
                return new RabbitMQChange<RabbitMQClusterRemoved>(RabbitMQOutcome.Refused,
                    $"{stored.Name} was adopted, so removing it only makes EntKube forget it; the broker keeps running. "
                    + $"{bound} app(s) are still bound to it, and their users would stay on it with nothing in EntKube "
                    + "to show them. Unbind them first.",
                    null);
            }

            return await AttemptAsync(async () =>
            {
                await rabbit.DeleteClusterAsync(tenantId, rabbitMQClusterId, ct);
                return new RabbitMQClusterRemoved(BrokerDeleted: false);
            });
        }

        // The service marks the broker "Deleting" and then "Failed" when it cannot reach the cluster.
        // Asked here first, a delete that could never start changes nothing at all.
        if (await clusters.ForAsync(tenantId, stored.KubernetesClusterId, ct) is null)
        {
            return new RabbitMQChange<RabbitMQClusterRemoved>(RabbitMQOutcome.Refused,
                $"EntKube has no stored kubeconfig for the Kubernetes cluster {stored.Name} runs on, so it cannot delete it there. Nothing was changed.",
                null);
        }

        return await AttemptAsync(async () =>
        {
            await rabbit.DeleteClusterAsync(tenantId, rabbitMQClusterId, ct);
            return new RabbitMQClusterRemoved(BrokerDeleted: true);
        });
    }

    // ── Bindings ──

    public async Task<RabbitMQChange<RabbitMQBindingView>> AddBindingAsync(
        Guid tenantId, Guid deploymentId, NewRabbitMQBinding request, CancellationToken ct = default)
    {
        // Both ends must be the tenant's: the deployment the credentials go to, and the broker.
        EntKube.Contracts.Delivery.DeploymentSummary? deployment = await delivery.GetDeploymentAsync(tenantId, deploymentId, ct);
        RabbitMQCluster? broker = await FindClusterAsync(tenantId, request.RabbitMQClusterId, ct);

        if (deployment is null || broker is null)
        {
            return RabbitMQChange<RabbitMQBindingView>.NotFound;
        }

        // The Secret must be one Kubernetes takes; the vhost is written into the Permission that
        // gives the app its rights, so it stays on its line; the queue and exchange are what AMQP
        // could name.
        string secret = (request.SecretName ?? "").Trim();
        string vhost = string.IsNullOrWhiteSpace(request.Vhost) ? "/" : request.Vhost.Trim();
        string? queue = string.IsNullOrWhiteSpace(request.Queue) ? null : request.Queue.Trim();
        string? exchange = string.IsNullOrWhiteSpace(request.Exchange) ? null : request.Exchange.Trim();

        string? wrong =
            (!(secret.Length is > 0 and <= 253 && DnsSubdomain().IsMatch(secret))
                ? "secretName is a Kubernetes Secret name: lower-case letters, digits, '-' and '.', starting and ending with a letter or digit."
                : null)
            ?? (!(vhost.Length <= 200 && VhostName().IsMatch(vhost))
                ? "vhost is letters, digits, '/', '_', '.' and '-', at most 200 characters, such as / or /shop."
                : null)
            ?? WhyNotAnAmqpName(queue, "queue")
            ?? WhyNotAnAmqpName(exchange, "exchange");

        if (wrong is not null)
        {
            return new RabbitMQChange<RabbitMQBindingView>(RabbitMQOutcome.Invalid, wrong, null);
        }

        // Two bindings of one deployment writing one Secret would overwrite each other's RABBITMQ_*
        // keys, and unbinding one would take the other's away.
        bool secretTaken = (await BindingsAsync(tenantId, b => b.AppDeploymentId == deploymentId, ct))
            .Any(b => b.SecretName == secret);

        if (secretTaken)
        {
            return new RabbitMQChange<RabbitMQBindingView>(RabbitMQOutcome.Refused,
                $"Another RabbitMQ binding of this deployment already writes the Secret '{secret}'. Give this one a Secret of its own.",
                null);
        }

        // The service checks both clusters can be reached before it records anything, and keeps no
        // binding whose first sync fails.
        return await AttemptAsync(async () =>
        {
            MessagingBinding made = await rabbit.CreateMessagingBindingAsync(
                tenantId, broker.Id, deploymentId, vhost, queue, exchange, secret, ct);

            return (await BindingsAsync(tenantId, b => b.Id == made.Id, ct)).Single();
        });
    }

    public async Task<RabbitMQChange> RemoveBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return RabbitMQChange.NotFound;
        }

        // The service takes the app's user off the broker first, and keeps the binding when it cannot.
        return await AttemptAsync(() => rabbit.DeleteMessagingBindingAsync(tenantId, bindingId, ct));
    }

    public async Task<RabbitMQChange> SyncBindingAsync(
        Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct = default)
    {
        if (await FindBindingAsync(tenantId, deploymentId, bindingId, ct) is null)
        {
            return RabbitMQChange.NotFound;
        }

        return await AttemptAsync(() => rabbit.SyncMessagingBindingAsync(tenantId, bindingId, ct));
    }

    // ── What every request asks first ──

    private async Task<RabbitMQCluster?> FindClusterAsync(Guid tenantId, Guid rabbitMQClusterId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.RabbitMQClusters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == rabbitMQClusterId && c.TenantId == tenantId, ct);
    }

    /// <summary>
    /// A binding of this tenant's, reached through the deployment it belongs to; null for any other,
    /// so a binding cannot be reached through a deployment it is not on.
    /// </summary>
    private async Task<MessagingBinding?> FindBindingAsync(Guid tenantId, Guid deploymentId, Guid bindingId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.MessagingBindings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.AppDeploymentId == deploymentId
                && b.TenantId == tenantId && b.Cluster.TenantId == tenantId, ct);
    }

    /// <summary>
    /// The tenant's bindings that match, each to a broker of the tenant's own: a row that joins one of
    /// its deployments to anyone else's broker is left out.
    /// </summary>
    private async Task<IReadOnlyList<RabbitMQBindingView>> BindingsAsync(
        Guid tenantId, System.Linq.Expressions.Expression<Func<MessagingBinding, bool>> which, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        List<MessagingBinding> bindings = await db.MessagingBindings.AsNoTracking()
            .Include(b => b.Cluster)
            .Include(b => b.AppDeployment)
            .Where(b => b.TenantId == tenantId && b.Cluster.TenantId == tenantId)
            .Where(which)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);

        return [.. bindings.Select(View)];
    }

    /// <summary>A broker already of that name in that namespace, said as a refusal; null when free.</summary>
    private async Task<string?> NameTakenAsync(Guid kubernetesClusterId, string ns, string name, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        bool taken = await db.RabbitMQClusters.AnyAsync(
            c => c.KubernetesClusterId == kubernetesClusterId && c.Namespace == ns && c.Name == name, ct);

        return taken ? $"There is already a RabbitMQ cluster named '{name}' in namespace '{ns}' on that Kubernetes cluster." : null;
    }

    private async Task<Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary>> KubernetesClustersAsync(Guid tenantId, CancellationToken ct)
        => (await fleet.GetClustersAsync(tenantId, ct)).ToDictionary(c => c.Id);

    private async Task<Dictionary<Guid, int>> BindingCountsAsync(Guid tenantId, CancellationToken ct)
    {
        await using DataServicesDbContext db = await dbFactory.CreateDbContextAsync(ct);

        return await db.MessagingBindings.AsNoTracking()
            .Where(b => b.TenantId == tenantId)
            .GroupBy(b => b.RabbitMQClusterId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
    }

    private async Task<RabbitMQClusterView> ViewOfAsync(Guid tenantId, RabbitMQCluster cluster, CancellationToken ct)
        => View(cluster, await KubernetesClustersAsync(tenantId, ct), await BindingCountsAsync(tenantId, ct));

    /// <summary>
    /// The service's answer, or its refusal. It says no by throwing <see cref="InvalidOperationException"/>
    /// with the reason (no kubeconfig, a cluster that will not answer, a vhost that does not exist, an
    /// app's user that could not be taken off the broker), and by then every check of ours has passed,
    /// so the reason is the caller's to read.
    /// </summary>
    private static async Task<RabbitMQChange<T>> AttemptAsync<T>(Func<Task<T>> act) where T : class
    {
        try
        {
            return new RabbitMQChange<T>(RabbitMQOutcome.Done, null, await act());
        }
        catch (InvalidOperationException refused)
        {
            return new RabbitMQChange<T>(RabbitMQOutcome.Failed, refused.Message, null);
        }
    }

    private static async Task<RabbitMQChange> AttemptAsync(Func<Task> act)
    {
        try
        {
            await act();
            return RabbitMQChange.Done;
        }
        catch (InvalidOperationException refused)
        {
            return new RabbitMQChange(RabbitMQOutcome.Failed, refused.Message);
        }
    }

    // ── Names, versions and sizes ──

    /// <summary>
    /// The name becomes the operator's StatefulSet and Services, which Kubernetes holds to a DNS label
    /// that starts with a letter, short enough for its pods' labels.
    /// </summary>
    private static string? WhyNotANewClusterName(string name)
        => name.Length is > 0 and <= MaxNewClusterNameLength && ServiceLabel().IsMatch(name)
            ? null
            : $"name is lower-case letters, digits and '-', starting with a letter and ending with a letter or digit, "
              + $"at most {MaxNewClusterNameLength} characters, so the StatefulSet the operator names after it fits.";

    private static string? WhyNotANamespace(string ns)
        => ns.Length is > 0 and <= 63 && NamespaceLabel().IsMatch(ns)
            ? null
            : "namespace is lower-case letters, digits and '-', starting and ending with a letter or digit, at most 63 characters.";

    /// <summary>
    /// The version becomes the image <c>rabbitmq:{version}-management</c>, written into the manifest
    /// as it is. The operator runs RabbitMQ 3 and 4.
    /// </summary>
    private static string? WhyNotAVersion(string version)
        => RabbitMQVersion().IsMatch(version)
            ? null
            : "rabbitMQVersion is a RabbitMQ 3 or 4 version, such as 3.13 or 4.0.5.";

    /// <summary>A queue or exchange name as AMQP takes it: at most 255 characters, none of them control characters.</summary>
    private static string? WhyNotAnAmqpName(string? value, string field)
        => value is null || (value.Length <= MaxAmqpNameLength && !value.Any(char.IsControl))
            ? null
            : $"{field} is at most {MaxAmqpNameLength} characters, without control characters.";

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex ServiceLabel();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex NamespaceLabel();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex DnsSubdomain();

    [GeneratedRegex(@"^[34]\.[0-9]{1,2}(\.[0-9]{1,2})?$")]
    private static partial Regex RabbitMQVersion();

    [GeneratedRegex("^[A-Za-z0-9/_.-]+$")]
    private static partial Regex VhostName();

    private static RabbitMQClusterView View(
        RabbitMQCluster c, Dictionary<Guid, EntKube.Contracts.Fleet.ClusterSummary> kubernetes, Dictionary<Guid, int> bindingCounts)
    {
        kubernetes.TryGetValue(c.KubernetesClusterId, out EntKube.Contracts.Fleet.ClusterSummary? k);

        return new RabbitMQClusterView(
            c.Id, c.Name, c.Namespace,
            c.KubernetesClusterId, k?.Name ?? "", k?.EnvironmentId ?? Guid.Empty, k?.EnvironmentName ?? "",
            c.RabbitMQVersion, c.Replicas, c.StorageSize, c.StorageClass, c.IsOperatorManaged,
            c.Status.ToString(), c.LastError, bindingCounts.GetValueOrDefault(c.Id), c.CreatedAt);
    }

    /// <summary>A binding as an app sees it: its own user on the vhost. Never the password itself.</summary>
    private static RabbitMQBindingView View(MessagingBinding b)
        => new(b.Id, b.RabbitMQClusterId, b.Cluster.Name, b.AppDeploymentId, b.AppDeployment.Name,
            b.Vhost, b.QueueName, b.ExchangeName, b.KubernetesSecretName, RabbitMQService.BindingUsername(b.Id),
            b.SyncEnabled, b.LastSyncedAt, b.CreatedAt);
}
