using EntKube.Web.Services.ClusterChanges;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

// ── DTOs ─────────────────────────────────────────────────────────────────────

public class RabbitMQClusterInfo
{
    public required string Name { get; set; }
    public required string Namespace { get; set; }
    public bool AllReplicasReady { get; set; }
    public bool ClusterAvailable { get; set; }
    public int ReadyReplicas { get; set; }
}

public class RabbitMQVhostInfo
{
    public required string K8sName { get; set; }
    public required string VhostName { get; set; }
}

public class RabbitMQQueueInfo
{
    public required string K8sName { get; set; }
    public required string QueueName { get; set; }
    public required string Vhost { get; set; }
    public string QueueType { get; set; } = "quorum";
    public bool Durable { get; set; } = true;
    public bool AutoDelete { get; set; }
}

/// <summary>
/// Live per-queue counters read from <c>rabbitmqctl list_queues</c>.
///
/// These deliberately do not come from Prometheus: the RabbitMQ Prometheus plugin aggregates
/// per-object metrics on its default endpoint, so queue-level depth is simply not there. Reading
/// them over rabbitmqctl also works on brokers EntKube adopted rather than installed, which have
/// no Prometheus wiring of their own.
/// </summary>
public class RabbitMQQueueStats
{
    public required string QueueName { get; set; }
    public required string Vhost { get; set; }
    public string QueueType { get; set; } = "classic";

    public long Messages { get; set; }
    public long MessagesReady { get; set; }
    public long MessagesUnacknowledged { get; set; }
    public long MessageBytes { get; set; }
    public int Consumers { get; set; }
    public long MemoryBytes { get; set; }

    /// <summary>"running", "idle", "flow" (the broker is throttling publishers), "down", …</summary>
    public string State { get; set; } = "";

    /// <summary>Messages are queued with nothing attached to consume them.</summary>
    public bool Stalled => MessagesReady > 0 && Consumers == 0;

    /// <summary>The queue is applying back-pressure to its publishers.</summary>
    public bool InFlowControl => State.Equals("flow", StringComparison.OrdinalIgnoreCase);
}

public class RabbitMQExchangeInfo
{
    public required string K8sName { get; set; }
    public required string ExchangeName { get; set; }
    public required string Vhost { get; set; }
    public string ExchangeType { get; set; } = "direct";
    public bool Durable { get; set; } = true;
    public bool AutoDelete { get; set; }
}

public class RabbitMQRoutingBindingInfo
{
    public required string K8sName { get; set; }
    public required string Source { get; set; }
    public required string Destination { get; set; }
    public required string DestinationType { get; set; }
    public required string Vhost { get; set; }
    public string RoutingKey { get; set; } = "";
}

public class RabbitMQUserInfo
{
    public required string K8sName { get; set; }
    public required string Username { get; set; }
    public List<string> Tags { get; set; } = [];
}

public class RabbitMQPermissionInfo
{
    public required string K8sName { get; set; }
    public required string User { get; set; }
    public required string Vhost { get; set; }
    public string Configure { get; set; } = "";
    public string Write { get; set; } = "";
    public string Read { get; set; } = "";
}

// A topology CRD that would be removed as part of a cascade delete.
public class RabbitMQCascadeItem
{
    public required string Kind { get; set; }     // vhost | queue | exchange | binding | permission
    public required string K8sName { get; set; }
    public required string Display { get; set; }
}

/// <summary>
/// Outcome of a "Discover existing" sweep, split by how each broker is managed so the UI can
/// explain what it adopted — an external count is the signal that a Helm-installed broker was
/// picked up with reduced capabilities.
/// </summary>
public class RabbitMQDiscoveryResult
{
    /// <summary>Brokers adopted from RabbitmqCluster CRs (full lifecycle).</summary>
    public int OperatorManaged { get; set; }

    /// <summary>Brokers adopted from plain StatefulSets (read-only adoption).</summary>
    public int External { get; set; }

    public int Total => OperatorManaged + External;
}

public class RabbitMQOperatorStatus
{
    public bool ClusterOperatorAvailable { get; set; }
    public bool TopologyOperatorAvailable { get; set; }
    public string? ClusterOperatorClusterName { get; set; }
    public string? TopologyOperatorClusterName { get; set; }
}

// ── Service ───────────────────────────────────────────────────────────────────

/// <summary>
/// Manages RabbitMQ clusters and their definitions backups within EntKube.
///
/// <para><b>Operator-managed brokers.</b> Cluster infrastructure is handled by the RabbitMQ
/// Cluster Operator (RabbitmqCluster CRD). Messaging topology (vhosts, queues, exchanges,
/// bindings) is handled by the RabbitMQ Messaging Topology Operator and discovered live from
/// Kubernetes — EntKube does not own topology lifecycle, only surfaces it for visibility.</para>
///
/// <para><b>External brokers.</b> Brokers installed outside EntKube (Helm charts, hand-rolled
/// StatefulSets) have no CRs of any kind, so every method that would apply, read or delete a CR
/// branches on <see cref="RabbitMQCluster.IsOperatorManaged"/> and drives rabbitmqctl on the
/// broker pod instead. Infrastructure lifecycle is refused outright for these — the workload
/// belongs to whoever installed it.</para>
///
/// Backup/restore exports the full broker definitions.json via rabbitmqctl and stores it
/// in S3, mirroring the Keycloak realm export pattern.
/// </summary>
public class RabbitMQService(
    IDbContextFactory<DataServicesDbContext> dbFactory,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusterAccess,
    VaultService vaultService,
    EntKube.Contracts.Catalog.ICatalogApi catalog,
    EntKube.Contracts.Delivery.IDeliveryApi delivery,
    ILogger<RabbitMQService>? logger = null,
    // Optional, and last, so the existing positional constructions keep compiling. Safe to be
    // absent: BeginOperation only ever suppresses the second and later questions of one action,
    // never a refusal — so a null gate means more dialogs, never fewer.
    EntKube.Web.Services.ClusterChanges.IClusterChangeGate? gate = null)
{
    /// <summary>
    /// A client for one of the tenant's clusters, or a refusal that says why. Keeps the cluster
    /// credential inside Fleet — see docs/decomposition.md §4.0.1. Named clusterAccess rather
    /// than clusters because a local of that name already exists in this file.
    /// </summary>
    private async Task<Clusters.IClusterClient> ClusterFor(
        Guid tenantId, Guid clusterId, CancellationToken ct)
        => await clusterAccess.ForAsync(tenantId, clusterId, ct)
           ?? throw new InvalidOperationException(
               "The cluster has no stored kubeconfig, or does not belong to this tenant, "
               + "so nothing can be applied to it.");

    // ── Topology capability ───────────────────────────────────────────────────

    /// <summary>
    /// Per-Kubernetes-cluster cache of "are the Messaging Topology Operator CRDs registered",
    /// so the probe costs one kubectl per cluster rather than one per topology read. Entries
    /// expire so that installing or removing the operator is picked up without a restart.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (bool Present, DateTime CheckedAt)>
        TopologyCrdCache = new();

    private static readonly TimeSpan TopologyCrdCacheTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Decides how a cluster's topology is managed.
    ///
    /// The CRD path is used only when the Messaging Topology Operator is actually installed —
    /// checked against the live cluster, not against EntKube's component records, which can
    /// disagree with reality. Everything else falls back to rabbitmqctl on the broker pod,
    /// which works for any reachable broker.
    ///
    /// This matters for a cluster created by the Cluster Operator without the Topology Operator
    /// alongside it: querying vhosts.rabbitmq.com there fails with "the server doesn't have a
    /// resource type", and before this check that made every topology tab unusable even though
    /// the broker itself was perfectly reachable.
    /// </summary>
    private async Task<bool> UseTopologyCrdsAsync(RabbitMQCluster cluster, CancellationToken ct)
    {
        // An external broker has no CRs by definition — don't even probe.
        if (!cluster.IsOperatorManaged) return false;

        if (TopologyCrdCache.TryGetValue(cluster.KubernetesClusterId, out (bool Present, DateTime CheckedAt) cached)
            && DateTime.UtcNow - cached.CheckedAt < TopologyCrdCacheTtl)
        {
            return cached.Present;
        }

        bool present;
        try
        {
            // CRDs are cluster-scoped; the namespace argument is ignored by kubectl here.
            await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
                "crd/vhosts.rabbitmq.com", cluster.Namespace, ct: ct);
            present = true;
        }
        catch
        {
            present = false;
        }

        TopologyCrdCache[cluster.KubernetesClusterId] = (present, DateTime.UtcNow);
        return present;
    }

    /// <summary>
    /// Whether this cluster's topology is backed by Messaging Topology Operator CRs (true) or
    /// driven directly through rabbitmqctl (false). The UI uses this to decide whether to show
    /// K8s object names and whether exchange/binding deletes are possible.
    /// </summary>
    public async Task<bool> UsesTopologyCrdsAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);
        return await UseTopologyCrdsAsync(cluster, ct);
    }

    // ── Cluster queries ───────────────────────────────────────────────────────

    public async Task<List<RabbitMQCluster>> GetClustersAsync(Guid tenantId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        return await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster).ThenInclude(k => k.Environment)
            .Include(c => c.StorageLink)
            .Where(c => c.TenantId == tenantId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    public async Task<RabbitMQCluster?> GetClusterAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        return await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster).ThenInclude(k => k.Environment)
            .Include(c => c.StorageLink)
            .Include(c => c.Backups.OrderByDescending(b => b.CreatedAt))
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct);
    }

    // ── Operator detection ────────────────────────────────────────────────────

    /// <summary>
    /// Detects whether the RabbitMQ Cluster Operator and Topology Operator are installed
    /// on any of the tenant's Kubernetes clusters by querying installed ClusterComponents.
    /// Follows the same pattern as DatabaseService.GetOperatorStatusAsync.
    /// </summary>
    public async Task<RabbitMQOperatorStatus> GetOperatorStatusAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        // Asked of Catalog rather than of its table. The predicate is unchanged and applied
        // here: the alias lists are not symmetrical across Name and ReleaseName — the topology
        // operator answers to two release names and one component name — so a contract method
        // matching every key against every column would answer about installations this never
        // accepted.
        IReadOnlyList<EntKube.Contracts.Catalog.InstalledComponent> installed =
            (await catalog.GetComponentsForTenantAsync(tenantId, ct))
            .Where(c => c.Status == EntKube.Contracts.Catalog.ComponentStatus.Installed
                        && (c.Name == "rabbitmq-cluster-operator"
                            || c.ReleaseName == "rabbitmq-cluster-operator"
                            || c.Name == "rabbitmq-messaging-topology-operator"
                            || c.ReleaseName == "rabbitmq-topology-operator"
                            || c.ReleaseName == "rabbitmq-messaging-topology-operator"))
            .ToList();

        EntKube.Contracts.Catalog.InstalledComponent? clusterOp = installed.FirstOrDefault(
            c => c.Name == "rabbitmq-cluster-operator"
              || c.ReleaseName == "rabbitmq-cluster-operator");

        EntKube.Contracts.Catalog.InstalledComponent? topologyOp = installed.FirstOrDefault(
            c => c.Name == "rabbitmq-messaging-topology-operator"
              || c.ReleaseName is "rabbitmq-topology-operator" or "rabbitmq-messaging-topology-operator");

        return new RabbitMQOperatorStatus
        {
            ClusterOperatorAvailable = clusterOp is not null,
            TopologyOperatorAvailable = topologyOp is not null,
            ClusterOperatorClusterName = clusterOp?.ClusterName,
            TopologyOperatorClusterName = topologyOp?.ClusterName
        };
    }

    // ── Cluster lifecycle ─────────────────────────────────────────────────────

    public async Task<RabbitMQCluster> CreateClusterAsync(
        Guid tenantId,
        Guid kubernetesClusterId,
        string name,
        string ns,
        string version,
        int replicas,
        string storageSize,
        string? storageClass,
        Guid? storageLinkId,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        if (await db.RabbitMQClusters.AnyAsync(
                c => c.KubernetesClusterId == kubernetesClusterId && c.Name == name && c.Namespace == ns, ct))
            throw new InvalidOperationException($"A RabbitMQ cluster named '{name}' already exists in namespace '{ns}'.");

        // Before anything is written, we make sure EntKube has a way into the Kubernetes cluster,
        // and that it is this tenant's — a stranger's cluster answers the same as one with no
        // kubeconfig. Asked after the record, a cluster we cannot reach left a "Failed" broker that
        // held its name against every retry and could not be deleted, since deleting needs the
        // same way in. Asked first, it leaves nothing at all.

        Clusters.IClusterClient client = await ClusterFor(tenantId, kubernetesClusterId, ct);

        RabbitMQCluster cluster = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            KubernetesClusterId = kubernetesClusterId,
            Name = name,
            Namespace = ns,
            RabbitMQVersion = version,
            Replicas = replicas,
            StorageSize = storageSize,
            StorageClass = storageClass,
            StorageLinkId = storageLinkId,
            Status = RabbitMQClusterStatus.Creating
        };

        db.RabbitMQClusters.Add(cluster);
        await db.SaveChangesAsync(ct);

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable? operation = gate?.BeginOperation("create a RabbitMQ cluster");

        try
        {
            await client.EnsureNamespaceAsync(ns, ct);
            await client.ApplyManifestAsync(BuildClusterManifest(cluster), ct);

            cluster.Status = RabbitMQClusterStatus.Running;
        }
        catch (Exception ex)
        {
            cluster.Status = RabbitMQClusterStatus.Failed;
            cluster.LastError = ex.Message;
        }

        using DataServicesDbContext db2 = dbFactory.CreateDbContext();
        db2.RabbitMQClusters.Update(cluster);
        await db2.SaveChangesAsync(ct);

        // Best-effort: sync generated admin credentials to vault immediately.
        // The operator may not have provisioned the secret yet, so failures are silently ignored.
        // The operator can retry via the "Sync from K8s" button in the credentials tab.
        if (cluster.Status == RabbitMQClusterStatus.Running)
        {
            try { await SyncCredentialsToVaultAsync(tenantId, cluster.Id, ct); }
            catch { }
        }

        return cluster;
    }

    /// <summary>
    /// Updates a cluster's version, replica count, storage size, or storage class and
    /// re-applies the RabbitmqCluster manifest. The operator applies a rolling update.
    /// Note: the operator rejects storage size decreases and some in-place changes;
    /// such updates surface as a Failed status with the operator's message.
    /// </summary>
    public async Task UpdateClusterAsync(
        Guid tenantId, Guid clusterId,
        string version, int replicas, string storageSize, string? storageClass,
        CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQCluster cluster = await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");

        if (!cluster.IsOperatorManaged)
            throw new InvalidOperationException(
                $"'{cluster.Name}' was installed outside EntKube and is owned by its Helm release. "
                + "Change its version, replicas or storage through that release — EntKube would "
                + "either be reverted by the next helm upgrade or fight it.");

        cluster.RabbitMQVersion = version;
        cluster.Replicas = replicas;
        cluster.StorageSize = storageSize;
        cluster.StorageClass = storageClass;
        await db.SaveChangesAsync(ct);

        try
        {
            await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(BuildClusterManifest(cluster), ct);
        }
        catch (Exception ex)
        {
            cluster.Status = RabbitMQClusterStatus.Failed;
            cluster.LastError = ex.Message;
            await db.SaveChangesAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Deletes an operator-managed cluster from Kubernetes and drops its EntKube record.
    ///
    /// For an external broker there is nothing safe to delete — the workload belongs to a Helm
    /// release EntKube does not own — so this only forgets the record, leaving the broker running.
    /// </summary>
    public async Task DeleteClusterAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQCluster cluster = await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");

        if (!cluster.IsOperatorManaged)
        {
            // Stop tracking only. Deleting the StatefulSet would destroy a broker whose
            // lifecycle belongs to Helm, and the next `helm upgrade` would recreate it anyway.
            db.RabbitMQClusters.Remove(cluster);
            await db.SaveChangesAsync(ct);
            return;
        }

        cluster.Status = RabbitMQClusterStatus.Deleting;
        await db.SaveChangesAsync(ct);

        try
        {
            Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);
            await client.DeleteManifestAsync("rabbitmqcluster", cluster.Name, cluster.Namespace, ct);
        }
        catch (Exception ex)
        {
            cluster.Status = RabbitMQClusterStatus.Failed;
            cluster.LastError = ex.Message;
            await db.SaveChangesAsync(ct);
            throw;
        }

        db.RabbitMQClusters.Remove(cluster);
        await db.SaveChangesAsync(ct);
    }

    // ── Reverse discovery (adopt live clusters) ───────────────────────────────

    /// <summary>
    /// Scans every Kubernetes cluster the tenant owns, in every namespace, for RabbitMQ
    /// brokers EntKube doesn't already track, and adopts them as <see cref="RabbitMQCluster"/>
    /// records so they show up in the Messaging tab.
    ///
    /// Two sweeps run per Kubernetes cluster:
    /// <list type="bullet">
    /// <item>live <c>RabbitmqCluster</c> CRs — brokers run by the cluster operator, adopted
    /// with full lifecycle;</item>
    /// <item>StatefulSets running a RabbitMQ image with no operator owning them — brokers
    /// installed by a Helm chart or by hand, adopted read-only. Without this sweep such
    /// brokers are invisible to EntKube no matter which namespace they live in, because
    /// there is no CR to find.</item>
    /// </list>
    ///
    /// Idempotent — a broker already tracked by (k8s cluster, namespace, name) is skipped,
    /// so it is safe to re-run.
    /// </summary>
    public async Task<RabbitMQDiscoveryResult> DiscoverClustersAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        RabbitMQDiscoveryResult result = new();

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        List<KubernetesCluster> k8sClusters = await db.KubernetesClusters
            .Where(c => c.TenantId == tenantId && c.KubeconfigSecretId != null)
            .ToListAsync(ct);

        if (k8sClusters.Count == 0) return result;

        HashSet<(Guid, string, string)> existing = (await db.RabbitMQClusters
            .Where(c => c.TenantId == tenantId)
            .Select(c => new { c.KubernetesClusterId, c.Namespace, c.Name })
            .ToListAsync(ct))
            .Select(x => (x.KubernetesClusterId, x.Namespace, x.Name))
            .ToHashSet();

        List<Guid> newClusterIds = [];

        foreach (KubernetesCluster k in k8sClusters)
        {
            // ── Sweep 1: operator-managed brokers (RabbitmqCluster CRs) ──
            string? crJson = null;
            try
            {
                crJson = await (await ClusterFor(tenantId, k.Id, ct)).GetJsonAllNamespacesAsync(
                    "rabbitmqclusters.rabbitmq.com", ct: ct);
            }
            catch
            {
                // Operator/CRD not installed on this cluster, or unreachable. Not fatal —
                // the StatefulSet sweep below is exactly the case that matters here.
            }

            if (crJson is not null)
            {
                foreach (RabbitMQCluster discovered in ParseDiscoveredClusters(crJson, tenantId, k.Id))
                {
                    if (!existing.Add((k.Id, discovered.Namespace, discovered.Name))) continue;
                    db.RabbitMQClusters.Add(discovered);
                    newClusterIds.Add(discovered.Id);
                    result.OperatorManaged++;
                }
            }

            // ── Sweep 2: external brokers (unowned StatefulSets) ──
            string stsJson;
            try
            {
                stsJson = await (await ClusterFor(tenantId, k.Id, ct)).GetJsonAllNamespacesAsync("statefulsets", ct: ct);
            }
            catch
            {
                continue; // Cluster unreachable.
            }

            foreach (RabbitMQCluster discovered in ParseDiscoveredStatefulSets(stsJson, tenantId, k.Id))
            {
                if (!existing.Add((k.Id, discovered.Namespace, discovered.Name))) continue;
                db.RabbitMQClusters.Add(discovered);
                newClusterIds.Add(discovered.Id);
                result.External++;
            }
        }

        if (newClusterIds.Count > 0) await db.SaveChangesAsync(ct);

        // Best-effort: pull admin credentials for each newly adopted cluster into the
        // vault. The secret exists for a running broker; failures are ignored.
        foreach (Guid id in newClusterIds)
        {
            try { await SyncCredentialsToVaultAsync(tenantId, id, ct); }
            catch { }
        }

        return result;
    }

    /// <summary>Parses a RabbitmqCluster list (kubectl -o json) into unsaved RabbitMQCluster records.</summary>
    private static IEnumerable<RabbitMQCluster> ParseDiscoveredClusters(string json, Guid tenantId, Guid k8sClusterId)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch { yield break; }

        using JsonDocument _ = doc;

        if (!doc.RootElement.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (JsonElement item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("metadata", out JsonElement meta)) continue;
            string? name = meta.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
            string? ns = meta.TryGetProperty("namespace", out JsonElement nsEl) ? nsEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(ns)) continue;

            item.TryGetProperty("spec", out JsonElement spec);

            int replicas = spec.ValueKind == JsonValueKind.Object
                        && spec.TryGetProperty("replicas", out JsonElement rep)
                        && rep.ValueKind == JsonValueKind.Number
                ? rep.GetInt32() : 1;

            // The CR may omit spec.image, in which case the operator picks its own default.
            string version = "3.13";
            if (spec.ValueKind == JsonValueKind.Object
                && spec.TryGetProperty("image", out JsonElement img)
                && img.GetString() is string image
                && ParseVersionFromImage(image) is string parsed && parsed != "unknown")
            {
                version = parsed;
            }

            string storageSize = "10Gi";
            string? storageClass = null;
            if (spec.ValueKind == JsonValueKind.Object
                && spec.TryGetProperty("persistence", out JsonElement persistence)
                && persistence.ValueKind == JsonValueKind.Object)
            {
                if (persistence.TryGetProperty("storage", out JsonElement storage) && storage.GetString() is string s)
                    storageSize = s;
                if (persistence.TryGetProperty("storageClassName", out JsonElement sc) && sc.GetString() is string scn)
                    storageClass = scn;
            }

            yield return new RabbitMQCluster
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                KubernetesClusterId = k8sClusterId,
                Name = name,
                Namespace = ns,
                RabbitMQVersion = version,
                Replicas = replicas,
                StorageSize = storageSize,
                StorageClass = storageClass,
                Status = DiscoveredClusterStatus(item)
            };
        }
    }

    /// <summary>Derives an initial status for a discovered cluster from its status conditions.</summary>
    private static RabbitMQClusterStatus DiscoveredClusterStatus(JsonElement item)
    {
        if (item.TryGetProperty("status", out JsonElement status)
            && status.TryGetProperty("conditions", out JsonElement conditions)
            && conditions.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement cond in conditions.EnumerateArray())
            {
                string? type = cond.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                string? cs = cond.TryGetProperty("status", out JsonElement s) ? s.GetString() : null;
                if (type == "ClusterAvailable" && cs == "True")
                    return RabbitMQClusterStatus.Running;
            }
        }

        // Exists but not (yet) reporting available — treat as running so it's visible;
        // ReconcileStatusAsync will correct it on the next live-status refresh.
        return RabbitMQClusterStatus.Running;
    }

    /// <summary>
    /// Finds RabbitMQ brokers that run as plain StatefulSets — Helm charts (bitnami/rabbitmq,
    /// the community chart) and hand-rolled installs alike.
    ///
    /// Detection is deliberately chart-agnostic: a StatefulSet qualifies when it has a container
    /// running a RabbitMQ image and is not owned by the cluster operator. Rather than assume any
    /// chart's naming conventions for the credentials secret, the broker container's environment
    /// is read to find exactly which Secret and key hold the admin password — charts must wire
    /// that up for the broker itself to start, so it is the one place the answer is always right.
    /// </summary>
    private static IEnumerable<RabbitMQCluster> ParseDiscoveredStatefulSets(
        string json, Guid tenantId, Guid k8sClusterId)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch { yield break; }

        using JsonDocument _ = doc;

        if (!doc.RootElement.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (JsonElement sts in items.EnumerateArray())
        {
            if (!sts.TryGetProperty("metadata", out JsonElement meta)) continue;
            string? name = meta.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
            string? ns = meta.TryGetProperty("namespace", out JsonElement nsEl) ? nsEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(ns)) continue;

            // Skip StatefulSets the cluster operator owns — sweep 1 already adopted those via
            // their CR, and adopting the child workload too would duplicate the broker.
            if (IsOwnedByRabbitmqCluster(meta)) continue;

            if (!sts.TryGetProperty("spec", out JsonElement spec) || spec.ValueKind != JsonValueKind.Object)
                continue;

            JsonElement? broker = FindBrokerContainer(spec);
            if (broker is null) continue;

            int replicas = spec.TryGetProperty("replicas", out JsonElement rep) && rep.ValueKind == JsonValueKind.Number
                ? rep.GetInt32() : 1;

            string image = broker.Value.TryGetProperty("image", out JsonElement img) ? img.GetString() ?? "" : "";

            (string? secretName, string? usernameKey, string? passwordKey, string? literalUsername) =
                ReadCredentialRefs(broker.Value);

            (string storageSize, string? storageClass) = ReadFirstVolumeClaim(spec);

            yield return new RabbitMQCluster
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                KubernetesClusterId = k8sClusterId,
                Name = name,
                Namespace = ns,
                RabbitMQVersion = ParseVersionFromImage(image),
                Replicas = replicas,
                StorageSize = storageSize,
                StorageClass = storageClass,
                // A StatefulSet exists, so the broker is deployed. ReconcileStatusAsync
                // corrects this from readyReplicas on the next refresh.
                Status = RabbitMQClusterStatus.Running,
                IsOperatorManaged = false,
                StatefulSetName = name,
                ServiceName = spec.TryGetProperty("serviceName", out JsonElement svc) ? svc.GetString() : null,
                CredentialsSecretName = secretName,
                CredentialsUsernameKey = usernameKey,
                CredentialsPasswordKey = passwordKey,
                AdminUsername = literalUsername
            };
        }
    }

    /// <summary>True when a RabbitmqCluster CR owns this object, i.e. the cluster operator created it.</summary>
    private static bool IsOwnedByRabbitmqCluster(JsonElement metadata)
    {
        if (!metadata.TryGetProperty("ownerReferences", out JsonElement owners)
            || owners.ValueKind != JsonValueKind.Array)
            return false;

        foreach (JsonElement owner in owners.EnumerateArray())
        {
            if (owner.TryGetProperty("kind", out JsonElement kind)
                && string.Equals(kind.GetString(), "RabbitmqCluster", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Picks the container actually running the broker. A container named "rabbitmq" wins
    /// outright; otherwise the image name decides. Sidecars that merely mention rabbitmq —
    /// most commonly the Prometheus exporter — are excluded, since adopting one would point
    /// every exec at a pod that has no rabbitmqctl.
    /// </summary>
    private static JsonElement? FindBrokerContainer(JsonElement stsSpec)
    {
        if (!stsSpec.TryGetProperty("template", out JsonElement template)
            || !template.TryGetProperty("spec", out JsonElement podSpec)
            || !podSpec.TryGetProperty("containers", out JsonElement containers)
            || containers.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement? candidate = null;

        foreach (JsonElement c in containers.EnumerateArray())
        {
            string cName = c.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
            string image = c.TryGetProperty("image", out JsonElement i) ? i.GetString() ?? "" : "";

            if (image.Contains("exporter", StringComparison.OrdinalIgnoreCase)
                || image.Contains("prometheus", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(cName, "rabbitmq", StringComparison.OrdinalIgnoreCase))
                return c;

            if (image.Contains("rabbitmq", StringComparison.OrdinalIgnoreCase))
                candidate ??= c;
        }

        return candidate;
    }

    /// <summary>
    /// Locates the admin credentials by reading the broker container's environment. Returns the
    /// referenced Secret plus the keys holding username and password; the username is returned
    /// as a literal instead when the chart passes it inline (bitnami/rabbitmq sets RABBITMQ_USERNAME
    /// as a plain value and only the password as a secretKeyRef).
    /// </summary>
    private static (string? SecretName, string? UsernameKey, string? PasswordKey, string? LiteralUsername)
        ReadCredentialRefs(JsonElement container)
    {
        if (!container.TryGetProperty("env", out JsonElement env) || env.ValueKind != JsonValueKind.Array)
            return (null, null, null, null);

        string[] passwordVars = ["RABBITMQ_PASSWORD", "RABBITMQ_DEFAULT_PASS", "RABBITMQ_ADMIN_PASSWORD"];
        string[] usernameVars = ["RABBITMQ_USERNAME", "RABBITMQ_DEFAULT_USER", "RABBITMQ_ADMIN_USER"];

        string? secretName = null, usernameKey = null, passwordKey = null, literalUsername = null;

        foreach (JsonElement e in env.EnumerateArray())
        {
            string varName = e.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
            bool isPassword = passwordVars.Contains(varName, StringComparer.OrdinalIgnoreCase);
            bool isUsername = usernameVars.Contains(varName, StringComparer.OrdinalIgnoreCase);
            if (!isPassword && !isUsername) continue;

            (string? refSecret, string? refKey) = ReadSecretKeyRef(e);

            if (isPassword && refSecret is not null)
            {
                secretName ??= refSecret;
                passwordKey = refKey;
            }
            else if (isUsername)
            {
                if (refSecret is not null)
                {
                    secretName ??= refSecret;
                    usernameKey = refKey;
                }
                else if (e.TryGetProperty("value", out JsonElement v) && v.GetString() is string literal
                         && !string.IsNullOrWhiteSpace(literal))
                {
                    literalUsername = literal;
                }
            }
        }

        return (secretName, usernameKey, passwordKey, literalUsername);
    }

    /// <summary>Extracts valueFrom.secretKeyRef from an env var entry, if present.</summary>
    private static (string? SecretName, string? Key) ReadSecretKeyRef(JsonElement envVar)
    {
        if (!envVar.TryGetProperty("valueFrom", out JsonElement from)
            || !from.TryGetProperty("secretKeyRef", out JsonElement keyRef))
            return (null, null);

        string? name = keyRef.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
        string? key = keyRef.TryGetProperty("key", out JsonElement k) ? k.GetString() : null;
        return (name, key);
    }

    /// <summary>Reads storage size and class from the StatefulSet's first volumeClaimTemplate.</summary>
    private static (string StorageSize, string? StorageClass) ReadFirstVolumeClaim(JsonElement stsSpec)
    {
        if (!stsSpec.TryGetProperty("volumeClaimTemplates", out JsonElement templates)
            || templates.ValueKind != JsonValueKind.Array)
            return ("unknown", null);

        foreach (JsonElement t in templates.EnumerateArray())
        {
            if (!t.TryGetProperty("spec", out JsonElement spec)) continue;

            string size = "unknown";
            if (spec.TryGetProperty("resources", out JsonElement res)
                && res.TryGetProperty("requests", out JsonElement req)
                && req.TryGetProperty("storage", out JsonElement s)
                && s.GetString() is string sv)
                size = sv;

            string? sc = spec.TryGetProperty("storageClassName", out JsonElement scEl) ? scEl.GetString() : null;
            return (size, sc);
        }

        return ("unknown", null);
    }

    /// <summary>
    /// Extracts a version from an image reference. Takes the text after the LAST colon so a
    /// registry port (host:5000/rabbitmq:3.13) isn't mistaken for the tag, then drops any
    /// distribution suffix ("3.13-management", "3.13.7-debian-12-r0"). Digest-pinned images
    /// carry no version, so they report as unknown rather than a truncated hash.
    /// </summary>
    private static string ParseVersionFromImage(string image)
    {
        if (string.IsNullOrWhiteSpace(image) || image.Contains('@')) return "unknown";

        int colon = image.LastIndexOf(':');
        if (colon < 0 || colon == image.Length - 1) return "unknown";

        string tag = image[(colon + 1)..];

        // A slash after the colon means it was a registry port, not a tag.
        if (tag.Contains('/')) return "unknown";

        int dash = tag.IndexOf('-');
        return dash > 0 ? tag[..dash] : tag;
    }

    // ── Live K8s status ───────────────────────────────────────────────────────

    public async Task<RabbitMQClusterInfo?> GetLiveStatusAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQCluster cluster = await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");

        try
        {
            Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);

            // External brokers have no CR to read conditions from; readiness comes straight
            // off the StatefulSet instead.
            if (!cluster.IsOperatorManaged)
            {
                string stsJson = await client.GetJsonAsync(
                    $"statefulset/{cluster.StatefulSetName ?? cluster.Name}",
                    cluster.Namespace, ct: ct);

                return ParseStatefulSetStatus(stsJson, cluster.Name, cluster.Namespace);
            }

            string json = await client.GetJsonAsync(
                $"rabbitmqcluster/{cluster.Name}", cluster.Namespace, ct: ct);

            return ParseClusterStatus(json, cluster.Name, cluster.Namespace);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reconciles the EntKube status of a cluster against live K8s state.
    /// Call from a background poll or after user-triggered refresh.
    /// </summary>
    public async Task ReconcileStatusAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQClusterInfo? info = await GetLiveStatusAsync(tenantId, clusterId, ct);
        if (info is null) return;

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQCluster cluster = await db.RabbitMQClusters
            .FirstOrDefaultAsync(c => c.Id == clusterId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");

        // Availability is the health signal: it means the broker is serving. Replicas not all
        // being ready is a rolling restart, a pod reschedule or a scale-up in progress — normal
        // operation, not a failure. Treating it as one marked healthy, usable clusters Failed,
        // and they stayed that way because the poller used to skip Failed clusters entirely.
        if (info.ClusterAvailable)
        {
            cluster.Status = RabbitMQClusterStatus.Running;
            cluster.LastError = info.AllReplicasReady
                ? null
                : "Serving, but not every replica is ready — a restart or scale-up may be in progress.";
        }
        else if (cluster.Status != RabbitMQClusterStatus.Creating)
        {
            cluster.Status = RabbitMQClusterStatus.Failed;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Reconciles the status of every non-deleting RabbitMQ cluster against the live
    /// cluster state. Called on an interval by the background status poller so clusters
    /// don't get stuck in "Creating" when the operator finishes out of band.
    /// </summary>
    /// <summary>
    /// One tenant's brokers that a status poll should look at. Public and static so the scoping is
    /// assertable without a cluster; see <c>ReconcileSweepTenancyTests</c>.
    /// </summary>
    public static IQueryable<RabbitMQCluster> ReconcilableFor(DataServicesDbContext db, Guid tenantId)
        => db.RabbitMQClusters
            .Where(c => c.TenantId == tenantId && c.Status != RabbitMQClusterStatus.Deleting);

    public async Task ReconcileAllAsync(CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        // One tenant at a time, outermost (docs/decomposition.md §4.0.1.2). The brokers were
        // selected across the installation and each one's tenant taken off its own row, which is
        // the tenant ReconcileStatusAsync then reaches the cluster as.
        foreach (Guid tenantId in await db.Tenants.Select(x => x.Id).ToListAsync(ct))
        {
            if (ct.IsCancellationRequested) break;

            // Failed must be included: it is a verdict from a previous poll, not a terminal state.
            // Excluding it meant a cluster marked Failed by a transient blip could never be observed
            // recovering, so the badge stayed wrong until someone hit "Refresh Status" by hand.
            // Only Deleting is skipped — that one is mid-teardown and owned by DeleteClusterAsync.
            List<Guid> clusterIds = await ReconcilableFor(db, tenantId).Select(c => c.Id).ToListAsync(ct);

            foreach (Guid clusterId in clusterIds)
            {
                if (ct.IsCancellationRequested) break;
                try { await ReconcileStatusAsync(tenantId, clusterId, ct); }
                catch { /* cluster unreachable — leave status as-is */ }
            }
        }
    }

    // ── Admin credentials ─────────────────────────────────────────────────────

    /// <summary>
    /// Reads the admin username and password from the broker's K8s Secret.
    ///
    /// For operator-managed clusters the secret is always {cluster-name}-default-user with
    /// username/password keys. For external brokers the secret and keys were recorded at
    /// discovery time from the broker container's environment, since chart naming varies;
    /// the username may be a literal there rather than a secret key.
    /// </summary>
    public async Task<(string Username, string Password)?> GetAdminCredentialsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQCluster cluster = await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");

        Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);

        if (cluster.IsOperatorManaged)
        {
            string secretName = $"{cluster.Name}-default-user";

            string? opUsername = await client.GetSecretValueAsync(secretName, "username", cluster.Namespace, ct);
            string? opPassword = await client.GetSecretValueAsync(secretName, "password", cluster.Namespace, ct);

            if (opUsername is null || opPassword is null) return null;
            return (opUsername, opPassword);
        }

        if (cluster.CredentialsSecretName is null || cluster.CredentialsPasswordKey is null)
            return null;

        string? password = await client.GetSecretValueAsync(
            cluster.CredentialsSecretName, cluster.CredentialsPasswordKey, cluster.Namespace, ct);

        if (password is null) return null;

        string? username = cluster.CredentialsUsernameKey is not null
            ? await client.GetSecretValueAsync(
                cluster.CredentialsSecretName, cluster.CredentialsUsernameKey, cluster.Namespace, ct)
            : cluster.AdminUsername;

        // Neither a secret key nor an inline value — the chart relied on the image default.
        username ??= "guest";

        return (username, password);
    }

    // ── Credential vault sync ─────────────────────────────────────────────────

    /// <summary>
    /// Reads the admin credentials from the operator-created K8s secret and stores
    /// them encrypted in the tenant vault. Safe to call multiple times — overwrites
    /// the previous values. Throws if the K8s secret is not yet available.
    /// </summary>
    public async Task SyncCredentialsToVaultAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        (string Username, string Password)? creds = await GetAdminCredentialsAsync(tenantId, clusterId, ct);

        if (creds is null)
            throw new InvalidOperationException(
                "The operator secret is not yet available. The cluster may still be initializing.");

        await vaultService.SetRabbitMQClusterSecretAsync(tenantId, clusterId, "RABBITMQ_USERNAME", creds.Value.Username, ct);
        await vaultService.SetRabbitMQClusterSecretAsync(tenantId, clusterId, "RABBITMQ_PASSWORD", creds.Value.Password, ct);
    }

    /// <summary>
    /// Returns admin credentials from the vault (encrypted-at-rest).
    /// Returns null if they have not been synced yet.
    /// </summary>
    public async Task<(string Username, string Password)?> GetVaultCredentialsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        string? username = await vaultService.GetRabbitMQClusterSecretValueAsync(
            tenantId, clusterId, "RABBITMQ_USERNAME", ct);
        string? password = await vaultService.GetRabbitMQClusterSecretValueAsync(
            tenantId, clusterId, "RABBITMQ_PASSWORD", ct);

        if (username is null || password is null) return null;
        return (username, password);
    }

    // ── Backup / Restore ──────────────────────────────────────────────────────

    public async Task<List<RabbitMQBackup>> GetBackupsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        return await db.RabbitMQBackups
            .Include(b => b.StorageLink)
            .Where(b => b.TenantId == tenantId && b.RabbitMQClusterId == clusterId)
            .OrderByDescending(b => b.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Exports the full broker definitions (vhosts, exchanges, queues, bindings, policies,
    /// users, permissions) via rabbitmqctl on the primary pod and uploads to S3.
    /// </summary>
    public async Task<RabbitMQBackup> CreateBackupAsync(
        Guid tenantId, Guid clusterId, Guid storageLinkId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQCluster cluster = await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");

        StorageLink storageLink = await db.StorageLinks
            .FirstOrDefaultAsync(s => s.Id == storageLinkId && s.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Storage link not found.");

        RabbitMQBackup backup = new()
        {
            Id = Guid.NewGuid(),
            RabbitMQClusterId = clusterId,
            TenantId = tenantId,
            StorageLinkId = storageLinkId,
            ObjectKey = $"rabbitmq/{cluster.Name}/{DateTime.UtcNow:yyyyMMdd-HHmmss}.json",
            ClusterName = cluster.Name,
            Status = RabbitMQBackupStatus.Creating
        };

        db.RabbitMQBackups.Add(backup);
        await db.SaveChangesAsync(ct);

        try
        {
            Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);
            string primaryPod = cluster.PrimaryPodName;

            // rabbitmqctl export_definitions - writes the JSON definitions to stdout.
            string json = await client.RunCommandOnPodAsync(
                primaryPod, cluster.Namespace,
                ["rabbitmqctl", "export_definitions", "-"], ChangeIntent.Read, ct: ct);

            byte[] data = Encoding.UTF8.GetBytes(json);
            await UploadToS3Async(tenantId, storageLink, backup.ObjectKey, data, ct);

            backup.SizeBytes = data.Length;
            backup.Status = RabbitMQBackupStatus.Ready;
            backup.CompletedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            backup.Status = RabbitMQBackupStatus.Failed;
            backup.LastError = ex.Message;
        }

        using DataServicesDbContext db2 = dbFactory.CreateDbContext();
        db2.RabbitMQBackups.Update(backup);
        await db2.SaveChangesAsync(ct);

        // Prune oldest backups if over the limit.
        await PruneBackupsAsync(tenantId, clusterId, cluster.MaxBackups, ct);

        return backup;
    }

    /// <summary>
    /// Restores broker definitions from an S3 backup into the target cluster.
    /// Pipes the definitions JSON to rabbitmqctl import_definitions - on the primary pod.
    /// Existing topology that conflicts with the definitions will be overwritten.
    /// </summary>
    public async Task RestoreBackupAsync(
        Guid tenantId, Guid backupId, Guid? targetClusterId = null, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQBackup backup = await db.RabbitMQBackups
            .Include(b => b.Cluster).ThenInclude(c => c.KubernetesCluster)
            .Include(b => b.StorageLink)
            .FirstOrDefaultAsync(b => b.Id == backupId && b.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Backup not found.");

        if (backup.StorageLink is null)
            throw new InvalidOperationException("The storage link for this backup has been deleted and cannot be restored.");

        // Allow restoring into a different cluster (cross-environment migration).
        RabbitMQCluster cluster = targetClusterId.HasValue
            ? await db.RabbitMQClusters
                .Include(c => c.KubernetesCluster)
                .FirstOrDefaultAsync(c => c.Id == targetClusterId.Value && c.TenantId == tenantId, ct)
                ?? throw new InvalidOperationException("Target cluster not found.")
            : backup.Cluster;

        byte[] data = await DownloadFromS3Async(tenantId, backup.StorageLink, backup.ObjectKey, ct);
        string json = Encoding.UTF8.GetString(data);

        Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);
        string primaryPod = cluster.PrimaryPodName;

        // rabbitmqctl import_definitions - reads JSON from stdin.
        await client.RunCommandOnPodWithStdinAsync(
            primaryPod, cluster.Namespace,
            ["rabbitmqctl", "import_definitions", "-"],
            json, ChangeIntent.Change, ct);
    }

    public async Task DeleteBackupAsync(Guid tenantId, Guid backupId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQBackup backup = await db.RabbitMQBackups
            .Include(b => b.StorageLink)
            .FirstOrDefaultAsync(b => b.Id == backupId && b.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Backup not found.");

        if (backup.StorageLink is not null)
        {
            try { await DeleteFromS3Async(tenantId, backup.StorageLink, backup.ObjectKey, ct); }
            catch { /* best-effort; remove the DB record even if S3 delete fails */ }
        }

        db.RabbitMQBackups.Remove(backup);
        await db.SaveChangesAsync(ct);
    }

    // ── External brokers: rabbitmqctl control channel ─────────────────────────
    //
    // An external broker has no topology CRs to apply and its management API is not reachable
    // from the EntKube process, so every topology read and write goes through rabbitmqctl on
    // the broker pod. That covers vhosts, users and permissions outright. Queues, exchanges and
    // bindings have no rabbitmqctl create verb, so those are created by importing a partial
    // definitions document — the same mechanism restore already uses.

    /// <summary>
    /// Runs rabbitmqctl on the broker pod and returns stdout.
    ///
    /// Bounded rather than left to run indefinitely: every one of these is a listing or a small
    /// topology change that finishes in well under a second, and they are issued while a page is
    /// waiting. An exec against an unreachable API server never completes on its own, which would
    /// leave the caller — and the panel that awaited it — hanging with no way out but a reload.
    /// </summary>
    private async Task<string> RunCtlAsync(
        RabbitMQCluster cluster, IReadOnlyList<string> args, ChangeIntent intent,
        CancellationToken ct, int timeoutSeconds = 60)
    {
        List<string> command = ["rabbitmqctl", .. args];
        return await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).RunCommandOnPodAsync(
            cluster.PrimaryPodName, cluster.Namespace, command, intent,
             ct: ct, timeoutSeconds: timeoutSeconds);
    }

    /// <summary>
    /// Runs a rabbitmqctl listing with JSON output and returns the rows. rabbitmqctl may print
    /// human-readable status lines ahead of the payload, so the array is located in the output
    /// rather than assumed to start at the first byte.
    /// </summary>
    private async Task<List<JsonElement>> RunCtlListAsync(
        RabbitMQCluster cluster, IReadOnlyList<string> args, CancellationToken ct)
    {
        // A listing by construction: this appends --formatter json and parses an array out of
        // the result. Nothing reaches rabbitmqctl through here that is not a list_* verb.
        string raw = await RunCtlAsync(cluster, [.. args, "--formatter", "json"], ChangeIntent.Read, ct);

        int start = raw.IndexOf('[');
        int end = raw.LastIndexOf(']');
        if (start < 0 || end <= start) return [];

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw[start..(end + 1)]);
            // Clone so the elements outlive the document.
            return [.. doc.RootElement.EnumerateArray().Select(e => e.Clone())];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Imports a partial definitions document. RabbitMQ treats absent top-level keys as
    /// "nothing to do", so a document containing only queues (or only exchanges, or only
    /// bindings) creates just those objects and leaves the rest of the broker untouched.
    /// </summary>
    private async Task ImportPartialDefinitionsAsync(
        RabbitMQCluster cluster, string definitionsJson, CancellationToken ct)
    {
        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).RunCommandOnPodWithStdinAsync(
            cluster.PrimaryPodName, cluster.Namespace,
            ["rabbitmqctl", "import_definitions", "-"],
            definitionsJson, ChangeIntent.Change, ct);
    }

    private async Task<List<string>> ListExternalVhostsAsync(RabbitMQCluster cluster, CancellationToken ct)
    {
        List<JsonElement> rows = await RunCtlListAsync(cluster, ["list_vhosts", "name"], ct);
        return [.. rows.Select(r => CtlString(r, "name")).Where(v => v.Length > 0)];
    }

    private static string CtlString(JsonElement row, string field) =>
        row.TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static bool CtlBool(JsonElement row, string field) =>
        row.TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Reads a numeric rabbitmqctl column. Counters are absent on a queue that has never seen
    /// traffic and null on one whose stats the broker has not collected yet, both of which mean
    /// zero here rather than an error.
    /// </summary>
    private static long CtlLong(JsonElement row, string field) =>
        row.TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt64(out long n) ? n : 0;

    /// <summary>
    /// Builds the delete handle for a topology object on an external broker. Operator-managed
    /// objects are addressed by their K8s object name; external ones have none, so the
    /// (vhost, object) pair travels in that same slot. Both halves are base64 so the ':'
    /// separator stays unambiguous — vhost and object names may contain almost any character,
    /// and the default vhost is literally "/".
    /// </summary>
    private static string ExternalHandle(string vhost, string name) =>
        $"ext:{B64(vhost)}:{B64(name)}";

    private static (string Vhost, string Name) ParseExternalHandle(string handle)
    {
        string[] parts = handle.Split(':');

        if (parts.Length != 3 || parts[0] != "ext")
            throw new InvalidOperationException($"'{handle}' is not an external topology handle.");

        return (Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])),
                Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])));
    }

    /// <summary>Thrown for operations that RabbitMQ exposes no CLI verb for on an external broker.</summary>
    private static InvalidOperationException NoCliVerb(string what) =>
        new($"RabbitMQ offers no rabbitmqctl command to {what}, and this broker is not "
            + "operator-managed, so EntKube cannot do it. Use the RabbitMQ management UI.");

    // ── Topology — Vhosts ─────────────────────────────────────────────────────

    public async Task<List<RabbitMQVhostInfo>> GetVhostsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            return [.. (await ListExternalVhostsAsync(cluster, ct))
                .Select(v => new RabbitMQVhostInfo
                {
                    K8sName = ExternalHandle(v, v),
                    VhostName = v
                })];
        }

        string json = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
            "vhosts.rabbitmq.com", cluster.Namespace,
            $"rabbitmq.com/cluster={cluster.Name}", ct);
        return ParseTopologyItems(json, item =>
        {
            string k8sName = GetSpecField(item, "metadata", "name") ?? "";
            string vhostName = GetSpecField(item, "spec", "name") ?? k8sName;
            return new RabbitMQVhostInfo { K8sName = k8sName, VhostName = vhostName };
        });
    }

    public async Task CreateVhostAsync(
        Guid tenantId, Guid clusterId, string vhostName, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            await RunCtlAsync(cluster, ["add_vhost", vhostName], ChangeIntent.Change, ct);
            return;
        }

        string k8sName = ToK8sName(cluster.Name, "vh", vhostName);
        string manifest = $"""
            apiVersion: rabbitmq.com/v1beta1
            kind: Vhost
            metadata:
              name: {k8sName}
              namespace: {cluster.Namespace}
              labels:
                rabbitmq.com/cluster: {cluster.Name}
            spec:
              name: {vhostName}
              rabbitmqClusterReference:
                name: {cluster.Name}
                namespace: {cluster.Namespace}
            """;
        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    public async Task DeleteVhostAsync(
        Guid tenantId, Guid clusterId, string k8sName, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            (_, string vhost) = ParseExternalHandle(k8sName);
            await RunCtlAsync(cluster, ["delete_vhost", vhost], ChangeIntent.Change, ct);
            return;
        }

        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).DeleteManifestAsync("vhost", k8sName, cluster.Namespace,
             ct);
    }

    // ── Topology — Queues ─────────────────────────────────────────────────────

    public async Task<List<RabbitMQQueueInfo>> GetQueuesAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            // list_queues is scoped to one vhost at a time, so walk them.
            List<RabbitMQQueueInfo> queues = [];

            foreach (string vhost in await ListExternalVhostsAsync(cluster, ct))
            {
                List<JsonElement> rows = await RunCtlListAsync(cluster,
                    ["list_queues", "--vhost", vhost, "name", "type", "durable", "auto_delete"], ct);

                queues.AddRange(rows.Select(r => new RabbitMQQueueInfo
                {
                    K8sName = ExternalHandle(vhost, CtlString(r, "name")),
                    QueueName = CtlString(r, "name"),
                    Vhost = vhost,
                    QueueType = CtlString(r, "type") is { Length: > 0 } t ? t : "classic",
                    Durable = CtlBool(r, "durable"),
                    AutoDelete = CtlBool(r, "auto_delete")
                }));
            }

            return queues;
        }

        string json = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
            "queues.rabbitmq.com", cluster.Namespace,
            $"rabbitmq.com/cluster={cluster.Name}", ct);
        return ParseTopologyItems(json, item => new RabbitMQQueueInfo
        {
            K8sName = GetSpecField(item, "metadata", "name") ?? "",
            QueueName = GetSpecField(item, "spec", "name") ?? "",
            Vhost = GetSpecField(item, "spec", "vhost") ?? "/",
            QueueType = GetSpecField(item, "spec", "type") ?? "quorum",
            Durable = GetSpecBool(item, "spec", "durable") ?? true,
            AutoDelete = GetSpecBool(item, "spec", "autoDelete") ?? false
        });
    }

    /// <summary>
    /// Reads live per-queue counters for every vhost on the broker.
    ///
    /// Always goes through rabbitmqctl, for both operator-managed and adopted brokers: the
    /// topology CRDs describe what a queue should be, not how much is sitting in it, and the
    /// Prometheus plugin aggregates the per-queue series away by default.
    /// </summary>
    public async Task<List<RabbitMQQueueStats>> GetQueueStatsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        List<RabbitMQQueueStats> stats = [];

        foreach (string vhost in await ListExternalVhostsAsync(cluster, ct))
        {
            List<JsonElement> rows = await ListQueueStatRowsAsync(cluster, vhost, ct);

            stats.AddRange(rows.Select(r => new RabbitMQQueueStats
            {
                QueueName              = CtlString(r, "name"),
                Vhost                  = vhost,
                QueueType              = CtlString(r, "type") is { Length: > 0 } t ? t : "classic",
                Messages               = CtlLong(r, "messages"),
                MessagesReady          = CtlLong(r, "messages_ready"),
                MessagesUnacknowledged = CtlLong(r, "messages_unacknowledged"),
                MessageBytes           = CtlLong(r, "message_bytes"),
                Consumers              = (int)CtlLong(r, "consumers"),
                MemoryBytes            = CtlLong(r, "memory"),
                State                  = CtlString(r, "state"),
            }));
        }

        return [.. stats.OrderByDescending(s => s.Messages).ThenBy(s => s.QueueName)];
    }

    /// <summary>
    /// Lists one vhost's queues with their counters, retrying on a reduced column set.
    ///
    /// rabbitmqctl rejects the whole command if any single column is unknown to the broker, and
    /// the optional columns here have moved between RabbitMQ versions. Falling back to the
    /// columns that have always existed keeps depth visible on a broker that refuses the rest,
    /// rather than failing the panel outright.
    /// </summary>
    private async Task<List<JsonElement>> ListQueueStatRowsAsync(
        RabbitMQCluster cluster, string vhost, CancellationToken ct)
    {
        string[] full =
        [
            "list_queues", "--vhost", vhost,
            "name", "type", "messages", "messages_ready", "messages_unacknowledged",
            "message_bytes", "consumers", "memory", "state"
        ];

        try
        {
            return await RunCtlListAsync(cluster, full, ct);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex,
                "list_queues with full column set failed on {Cluster} vhost {Vhost}; retrying reduced",
                cluster.Name, vhost);

            return await RunCtlListAsync(cluster,
                ["list_queues", "--vhost", vhost,
                 "name", "messages", "messages_ready", "messages_unacknowledged", "consumers"], ct);
        }
    }

    public async Task CreateQueueAsync(
        Guid tenantId, Guid clusterId, string vhost, string name,
        string type, bool durable, bool autoDelete, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            string definitions = JsonSerializer.Serialize(new
            {
                queues = new[]
                {
                    new
                    {
                        name,
                        vhost,
                        durable,
                        auto_delete = autoDelete,
                        arguments = new Dictionary<string, string> { ["x-queue-type"] = type }
                    }
                }
            });

            await ImportPartialDefinitionsAsync(cluster, definitions, ct);
            return;
        }

        string k8sName = ToK8sName(cluster.Name, "q", name);
        string manifest = $"""
            apiVersion: rabbitmq.com/v1beta1
            kind: Queue
            metadata:
              name: {k8sName}
              namespace: {cluster.Namespace}
              labels:
                rabbitmq.com/cluster: {cluster.Name}
            spec:
              name: {name}
              vhost: {vhost}
              type: {type}
              durable: {durable.ToString().ToLower()}
              autoDelete: {autoDelete.ToString().ToLower()}
              rabbitmqClusterReference:
                name: {cluster.Name}
                namespace: {cluster.Namespace}
            """;
        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    public async Task DeleteQueueAsync(
        Guid tenantId, Guid clusterId, string k8sName, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            (string vhost, string queue) = ParseExternalHandle(k8sName);
            await RunCtlAsync(cluster, ["delete_queue", "--vhost", vhost, queue], ChangeIntent.Change, ct);
            return;
        }

        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).DeleteManifestAsync("queue", k8sName, cluster.Namespace,
             ct);
    }

    // ── Topology — Exchanges ──────────────────────────────────────────────────

    public async Task<List<RabbitMQExchangeInfo>> GetExchangesAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            List<RabbitMQExchangeInfo> exchanges = [];

            foreach (string vhost in await ListExternalVhostsAsync(cluster, ct))
            {
                List<JsonElement> rows = await RunCtlListAsync(cluster,
                    ["list_exchanges", "--vhost", vhost, "name", "type", "durable", "auto_delete"], ct);

                exchanges.AddRange(rows
                    // The broker's built-in exchanges include one with an empty name (the
                    // default exchange); it isn't addressable topology, so leave it out.
                    .Where(r => CtlString(r, "name").Length > 0)
                    .Select(r => new RabbitMQExchangeInfo
                    {
                        K8sName = ExternalHandle(vhost, CtlString(r, "name")),
                        ExchangeName = CtlString(r, "name"),
                        Vhost = vhost,
                        ExchangeType = CtlString(r, "type") is { Length: > 0 } t ? t : "direct",
                        Durable = CtlBool(r, "durable"),
                        AutoDelete = CtlBool(r, "auto_delete")
                    }));
            }

            return exchanges;
        }

        string json = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
            "exchanges.rabbitmq.com", cluster.Namespace,
            $"rabbitmq.com/cluster={cluster.Name}", ct);
        return ParseTopologyItems(json, item => new RabbitMQExchangeInfo
        {
            K8sName = GetSpecField(item, "metadata", "name") ?? "",
            ExchangeName = GetSpecField(item, "spec", "name") ?? "",
            Vhost = GetSpecField(item, "spec", "vhost") ?? "/",
            ExchangeType = GetSpecField(item, "spec", "type") ?? "direct",
            Durable = GetSpecBool(item, "spec", "durable") ?? true,
            AutoDelete = GetSpecBool(item, "spec", "autoDelete") ?? false
        });
    }

    public async Task CreateExchangeAsync(
        Guid tenantId, Guid clusterId, string vhost, string name,
        string type, bool durable, bool autoDelete, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            string definitions = JsonSerializer.Serialize(new
            {
                exchanges = new[]
                {
                    new
                    {
                        name,
                        vhost,
                        type,
                        durable,
                        auto_delete = autoDelete,
                        arguments = new Dictionary<string, string>()
                    }
                }
            });

            await ImportPartialDefinitionsAsync(cluster, definitions, ct);
            return;
        }

        string k8sName = ToK8sName(cluster.Name, "ex", name);
        string manifest = $"""
            apiVersion: rabbitmq.com/v1beta1
            kind: Exchange
            metadata:
              name: {k8sName}
              namespace: {cluster.Namespace}
              labels:
                rabbitmq.com/cluster: {cluster.Name}
            spec:
              name: {name}
              vhost: {vhost}
              type: {type}
              durable: {durable.ToString().ToLower()}
              autoDelete: {autoDelete.ToString().ToLower()}
              rabbitmqClusterReference:
                name: {cluster.Name}
                namespace: {cluster.Namespace}
            """;
        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    public async Task DeleteExchangeAsync(
        Guid tenantId, Guid clusterId, string k8sName, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct)) throw NoCliVerb("delete an exchange");

        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).DeleteManifestAsync("exchange", k8sName, cluster.Namespace,
             ct);
    }

    // ── Topology — Routing bindings (exchange→queue/exchange) ─────────────────

    public async Task<List<RabbitMQRoutingBindingInfo>> GetRoutingBindingsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            List<RabbitMQRoutingBindingInfo> bindings = [];

            foreach (string vhost in await ListExternalVhostsAsync(cluster, ct))
            {
                List<JsonElement> rows = await RunCtlListAsync(cluster,
                    ["list_bindings", "--vhost", vhost,
                     "source_name", "destination_name", "destination_kind", "routing_key"], ct);

                bindings.AddRange(rows
                    // Every queue has an implicit binding from the default exchange; those have
                    // an empty source and can't be managed, so they aren't shown.
                    .Where(r => CtlString(r, "source_name").Length > 0)
                    .Select(r => new RabbitMQRoutingBindingInfo
                    {
                        K8sName = ExternalHandle(vhost,
                            $"{CtlString(r, "source_name")}→{CtlString(r, "destination_name")}"),
                        Source = CtlString(r, "source_name"),
                        Destination = CtlString(r, "destination_name"),
                        DestinationType = CtlString(r, "destination_kind") is { Length: > 0 } k ? k : "queue",
                        Vhost = vhost,
                        RoutingKey = CtlString(r, "routing_key")
                    }));
            }

            return bindings;
        }

        string json = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
            "bindings.rabbitmq.com", cluster.Namespace,
            $"rabbitmq.com/cluster={cluster.Name}", ct);
        return ParseTopologyItems(json, item => new RabbitMQRoutingBindingInfo
        {
            K8sName = GetSpecField(item, "metadata", "name") ?? "",
            Source = GetSpecField(item, "spec", "source") ?? "",
            Destination = GetSpecField(item, "spec", "destination") ?? "",
            DestinationType = GetSpecField(item, "spec", "destinationType") ?? "queue",
            Vhost = GetSpecField(item, "spec", "vhost") ?? "/",
            RoutingKey = GetSpecField(item, "spec", "routingKey") ?? ""
        });
    }

    public async Task CreateRoutingBindingAsync(
        Guid tenantId, Guid clusterId,
        string vhost, string source, string destination, string destType, string routingKey,
        CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            string definitions = JsonSerializer.Serialize(new
            {
                bindings = new[]
                {
                    new
                    {
                        source,
                        vhost,
                        destination,
                        destination_type = destType,
                        routing_key = routingKey,
                        arguments = new Dictionary<string, string>()
                    }
                }
            });

            await ImportPartialDefinitionsAsync(cluster, definitions, ct);
            return;
        }

        string k8sName = ToK8sName(cluster.Name, "b", $"{source}-{destination}");
        string manifest = $"""
            apiVersion: rabbitmq.com/v1beta1
            kind: Binding
            metadata:
              name: {k8sName}
              namespace: {cluster.Namespace}
              labels:
                rabbitmq.com/cluster: {cluster.Name}
            spec:
              source: {source}
              destination: {destination}
              destinationType: {destType}
              vhost: {vhost}
              routingKey: {routingKey}
              rabbitmqClusterReference:
                name: {cluster.Name}
                namespace: {cluster.Namespace}
            """;
        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    public async Task DeleteRoutingBindingAsync(
        Guid tenantId, Guid clusterId, string k8sName, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct)) throw NoCliVerb("unbind a queue or exchange");

        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).DeleteManifestAsync("binding", k8sName, cluster.Namespace,
             ct);
    }

    // ── Cascade delete ────────────────────────────────────────────────────────

    /// <summary>
    /// Lists the topology CRDs that would be cascade-deleted along with the target, in the
    /// order they must be removed (bindings → queues/exchanges → permissions). The target
    /// itself is not included. <paramref name="targetKind"/> is "vhost", "queue" or "exchange";
    /// for "queue"/"exchange" <paramref name="name"/> is the resource name and
    /// <paramref name="vhost"/> its vhost, for "vhost" both are the vhost path. Bindings have
    /// no dependents.
    /// </summary>
    public async Task<List<RabbitMQCascadeItem>> GetCascadeDependentsAsync(
        Guid tenantId, Guid clusterId, string targetKind, string vhost, string name,
        CancellationToken ct = default)
    {
        List<RabbitMQCascadeItem> dependents = [];

        if (targetKind == "vhost")
        {
            List<RabbitMQRoutingBindingInfo> bindings = await GetRoutingBindingsAsync(tenantId, clusterId, ct);
            List<RabbitMQQueueInfo> queues = await GetQueuesAsync(tenantId, clusterId, ct);
            List<RabbitMQExchangeInfo> exchanges = await GetExchangesAsync(tenantId, clusterId, ct);
            List<RabbitMQPermissionInfo> permissions = await GetPermissionsAsync(tenantId, clusterId, ct);

            foreach (RabbitMQRoutingBindingInfo b in bindings.Where(b => b.Vhost == name))
                dependents.Add(new() { Kind = "binding", K8sName = b.K8sName, Display = $"{b.Source} → {b.Destination}" });
            foreach (RabbitMQQueueInfo q in queues.Where(q => q.Vhost == name))
                dependents.Add(new() { Kind = "queue", K8sName = q.K8sName, Display = q.QueueName });
            foreach (RabbitMQExchangeInfo ex in exchanges.Where(ex => ex.Vhost == name))
                dependents.Add(new() { Kind = "exchange", K8sName = ex.K8sName, Display = ex.ExchangeName });
            foreach (RabbitMQPermissionInfo p in permissions.Where(p => p.Vhost == name))
                dependents.Add(new() { Kind = "permission", K8sName = p.K8sName, Display = $"{p.User} @ {p.Vhost}" });
        }
        else if (targetKind == "exchange")
        {
            List<RabbitMQRoutingBindingInfo> bindings = await GetRoutingBindingsAsync(tenantId, clusterId, ct);
            foreach (RabbitMQRoutingBindingInfo b in bindings.Where(b => b.Vhost == vhost &&
                (b.Source == name || (b.Destination == name && b.DestinationType == "exchange"))))
                dependents.Add(new() { Kind = "binding", K8sName = b.K8sName, Display = $"{b.Source} → {b.Destination}" });
        }
        else if (targetKind == "queue")
        {
            List<RabbitMQRoutingBindingInfo> bindings = await GetRoutingBindingsAsync(tenantId, clusterId, ct);
            foreach (RabbitMQRoutingBindingInfo b in bindings.Where(b => b.Vhost == vhost &&
                b.Destination == name && b.DestinationType == "queue"))
                dependents.Add(new() { Kind = "binding", K8sName = b.K8sName, Display = $"{b.Source} → {b.Destination}" });
        }

        return dependents;
    }

    /// <summary>
    /// Deletes the supplied dependent topology objects (in the given order) and then the target
    /// itself. <paramref name="targetKind"/> is a CRD short name (vhost/queue/exchange/binding).
    ///
    /// On an external broker, deleting a vhost already removes everything inside it, so the
    /// dependents are dropped in one step rather than object by object — which also sidesteps
    /// the exchange and binding deletes that rabbitmqctl cannot perform.
    /// </summary>
    public async Task DeleteTopologyCascadeAsync(
        Guid tenantId, Guid clusterId, string targetKind, string targetK8sName,
        IReadOnlyList<RabbitMQCascadeItem> dependents, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);
        Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            (string vhost, string name) = ParseExternalHandle(targetK8sName);

            switch (targetKind)
            {
                case "vhost":
                    // delete_vhost takes its contents with it.
                    await RunCtlAsync(cluster, ["delete_vhost", vhost], ChangeIntent.Change, ct);
                    return;
                case "queue":
                    await RunCtlAsync(cluster, ["delete_queue", "--vhost", vhost, name], ChangeIntent.Change, ct);
                    return;
                case "exchange":
                    throw NoCliVerb("delete an exchange");
                case "binding":
                    throw NoCliVerb("unbind a queue or exchange");
                default:
                    throw new InvalidOperationException($"Unknown topology kind '{targetKind}'.");
            }
        }

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable? operation = gate?.BeginOperation("delete a RabbitMQ topology and everything that depends on it");

        foreach (RabbitMQCascadeItem dep in dependents)
            await client.DeleteManifestAsync(dep.Kind, dep.K8sName, cluster.Namespace, ct);

        await client.DeleteManifestAsync(targetKind, targetK8sName, cluster.Namespace, ct);
    }

    // ── Topology — Users ──────────────────────────────────────────────────────

    public async Task<List<RabbitMQUserInfo>> GetUsersAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);
        Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            List<JsonElement> rows = await RunCtlListAsync(cluster, ["list_users"], ct);

            return [.. rows.Select(r => new RabbitMQUserInfo
            {
                K8sName = ExternalHandle("/", CtlString(r, "user")),
                Username = CtlString(r, "user"),
                Tags = r.TryGetProperty("tags", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.Array
                    ? [.. tagEl.EnumerateArray().Select(t => t.GetString()).OfType<string>()]
                    : []
            })];
        }

        string json = await client.GetJsonAsync(
            "users.rabbitmq.com", cluster.Namespace,
            $"rabbitmq.com/cluster={cluster.Name}", ct);

        List<RabbitMQUserInfo> users = ParseTopologyItems(json, item =>
        {
            List<string> tags = [];
            if (item.TryGetProperty("spec", out JsonElement spec)
                && spec.TryGetProperty("tags", out JsonElement tagEl)
                && tagEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in tagEl.EnumerateArray())
                    if (t.GetString() is string s) tags.Add(s);
            }
            string k8sName = GetSpecField(item, "metadata", "name") ?? "";
            return new RabbitMQUserInfo
            {
                K8sName = k8sName,
                // Spec no longer has a name field in v1beta1; read from credentials secret below.
                Username = k8sName,
                Tags = tags
            };
        });

        // Enrich each user entry with the actual RabbitMQ username from the credentials secret.
        // Best-effort: leave the K8s object name as fallback if the secret doesn't exist yet.
        foreach (RabbitMQUserInfo u in users)
        {
            try
            {
                string? actualUsername = await client.GetSecretValueAsync(
                    $"{u.K8sName}-credentials", "username", cluster.Namespace, ct);
                if (actualUsername is not null)
                    u.Username = actualUsername;
            }
            catch { }
        }

        return users;
    }

    public async Task CreateUserAsync(
        Guid tenantId, Guid clusterId, string username, string password,
        IEnumerable<string> tags, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            // The password is passed as an argv entry, not through a shell, so it is never
            // word-split or expanded — but it is briefly visible in the pod's process list.
            // rabbitmqctl offers no non-interactive way to avoid that.
            await RunCtlAsync(cluster, ["add_user", username, password], ChangeIntent.Change, ct);

            string[] tagList = [.. tags];
            if (tagList.Length > 0)
                await RunCtlAsync(cluster, ["set_user_tags", username, .. tagList], ChangeIntent.Change, ct);

            return;
        }

        string k8sName = ToK8sName(cluster.Name, "u", username);
        string credSecretName = $"{k8sName}-credentials";

        // Create the credential secret first so the User CRD can reference it.
        string credSecret = $"""
            apiVersion: v1
            kind: Secret
            metadata:
              name: {credSecretName}
              namespace: {cluster.Namespace}
            type: Opaque
            data:
              username: {B64(username)}
              password: {B64(password)}
            """;
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable? operation = gate?.BeginOperation("create a RabbitMQ user");

        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(credSecret, ct);

        string tagsYaml = tags.Any()
            ? "\n  tags:\n" + string.Join("\n", tags.Select(t => $"    - {t}"))
            : "\n  tags: []";

        string manifest = $"""
            apiVersion: rabbitmq.com/v1beta1
            kind: User
            metadata:
              name: {k8sName}
              namespace: {cluster.Namespace}
              labels:
                rabbitmq.com/cluster: {cluster.Name}
            spec:{tagsYaml}
              importCredentialsSecret:
                name: {credSecretName}
              rabbitmqClusterReference:
                name: {cluster.Name}
                namespace: {cluster.Namespace}
            """;
        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    public async Task DeleteUserAsync(
        Guid tenantId, Guid clusterId, string k8sName, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            (_, string username) = ParseExternalHandle(k8sName);
            await RunCtlAsync(cluster, ["delete_user", username], ChangeIntent.Change, ct);
            return;
        }

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable? operation = gate?.BeginOperation("delete a RabbitMQ user");

        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).DeleteManifestAsync("user", k8sName, cluster.Namespace,
             ct);
        // Best-effort cleanup of the credentials secret.
        try
        {
            await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).DeleteManifestAsync("secret", $"{k8sName}-credentials",
                cluster.Namespace, ct);
        }
        catch { }
    }

    // ── Topology — Permissions ────────────────────────────────────────────────

    /// <summary>
    /// Lists the Permission CRDs on the cluster so the UI can show and pre-populate
    /// existing user→vhost permissions instead of always starting from blank regexes.
    /// </summary>
    public async Task<List<RabbitMQPermissionInfo>> GetPermissionsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            List<RabbitMQPermissionInfo> permissions = [];

            foreach (string vhost in await ListExternalVhostsAsync(cluster, ct))
            {
                List<JsonElement> rows = await RunCtlListAsync(cluster,
                    ["list_permissions", "--vhost", vhost], ct);

                permissions.AddRange(rows.Select(r => new RabbitMQPermissionInfo
                {
                    K8sName = ExternalHandle(vhost, CtlString(r, "user")),
                    User = CtlString(r, "user"),
                    Vhost = vhost,
                    Configure = CtlString(r, "configure"),
                    Write = CtlString(r, "write"),
                    Read = CtlString(r, "read")
                }));
            }

            return permissions;
        }

        string json = await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).GetJsonAsync(
            "permissions.rabbitmq.com", cluster.Namespace,
            $"rabbitmq.com/cluster={cluster.Name}", ct);

        return ParseTopologyItems(json, item =>
        {
            string k8sName = GetSpecField(item, "metadata", "name") ?? "";
            string user = GetSpecField(item, "spec", "user") ?? "";
            string vhost = GetSpecField(item, "spec", "vhost") ?? "";
            string configure = "", write = "", read = "";
            if (item.TryGetProperty("spec", out JsonElement spec)
                && spec.TryGetProperty("permissions", out JsonElement perms))
            {
                configure = perms.TryGetProperty("configure", out JsonElement c) ? c.GetString() ?? "" : "";
                write = perms.TryGetProperty("write", out JsonElement w) ? w.GetString() ?? "" : "";
                read = perms.TryGetProperty("read", out JsonElement r) ? r.GetString() ?? "" : "";
            }
            return new RabbitMQPermissionInfo
            {
                K8sName = k8sName, User = user, Vhost = vhost,
                Configure = configure, Write = write, Read = read
            };
        });
    }

    public async Task SetPermissionAsync(
        Guid tenantId, Guid clusterId,
        string vhost, string username, string configure, string write, string read,
        CancellationToken ct = default)
    {
        RabbitMQCluster cluster = await LoadClusterAsync(tenantId, clusterId, ct);

        if (!await UseTopologyCrdsAsync(cluster, ct))
        {
            await RunCtlAsync(cluster,
                ["set_permissions", "--vhost", vhost, username, configure, write, read],
                ChangeIntent.Change, ct);
            return;
        }

        string k8sName = ToK8sName(cluster.Name, "perm", $"{username}-{vhost}");
        string manifest = $"""
            apiVersion: rabbitmq.com/v1beta1
            kind: Permission
            metadata:
              name: {k8sName}
              namespace: {cluster.Namespace}
              labels:
                rabbitmq.com/cluster: {cluster.Name}
            spec:
              vhost: {vhost}
              user: {username}
              permissions:
                configure: "{configure}"
                write: "{write}"
                read: "{read}"
              rabbitmqClusterReference:
                name: {cluster.Name}
                namespace: {cluster.Namespace}
            """;
        await (await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct)).ApplyManifestAsync(manifest, ct);
    }

    // ── App bindings (MessagingBinding) ───────────────────────────────────────

    public async Task<List<MessagingBinding>> GetMessagingBindingsAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();
        return await db.MessagingBindings
            .Include(b => b.AppDeployment).ThenInclude(d => d.App).ThenInclude(a => a.Customer)
            .Include(b => b.AppDeployment).ThenInclude(d => d.Cluster)
            .Where(b => b.TenantId == tenantId && b.RabbitMQClusterId == clusterId)
            .OrderBy(b => b.AppDeployment.Name)
            .ToListAsync(ct);
    }

    /// <param name="tenantId">
    /// Whose deployment. A binding row names the Kubernetes Secret the credentials land in and
    /// the backing cluster, so listing them for an arbitrary deployment id describes another
    /// tenant's wiring. <c>PortalSecretsDetail</c> — a customer-facing panel — calls this by id.
    /// </param>
    public async Task<List<MessagingBinding>> GetMessagingBindingsForDeploymentAsync(
        Guid tenantId, Guid appDeploymentId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();
        return await db.MessagingBindings
            .Include(b => b.Cluster)
            .Where(b => b.AppDeploymentId == appDeploymentId && b.TenantId == tenantId)
            .OrderBy(b => b.Vhost).ThenBy(b => b.QueueName ?? b.ExchangeName)
            .ToListAsync(ct);
    }

    public async Task<MessagingBinding> CreateMessagingBindingAsync(
        Guid tenantId, Guid clusterId, Guid appDeploymentId,
        string vhost, string? queueName, string? exchangeName,
        string k8sSecretName, CancellationToken ct = default)
    {
        // Both ends must be this tenant's: the broker the app's user is made on, and the deployment
        // its credentials go to. Asked before anything is recorded, a stranger's broker or app
        // leaves nothing behind — and nothing is ever taken back from a broker that is not ours.
        RabbitMQCluster broker = await LoadClusterAsync(tenantId, clusterId, ct);

        EntKube.Contracts.Delivery.DeploymentSummary deployment =
            await delivery.GetDeploymentAsync(tenantId, appDeploymentId, ct)
            ?? throw new InvalidOperationException("App deployment not found.");

        // And EntKube must have a way into both Kubernetes clusters: the broker's, where the user is
        // made, and the app's, where its Secret goes. A cluster that cannot be reached could never
        // have been given a user, nor can one be looked for there, so it is refused before anything
        // is recorded.
        await ClusterFor(tenantId, broker.KubernetesClusterId, ct);
        await ClusterFor(tenantId, deployment.ClusterId, ct);

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MessagingBinding binding = new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            RabbitMQClusterId = broker.Id,
            AppDeploymentId = appDeploymentId,
            Vhost = vhost,
            QueueName = queueName,
            ExchangeName = exchangeName,
            KubernetesSecretName = k8sSecretName,
            SyncEnabled = true
        };

        db.MessagingBindings.Add(binding);
        await db.SaveChangesAsync(ct);

        // The first sync makes the app's user, gives it rights on the vhost, vaults its password
        // and writes the app's Secret. When any of that fails, the binding is not kept: a user
        // made without its password vaulted could never be synced again, because every retry
        // would ask for the user anew and the broker refuses one that exists.

        try
        {
            await SyncMessagingBindingAsync(tenantId, binding.Id, ct);
        }
        catch (Exception firstSync) when (firstSync is not OperationCanceledException)
        {
            await TakeBackFailedBindingAsync(db, binding, broker, firstSync, ct);
            throw;
        }

        return binding;
    }

    /// <summary>
    /// Undoes a binding whose first sync failed: its user comes off the broker, its password out
    /// of the vault, and the binding out of EntKube. When the user cannot be taken back, the
    /// binding is kept so that unbinding can try again, and the operator is told both reasons.
    /// </summary>
    private async Task TakeBackFailedBindingAsync(
        DataServicesDbContext db, MessagingBinding binding, RabbitMQCluster broker, Exception firstSync, CancellationToken ct)
    {
        try
        {
            await RevokeBindingUserAsync(binding.TenantId, broker, binding.Id, binding.Vhost, ct);
        }
        catch (Exception notRevoked) when (notRevoked is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The app could not be bound: {firstSync.Message} Its user on the broker could not be "
                + $"taken back either, so the binding is kept for unbinding later: {notRevoked.Message}",
                firstSync);
        }

        try
        {
            await vaultService.DeleteRabbitMQClusterSecretAsync(
                binding.TenantId, broker.Id, BindingPasswordVaultKey(binding.Id), ct);
        }
        catch { }

        db.MessagingBindings.Remove(binding);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteMessagingBindingAsync(
        Guid tenantId, Guid bindingId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MessagingBinding binding = await db.MessagingBindings
            .Include(b => b.Cluster).ThenInclude(c => c.KubernetesCluster)
            .Include(b => b.AppDeployment).ThenInclude(d => d.Cluster)
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Messaging binding not found.");

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable? operation = gate?.BeginOperation("remove a RabbitMQ binding");

        // First, and before anything is forgotten, the app's own user comes off the broker. While
        // it is there its password opens the broker, so a binding whose user could not be removed
        // is kept — with its password — and the operator is told, rather than shown an app that
        // is unbound but can still connect.

        try
        {
            await RevokeBindingUserAsync(binding.TenantId, binding.Cluster, binding.Id, binding.Vhost, ct);
        }
        catch (Exception notRevoked) when (notRevoked is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The app's user could not be removed from RabbitMQ cluster '{binding.Cluster.Name}', "
                + "so the binding is kept: its password still opens the broker until the user is gone. "
                + notRevoked.Message,
                notRevoked);
        }

        // Then the credentials come out of the app's Secret. Best-effort: they open nothing any
        // more, and a Secret that cannot be reached should not hold the unbinding up.
        try
        {
            Clusters.IClusterClient client = await ClusterFor(binding.TenantId, binding.AppDeployment.ClusterId, ct);
            await EntKube.Web.Services.Clusters.SharedSecretKeys.RemoveAsync(
                client, binding.KubernetesSecretName, binding.AppDeployment.Namespace,
                EntKube.Web.Services.Clusters.SharedSecretKeys.Owners.Messaging,
                $"Remove RabbitMQ credentials from '{binding.KubernetesSecretName}'",
                ct);
        }
        catch { }

        // Best-effort: remove the vault password for this binding.
        try
        {
            await vaultService.DeleteRabbitMQClusterSecretAsync(
                tenantId, binding.RabbitMQClusterId, BindingPasswordVaultKey(bindingId), ct);
        }
        catch { }

        db.MessagingBindings.Remove(binding);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Takes a binding's own user off its broker, by the road the first sync made it on, and
    /// throws when the user may still be there. A user that is already gone counts as revoked.
    /// </summary>
    private async Task RevokeBindingUserAsync(
        Guid tenantId, RabbitMQCluster broker, Guid bindingId, string vhost, CancellationToken ct)
    {
        string username = BindingUsername(bindingId);

        if (!await UseTopologyCrdsAsync(broker, ct))
        {
            // A broker without the Topology Operator got the user from rabbitmqctl, and loses it
            // the same way.
            try
            {
                await RunCtlAsync(broker, ["delete_user", username], ChangeIntent.Change, ct);
            }
            catch (InvalidOperationException)
            {
                // The delete may have failed because the user was already gone — removed on the
                // Users tab, or never made because the first sync stopped short. We look. Every
                // broker has at least its admin user, so an empty listing means it could not be
                // read, and the user may still be there.
                List<JsonElement> users = await RunCtlListAsync(broker, ["list_users"], ct);
                bool mayStillBeThere = users.Count == 0 || users.Any(u => CtlString(u, "user") == username);

                if (mayStillBeThere)
                {
                    throw;
                }
            }

            return;
        }

        // With the Topology Operator the user is a User object, given its rights by a Permission
        // object and its password by a Secret. Deleting the User is what removes it from the
        // broker; the Permission and the Secret go with it so nothing of it is left to re-apply.
        // The kinds are named in full: a cluster that also runs the MariaDB operator has a "user"
        // kind of its own.
        string k8sUserName = ToK8sName(broker.Name, "u", username);
        Clusters.IClusterClient client = await ClusterFor(tenantId, broker.KubernetesClusterId, ct);

        await client.DeleteManifestAsync("users.rabbitmq.com", k8sUserName, broker.Namespace, ct);
        await client.DeleteManifestAsync(
            "permissions.rabbitmq.com", ToK8sName(broker.Name, "perm", $"{username}-{vhost}"), broker.Namespace, ct);
        await client.DeleteManifestAsync("secret", $"{k8sUserName}-credentials", broker.Namespace, ct);
    }

    public async Task SyncMessagingBindingAsync(
        Guid tenantId, Guid bindingId, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MessagingBinding binding = await db.MessagingBindings
            .Include(b => b.Cluster).ThenInclude(c => c.KubernetesCluster)
            .Include(b => b.AppDeployment).ThenInclude(d => d.Cluster)
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Messaging binding not found.");

        // Use a dedicated per-binding RabbitMQ user instead of admin credentials.
        string appUsername = BindingUsername(bindingId);
        string passwordKey = BindingPasswordVaultKey(bindingId);

        string? appPassword = await vaultService.GetRabbitMQClusterSecretValueAsync(
            tenantId, binding.RabbitMQClusterId, passwordKey, ct);

        if (appPassword is null)
        {
            // First sync: provision the dedicated user on the RabbitMQ cluster.
            appPassword = GeneratePassword();
            await CreateUserAsync(tenantId, binding.RabbitMQClusterId, appUsername, appPassword, [], ct);
            await SetPermissionAsync(tenantId, binding.RabbitMQClusterId,
                binding.Vhost, appUsername, ".*", ".*", ".*", ct);
            await vaultService.SetRabbitMQClusterSecretAsync(
                tenantId, binding.RabbitMQClusterId, passwordKey, appPassword, ct);
        }

        Clusters.IClusterClient appCluster = await ClusterFor(binding.TenantId, binding.AppDeployment.ClusterId, ct);
        // One action, one acknowledgment: everything below is one decision.
        using IDisposable? operation = gate?.BeginOperation("sync a RabbitMQ binding");

        await appCluster.EnsureNamespaceAsync(binding.AppDeployment.Namespace, ct);

        // Named keys, not a whole Secret: a binding may share the app's own Secret on purpose,
        // and an apply deletes whatever the object's shared last-applied annotation named.
        // See IKubernetesClientFactory.MergeSecretKeysAsync.
        //
        // The two optional keys are set to null when the binding no longer names a queue or an
        // exchange, which deletes them. Leaving them out of the map instead would have kept a
        // stale queue name in the cluster after it was cleared.
        Dictionary<string, string?> keys = CredentialKeys(binding, appPassword);

        await EntKube.Web.Services.Clusters.SharedSecretKeys.WriteAsync(
            appCluster, binding.KubernetesSecretName, binding.AppDeployment.Namespace,
            EntKube.Web.Services.Clusters.SharedSecretKeys.Owners.Messaging, keys,
            summary: $"Sync RabbitMQ credentials into '{binding.KubernetesSecretName}'"
                   + $" in {binding.AppDeployment.Namespace}",
            ct: ct);

        binding.LastSyncedAt = DateTime.UtcNow;
        using DataServicesDbContext db2 = dbFactory.CreateDbContext();
        db2.MessagingBindings.Update(binding);
        await db2.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The keys a messaging binding writes into its app's Secret. One builder for the sync and for
    /// the portal's view of it, so the two cannot drift apart.
    ///
    /// <para>The queue and exchange are null when the binding names none, which deletes them from
    /// the Secret: leaving them out instead would keep a stale name after it was cleared.</para>
    /// </summary>
    public static Dictionary<string, string?> CredentialKeys(MessagingBinding binding, string password)
    {
        string host = $"{binding.Cluster.AmqpServiceName}.{binding.Cluster.Namespace}.svc.cluster.local";
        string username = BindingUsername(binding.Id);
        string encodedVhost = Uri.EscapeDataString(binding.Vhost == "/" ? "/" : binding.Vhost.TrimStart('/'));

        return new Dictionary<string, string?>
        {
            ["RABBITMQ_HOST"] = host,
            ["RABBITMQ_PORT"] = "5672",
            ["RABBITMQ_VHOST"] = binding.Vhost,
            ["RABBITMQ_USERNAME"] = username,
            ["RABBITMQ_PASSWORD"] = password,
            ["RABBITMQ_URL"] = $"amqp://{username}:{password}@{host}:5672/{encodedVhost}",
            ["RABBITMQ_QUEUE"] =
                string.IsNullOrEmpty(binding.QueueName) ? null : binding.QueueName,
            ["RABBITMQ_EXCHANGE"] =
                string.IsNullOrEmpty(binding.ExchangeName) ? null : binding.ExchangeName,
        };
    }

    /// <summary>
    /// What a messaging binding hands its app, for the customer portal to show: the keys
    /// <see cref="SyncMessagingBindingAsync"/> writes, from the same vault entry and the same
    /// <see cref="CredentialKeys"/>.
    ///
    /// <para>Null unless the binding is this tenant's and on one of this app's deployments. Looking
    /// creates nothing: the first sync is what makes the app's user on the broker, so a binding
    /// without a password says it has not been synced rather than being given one here.</para>
    /// </summary>
    public async Task<AppConnection?> ConnectionForAppAsync(
        Guid tenantId, Guid appId, Guid bindingId, CancellationToken ct = default)
    {
        // First, the binding — and only if it is this tenant's and belongs to this app.

        using DataServicesDbContext db = dbFactory.CreateDbContext();

        MessagingBinding? binding = await db.MessagingBindings.AsNoTracking()
            .Include(b => b.Cluster)
            .Include(b => b.AppDeployment)
            .FirstOrDefaultAsync(b => b.Id == bindingId && b.TenantId == tenantId
                                   && b.Cluster.TenantId == tenantId
                                   && b.AppDeployment.AppId == appId, ct);

        if (binding is null)
        {
            return null;
        }

        // The app's password is the one the first sync put in the vault for this binding.

        string? password = await vaultService.GetRabbitMQClusterSecretValueAsync(
            tenantId, binding.RabbitMQClusterId, BindingPasswordVaultKey(binding.Id), ct);

        Dictionary<string, string?> keys = CredentialKeys(binding, password ?? "");

        // A queue or exchange the binding does not name is deleted from the Secret by the sync, so
        // it is not something the Secret holds. Null in the view means "held but not shown", so
        // those keys are left out rather than listed.

        foreach (string deleted in keys.Where(k => k.Value is null).Select(k => k.Key).ToList())
        {
            keys.Remove(deleted);
        }

        if (!string.IsNullOrEmpty(password))
        {
            return new AppConnection(binding.KubernetesSecretName, binding.AppDeployment.Namespace, keys);
        }

        // Not synced yet: everything but the password and the URL that carries it is known.

        keys["RABBITMQ_PASSWORD"] = null;
        keys["RABBITMQ_URL"] = null;

        return new AppConnection(
            binding.KubernetesSecretName, binding.AppDeployment.Namespace, keys,
            "This connection has not been synced yet, so it has no user on the broker. Sync it to create one.");
    }

    // ── Manifest building ─────────────────────────────────────────────────────

    private static string BuildClusterManifest(RabbitMQCluster cluster)
    {
        StringBuilder sb = new();
        sb.AppendLine("apiVersion: rabbitmq.com/v1beta1");
        sb.AppendLine("kind: RabbitmqCluster");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {cluster.Name}");
        sb.AppendLine($"  namespace: {cluster.Namespace}");
        sb.AppendLine("spec:");
        sb.AppendLine($"  replicas: {cluster.Replicas}");
        sb.AppendLine($"  image: rabbitmq:{cluster.RabbitMQVersion}-management");
        sb.AppendLine("  persistence:");
        sb.AppendLine($"    storage: {cluster.StorageSize}");

        if (!string.IsNullOrEmpty(cluster.StorageClass))
            sb.AppendLine($"    storageClassName: {cluster.StorageClass}");

        sb.AppendLine("  resources:");
        sb.AppendLine("    requests:");
        sb.AppendLine("      cpu: 200m");
        sb.AppendLine("      memory: 512Mi");
        sb.AppendLine("    limits:");
        sb.AppendLine("      cpu: '2'");
        sb.AppendLine("      memory: 2Gi");

        // Spread broker replicas across nodes (the operator adds no anti-affinity by
        // default). Preferred, so it won't block scheduling when nodes < replicas.
        // The operator labels broker pods app.kubernetes.io/name=<cluster-name>.
        sb.AppendLine("  affinity:");
        sb.AppendLine("    podAntiAffinity:");
        sb.AppendLine("      preferredDuringSchedulingIgnoredDuringExecution:");
        sb.AppendLine("        - weight: 100");
        sb.AppendLine("          podAffinityTerm:");
        sb.AppendLine("            topologyKey: kubernetes.io/hostname");
        sb.AppendLine("            labelSelector:");
        sb.AppendLine("              matchLabels:");
        sb.AppendLine($"                app.kubernetes.io/name: {cluster.Name}");

        // Enable the management plugin (included in the -management image tag).
        sb.AppendLine("  rabbitmq:");
        sb.AppendLine("    additionalPlugins:");
        sb.AppendLine("      - rabbitmq_management");
        sb.AppendLine("      - rabbitmq_peer_discovery_k8s");

        return sb.ToString();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static RabbitMQClusterInfo? ParseClusterStatus(string json, string name, string ns)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            bool allReady = false;
            bool available = false;

            if (root.TryGetProperty("status", out JsonElement status)
                && status.TryGetProperty("conditions", out JsonElement conditions))
            {
                foreach (JsonElement condition in conditions.EnumerateArray())
                {
                    string? type = condition.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                    string? condStatus = condition.TryGetProperty("status", out JsonElement s) ? s.GetString() : null;

                    if (type == "AllReplicasReady" && condStatus == "True") allReady = true;
                    if (type == "ClusterAvailable" && condStatus == "True") available = true;
                }
            }

            return new RabbitMQClusterInfo
            {
                Name = name,
                Namespace = ns,
                AllReplicasReady = allReady,
                ClusterAvailable = available
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Derives readiness for an external broker from its StatefulSet. There are no operator
    /// conditions here, so "available" means at least one ready replica and "all ready" means
    /// readyReplicas has caught up with the desired count.
    /// </summary>
    private static RabbitMQClusterInfo? ParseStatefulSetStatus(string json, string name, string ns)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            int desired = root.TryGetProperty("spec", out JsonElement spec)
                          && spec.TryGetProperty("replicas", out JsonElement r)
                          && r.ValueKind == JsonValueKind.Number
                ? r.GetInt32() : 1;

            int ready = root.TryGetProperty("status", out JsonElement status)
                        && status.TryGetProperty("readyReplicas", out JsonElement rr)
                        && rr.ValueKind == JsonValueKind.Number
                ? rr.GetInt32() : 0;

            return new RabbitMQClusterInfo
            {
                Name = name,
                Namespace = ns,
                ReadyReplicas = ready,
                AllReplicasReady = ready >= desired && desired > 0,
                ClusterAvailable = ready > 0
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task PruneBackupsAsync(
        Guid tenantId, Guid clusterId, int maxBackups, CancellationToken ct)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        List<RabbitMQBackup> backups = await db.RabbitMQBackups
            .Include(b => b.StorageLink)
            .Where(b => b.TenantId == tenantId && b.RabbitMQClusterId == clusterId
                        && b.Status == RabbitMQBackupStatus.Ready)
            .OrderByDescending(b => b.CreatedAt)
            .ToListAsync(ct);

        List<RabbitMQBackup> toDelete = backups.Skip(maxBackups).ToList();

        foreach (RabbitMQBackup old in toDelete)
        {
            if (old.StorageLink is not null)
            {
                try { await DeleteFromS3Async(tenantId, old.StorageLink, old.ObjectKey, ct); }
                catch { }
            }

            db.RabbitMQBackups.Remove(old);
        }

        if (toDelete.Count > 0)
            await db.SaveChangesAsync(ct);
    }

    // ── App deployment listing ────────────────────────────────────────────────

    /// <summary>
    /// The tenant's deployments, for the binding pickers.
    ///
    /// <para>Asked of Delivery. All four service tabs had this same query written out — the
    /// tenant's deployments with app, customer and cluster included — and it was the only thing
    /// keeping this service on the all-seeing context. <c>DeploymentSummary</c> now carries
    /// <c>ClusterName</c> beside <c>ClusterId</c>, which is what the pickers display.</para>
    /// </summary>
    public async Task<List<EntKube.Contracts.Delivery.DeploymentSummary>> GetTenantDeploymentsAsync(
        Guid tenantId, CancellationToken ct = default)
        => [.. (await delivery.GetDeploymentsForTenantAsync(tenantId, ct))
            .OrderBy(d => d.AppName, StringComparer.Ordinal)
            .ThenBy(d => d.Name, StringComparer.Ordinal)];

    // ── Topology helpers ──────────────────────────────────────────────────────

    private async Task<RabbitMQCluster> LoadClusterAsync(
        Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();
        return await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster)
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");
    }

    private static string ToK8sName(string clusterName, string prefix, string resourceName)
    {
        string sanitized = Regex.Replace(resourceName.ToLowerInvariant(), @"[^a-z0-9]+", "-")
            .Trim('-');
        if (sanitized.Length > 40) sanitized = sanitized[..40].TrimEnd('-');
        string name = $"{clusterName}-{prefix}-{sanitized}";
        if (name.Length > 63) name = name[..63].TrimEnd('-');
        return name;
    }

    private static string B64(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string GeneratePassword()
    {
        const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        return string.Create(24, chars, static (span, c) =>
        {
            Span<byte> bytes = stackalloc byte[24];
            System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
            for (int i = 0; i < span.Length; i++)
                span[i] = c[bytes[i] % c.Length];
        });
    }

    /// <summary>The user a binding's app connects to its broker as.</summary>
    public static string BindingUsername(Guid bindingId) => $"mb-{bindingId:N}";

    /// <summary>Where a binding's password is kept in its broker's vault entries.</summary>
    public static string BindingPasswordVaultKey(Guid bindingId) => $"MB_{bindingId:N}_PASSWORD";

    private static List<T> ParseTopologyItems<T>(string json, Func<JsonElement, T> selector)
    {
        List<T> results = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("items", out JsonElement items))
                foreach (JsonElement item in items.EnumerateArray())
                    results.Add(selector(item));
        }
        catch { }
        return results;
    }

    private static string? GetSpecField(JsonElement item, string section, string field)
    {
        if (item.TryGetProperty(section, out JsonElement sec)
            && sec.TryGetProperty(field, out JsonElement f))
            return f.ValueKind == JsonValueKind.Null ? null : f.GetString();
        return null;
    }

    private static bool? GetSpecBool(JsonElement item, string section, string field)
    {
        if (item.TryGetProperty(section, out JsonElement sec)
            && sec.TryGetProperty(field, out JsonElement f)
            && (f.ValueKind == JsonValueKind.True || f.ValueKind == JsonValueKind.False))
            return f.GetBoolean();
        return null;
    }

    // ── Scheduled backups ─────────────────────────────────────────────────────

    /// <summary>
    /// Sets (or clears) the automated backup schedule for a cluster. When a cron
    /// expression and an S3 storage link are present, a Kubernetes CronJob is applied
    /// that exports the broker definitions via the management API and uploads them to
    /// S3. Clearing the schedule removes the CronJob.
    /// </summary>
    public async Task UpdateBackupScheduleAsync(
        Guid tenantId, Guid clusterId, string? schedule, int maxBackups, CancellationToken ct = default)
    {
        using DataServicesDbContext db = dbFactory.CreateDbContext();

        RabbitMQCluster cluster = await db.RabbitMQClusters
            .Include(c => c.KubernetesCluster)
            .Include(c => c.StorageLink)
            .FirstOrDefaultAsync(c => c.Id == clusterId && c.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("RabbitMQ cluster not found.");

        cluster.BackupSchedule = string.IsNullOrWhiteSpace(schedule) ? null : schedule.Trim();
        cluster.MaxBackups = maxBackups;
        await db.SaveChangesAsync(ct);

        Clusters.IClusterClient client = await ClusterFor(cluster.TenantId, cluster.KubernetesClusterId, ct);
        string cronName = $"{cluster.Name}-scheduled-backup";

        // One action, one acknowledgment: everything below is one decision.
        using IDisposable? operation = gate?.BeginOperation("update the RabbitMQ backup schedule");

        if (!string.IsNullOrWhiteSpace(cluster.BackupSchedule) && cluster.StorageLink is not null)
        {
            // The CronJob authenticates to the management API from a Secret reference, so an
            // external broker whose credentials we never resolved can't be scheduled.
            if (!cluster.IsOperatorManaged
                && (cluster.CredentialsSecretName is null || cluster.CredentialsPasswordKey is null))
                throw new InvalidOperationException(
                    $"EntKube could not determine where '{cluster.Name}' keeps its admin credentials, "
                    + "so it cannot schedule backups. On-demand backups still work.");

            string s3SecretName = $"{cluster.Name}-s3-credentials";
            await EnsureStorageSecretsInK8sAsync(
                tenantId, cluster.StorageLink, s3SecretName, cluster.Namespace, client, ct);
            await client.ApplyManifestAsync(
                BuildScheduledBackupCronJobManifest(cluster, cluster.StorageLink, s3SecretName), ct);
        }
        else
        {
            try { await client.DeleteManifestAsync("cronjob", cronName, cluster.Namespace, ct); }
            catch { /* CronJob may not exist — ignore. */ }
        }
    }

    /// <summary>Creates/updates a K8s Secret holding the storage link's S3 credentials for the CronJob.</summary>
    private async Task EnsureStorageSecretsInK8sAsync(
        Guid tenantId, StorageLink link, string secretName, string ns,
        Clusters.IClusterClient client, CancellationToken ct)
    {
        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, link.Id, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(tenantId, link.Id, "SECRET_KEY", ct);
        if (accessKey is null || secretKey is null)
            throw new InvalidOperationException("Storage link credentials not found in vault.");

        string manifest = $"""
            apiVersion: v1
            kind: Secret
            metadata:
              name: {secretName}
              namespace: {ns}
            type: Opaque
            data:
              ACCESS_KEY: {B64(accessKey)}
              SECRET_KEY: {B64(secretKey)}
            """;
        await client.ApplyManifestAsync(manifest, ct);
    }

    /// <summary>
    /// Builds a CronJob that exports the broker definitions via the management HTTP API
    /// (init container, curl + admin creds from the operator's default-user secret) and
    /// uploads the JSON to S3 (aws-cli container). Mirrors the MongoDB scheduled-backup pattern.
    /// </summary>
    private static string BuildScheduledBackupCronJobManifest(
        RabbitMQCluster cluster, StorageLink storageLink, string s3SecretName)
    {
        // The operator exposes the management API on the cluster's own Service; an external
        // broker's Service name and credentials secret were recorded at discovery time.
        string mgmtHost = cluster.IsOperatorManaged ? cluster.Name : cluster.AmqpServiceName;
        string mgmtUrl = $"http://{mgmtHost}.{cluster.Namespace}.svc.cluster.local:15672/api/definitions";
        string s3Base = $"s3://{storageLink.BucketName}/rabbitmq/{cluster.Name}";

        string credSecret = cluster.IsOperatorManaged
            ? $"{cluster.Name}-default-user"
            : cluster.CredentialsSecretName!;
        string passwordKey = cluster.IsOperatorManaged ? "password" : cluster.CredentialsPasswordKey!;

        // Kubernetes CronJob accepts a 5-field cron; drop a leading seconds field if present.
        string cronSchedule = cluster.BackupSchedule!;
        string[] parts = cronSchedule.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 6) cronSchedule = string.Join(' ', parts[1..]);

        StringBuilder sb = new();
        sb.AppendLine("apiVersion: batch/v1");
        sb.AppendLine("kind: CronJob");
        sb.AppendLine("metadata:");
        sb.AppendLine($"  name: {cluster.Name}-scheduled-backup");
        sb.AppendLine($"  namespace: {cluster.Namespace}");
        sb.AppendLine("  labels:");
        sb.AppendLine($"    entkube.io/rabbitmq-cluster: {cluster.Name}");
        sb.AppendLine("spec:");
        sb.AppendLine($"  schedule: \"{cronSchedule}\"");
        sb.AppendLine("  concurrencyPolicy: Forbid");
        sb.AppendLine("  jobTemplate:");
        sb.AppendLine("    spec:");
        sb.AppendLine("      backoffLimit: 1");
        sb.AppendLine("      ttlSecondsAfterFinished: 86400");
        sb.AppendLine("      template:");
        sb.AppendLine("        spec:");
        sb.AppendLine("          restartPolicy: Never");
        sb.AppendLine("          volumes:");
        sb.AppendLine("            - name: backup-data");
        sb.AppendLine("              emptyDir: {}");
        sb.AppendLine("          initContainers:");
        sb.AppendLine("            - name: export");
        sb.AppendLine("              image: curlimages/curl:latest");
        sb.AppendLine("              command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"              args: [\"curl -sfS -u \\\"$RABBITMQ_USERNAME:$RABBITMQ_PASSWORD\\\" {mgmtUrl} -o /backup/definitions.json\"]");
        sb.AppendLine("              env:");
        sb.AppendLine("                - name: RABBITMQ_USERNAME");

        // Charts commonly pass the username inline and only the password by reference,
        // so the username may have no secret key to point at.
        string? usernameKey = cluster.IsOperatorManaged ? "username" : cluster.CredentialsUsernameKey;
        if (usernameKey is not null)
        {
            sb.AppendLine("                  valueFrom:");
            sb.AppendLine("                    secretKeyRef:");
            sb.AppendLine($"                      name: {credSecret}");
            sb.AppendLine($"                      key: {usernameKey}");
        }
        else
        {
            sb.AppendLine($"                  value: \"{cluster.AdminUsername ?? "guest"}\"");
        }

        sb.AppendLine("                - name: RABBITMQ_PASSWORD");
        sb.AppendLine("                  valueFrom:");
        sb.AppendLine("                    secretKeyRef:");
        sb.AppendLine($"                      name: {credSecret}");
        sb.AppendLine($"                      key: {passwordKey}");
        sb.AppendLine("              volumeMounts:");
        sb.AppendLine("                - name: backup-data");
        sb.AppendLine("                  mountPath: /backup");
        sb.AppendLine("          containers:");
        sb.AppendLine("            - name: upload");
        sb.AppendLine("              image: amazon/aws-cli");
        sb.AppendLine("              command: [\"/bin/sh\", \"-c\"]");
        sb.AppendLine($"              args: [\"aws s3 cp /backup/definitions.json {s3Base}/scheduled-$(date -u +%Y%m%dT%H%M%SZ).json --endpoint-url {storageLink.Endpoint}\"]");
        sb.AppendLine("              env:");
        sb.AppendLine("                - name: AWS_ACCESS_KEY_ID");
        sb.AppendLine("                  valueFrom:");
        sb.AppendLine("                    secretKeyRef:");
        sb.AppendLine($"                      name: {s3SecretName}");
        sb.AppendLine("                      key: ACCESS_KEY");
        sb.AppendLine("                - name: AWS_SECRET_ACCESS_KEY");
        sb.AppendLine("                  valueFrom:");
        sb.AppendLine("                    secretKeyRef:");
        sb.AppendLine($"                      name: {s3SecretName}");
        sb.AppendLine("                      key: SECRET_KEY");
        sb.AppendLine("                - name: AWS_DEFAULT_REGION");
        sb.AppendLine($"                  value: \"{storageLink.Region ?? "us-east-1"}\"");
        sb.AppendLine("              volumeMounts:");
        sb.AppendLine("                - name: backup-data");
        sb.AppendLine("                  mountPath: /backup");
        return sb.ToString();
    }

    // ── S3 helpers ────────────────────────────────────────────────────────────

    private async Task UploadToS3Async(
        Guid tenantId, StorageLink link, string key, byte[] data, CancellationToken ct)
    {
        using AmazonS3Client s3 = await CreateS3ClientAsync(tenantId, link, ct);

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = link.BucketName,
            Key = key,
            InputStream = new MemoryStream(data),
            ContentType = "application/json"
        }, ct);
    }

    private async Task<byte[]> DownloadFromS3Async(
        Guid tenantId, StorageLink link, string key, CancellationToken ct)
    {
        using AmazonS3Client s3 = await CreateS3ClientAsync(tenantId, link, ct);

        GetObjectResponse obj = await s3.GetObjectAsync(new GetObjectRequest
        {
            BucketName = link.BucketName,
            Key = key
        }, ct);

        using MemoryStream ms = new();
        await obj.ResponseStream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private async Task DeleteFromS3Async(
        Guid tenantId, StorageLink link, string key, CancellationToken ct)
    {
        using AmazonS3Client s3 = await CreateS3ClientAsync(tenantId, link, ct);

        await s3.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = link.BucketName,
            Key = key
        }, ct);
    }

    private async Task<AmazonS3Client> CreateS3ClientAsync(
        Guid tenantId, StorageLink link, CancellationToken ct)
    {
        string? accessKey = await vaultService.GetStorageLinkSecretValueAsync(
            tenantId, link.Id, "ACCESS_KEY", ct);
        string? secretKey = await vaultService.GetStorageLinkSecretValueAsync(
            tenantId, link.Id, "SECRET_KEY", ct);

        return new AmazonS3Client(accessKey, secretKey, new AmazonS3Config
        {
            ServiceURL = link.Endpoint,
            ForcePathStyle = true
        });
    }
}
