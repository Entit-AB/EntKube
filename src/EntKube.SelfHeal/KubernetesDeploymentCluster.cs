using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace EntKube.SelfHeal;

/// <summary>
/// The translation between Kubernetes' shapes and the watchdog's. Kept apart from the calls
/// that carry them so the words on the wire can be tested without a cluster.
/// </summary>
public static class KubernetesShapes
{
    /// <summary>The label an owner uses to ask for the watchdog ("true") or to refuse it ("false").</summary>
    public const string SelfHealLabel = "entkube.io/self-heal";

    /// <summary>The pod-template annotation <c>kubectl rollout restart</c> sets.</summary>
    public const string RolloutRestartAnnotation = "kubectl.kubernetes.io/restartedAt";

    public const string RestartedAtAnnotation = "entkube.io/self-heal-restarted-at";

    public const string StateAnnotation = "entkube.io/self-heal-state";

    private const string RestartedState = "restarted";

    private const string GaveUpState = "gave-up";

    public static ObservedDeployment Read(V1Deployment deployment)
    {
        // A Deployment the controller has never touched has no status. Reading that as
        // zeros is the truth: nothing observed, nothing running.

        V1DeploymentStatus? status = deployment.Status;

        IDictionary<string, string>? annotations = deployment.Metadata.Annotations;
        string? restartedAtText = null;
        string? stateText = null;
        annotations?.TryGetValue(RestartedAtAnnotation, out restartedAtText);
        annotations?.TryGetValue(StateAnnotation, out stateText);

        DateTimeOffset? restartedAt = DateTimeOffset.TryParse(
            restartedAtText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
            ? parsed
            : null;

        SelfHealMark mark = stateText switch
        {
            RestartedState => SelfHealMark.Restarted,
            GaveUpState => SelfHealMark.GaveUp,
            _ => SelfHealMark.None,
        };

        DeploymentState state = new DeploymentState(
            deployment.Metadata.NamespaceProperty,
            deployment.Metadata.Name,
            deployment.Metadata.Generation ?? 0,
            status?.ObservedGeneration ?? 0,
            // Kubernetes treats a missing replica count as one.
            deployment.Spec?.Replicas ?? 1,
            status?.Replicas ?? 0,
            status?.UpdatedReplicas ?? 0,
            status?.AvailableReplicas ?? 0,
            deployment.Spec?.Paused ?? false,
            restartedAt,
            mark);

        // Only the two exact words count. Anything else is treated as no label at all,
        // so a typo neither opts a Deployment in nor out.

        string? labelText = null;
        deployment.Metadata.Labels?.TryGetValue(SelfHealLabel, out labelText);

        bool? label = labelText switch
        {
            "true" => true,
            "false" => false,
            _ => null,
        };

        return new ObservedDeployment(state, label);
    }

    /// <summary>
    /// Reads, from a list of KEDA ScaledObjects, the Deployments they scale. A ScaledObject
    /// always scales something in its own namespace, and scales a Deployment unless it says
    /// otherwise.
    /// </summary>
    public static IReadOnlySet<DeploymentKey> KedaTargets(JsonNode scaledObjectList)
    {
        HashSet<DeploymentKey> targets = new HashSet<DeploymentKey>();

        if (scaledObjectList["items"] is not JsonArray items)
        {
            return targets;
        }

        foreach (JsonNode? item in items)
        {
            string? ns = item?["metadata"]?["namespace"]?.GetValue<string>();
            JsonNode? target = item?["spec"]?["scaleTargetRef"];
            string? name = target?["name"]?.GetValue<string>();
            string kind = target?["kind"]?.GetValue<string>() ?? "Deployment";

            if (ns is null || name is null || kind != "Deployment")
            {
                continue;
            }

            targets.Add(new DeploymentKey(ns, name));
        }

        return targets;
    }

    /// <summary>
    /// The body of the restart: the pod-template annotation that makes Kubernetes roll the
    /// pods, and — in the same write, so one cannot happen without the other — the
    /// watchdog's own note of when it did so.
    /// </summary>
    public static string RestartPatch(DateTimeOffset now)
    {
        string when = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        JsonObject patch = new JsonObject
        {
            ["metadata"] = new JsonObject
            {
                ["annotations"] = new JsonObject
                {
                    [RestartedAtAnnotation] = when,
                    [StateAnnotation] = RestartedState,
                },
            },
            ["spec"] = new JsonObject
            {
                ["template"] = new JsonObject
                {
                    ["metadata"] = new JsonObject
                    {
                        ["annotations"] = new JsonObject { [RolloutRestartAnnotation] = when },
                    },
                },
            },
        };

        return patch.ToJsonString();
    }

    /// <summary>
    /// The body that changes only the watchdog's mark. It touches the Deployment's own
    /// annotations and never the pod template, so it cannot cause a rollout.
    /// </summary>
    public static string MarkPatch(SelfHealMark mark)
    {
        // In a merge patch, null means "remove this key".
        JsonNode? state = mark switch
        {
            SelfHealMark.Restarted => RestartedState,
            SelfHealMark.GaveUp => GaveUpState,
            _ => null,
        };

        JsonObject patch = new JsonObject
        {
            ["metadata"] = new JsonObject
            {
                ["annotations"] = new JsonObject { [StateAnnotation] = state },
            },
        };

        return patch.ToJsonString();
    }
}

/// <summary>
/// The real cluster, reached with the pod's own ServiceAccount. It needs exactly:
/// get/list/patch on Deployments, list on KEDA ScaledObjects, create on Events, and get on
/// the one kube-controller-manager leader lease.
/// </summary>
public sealed class KubernetesDeploymentCluster(IKubernetes client, ILogger<KubernetesDeploymentCluster> logger)
    : IDeploymentCluster
{
    private const string Reporter = "entkube-selfheal";

    public async Task<IReadOnlyList<ObservedDeployment>> ListDeploymentsAsync(CancellationToken ct)
    {
        V1DeploymentList list = await client.AppsV1.ListDeploymentForAllNamespacesAsync(cancellationToken: ct);

        return list.Items.Select(KubernetesShapes.Read).ToList();
    }

    public async Task<IReadOnlySet<DeploymentKey>> ListKedaTargetsAsync(CancellationToken ct)
    {
        try
        {
            object raw = await client.CustomObjects.ListCustomObjectForAllNamespacesAsync(
                "keda.sh", "v1alpha1", "scaledobjects", cancellationToken: ct);

            JsonNode? list = JsonNode.Parse(JsonSerializer.Serialize(raw));

            return list is null ? new HashSet<DeploymentKey>() : KubernetesShapes.KedaTargets(list);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            // KEDA is not installed on this cluster. That is a normal state, not a fault:
            // the watchdog then looks after labelled Deployments only.
            logger.LogDebug("No KEDA ScaledObjects on this cluster; watching labelled deployments only");

            return new HashSet<DeploymentKey>();
        }
    }

    public async Task<long?> ReadControllerManagerLeaderTransitionsAsync(CancellationToken ct)
    {
        try
        {
            V1Lease lease = await client.CoordinationV1.ReadNamespacedLeaseAsync(
                "kube-controller-manager", "kube-system", cancellationToken: ct);

            return lease.Spec?.LeaseTransitions;
        }
        catch (HttpOperationException ex)
        {
            // Not every cluster shows this lease to its workloads, and the watchdog's real job
            // does not depend on it. Say so once per round at debug level and carry on.
            logger.LogDebug(ex, "The kube-controller-manager leader lease is not readable from this cluster");

            return null;
        }
    }

    public async Task RestartAsync(DeploymentState deployment, DateTimeOffset now, CancellationToken ct)
    {
        V1Patch patch = new V1Patch(KubernetesShapes.RestartPatch(now), V1Patch.PatchType.MergePatch);

        await client.AppsV1.PatchNamespacedDeploymentAsync(
            patch, deployment.Name, deployment.Namespace, cancellationToken: ct);
    }

    public async Task SetMarkAsync(DeploymentState deployment, SelfHealMark mark, CancellationToken ct)
    {
        V1Patch patch = new V1Patch(KubernetesShapes.MarkPatch(mark), V1Patch.PatchType.MergePatch);

        await client.AppsV1.PatchNamespacedDeploymentAsync(
            patch, deployment.Name, deployment.Namespace, cancellationToken: ct);
    }

    public async Task RecordEventAsync(
        DeploymentState deployment, string reason, string message, CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;

        Corev1Event evt = new Corev1Event
        {
            Metadata = new V1ObjectMeta
            {
                GenerateName = $"{deployment.Name}.selfheal.",
                NamespaceProperty = deployment.Namespace,
            },
            InvolvedObject = new V1ObjectReference
            {
                ApiVersion = "apps/v1",
                Kind = "Deployment",
                Name = deployment.Name,
                NamespaceProperty = deployment.Namespace,
            },
            Type = "Warning",
            Reason = reason,
            Message = message,
            Source = new V1EventSource { Component = Reporter },
            FirstTimestamp = now,
            LastTimestamp = now,
            Count = 1,
        };

        try
        {
            await client.CoreV1.CreateNamespacedEventAsync(evt, deployment.Namespace, cancellationToken: ct);
        }
        catch (HttpOperationException ex)
        {
            // The Event is a courtesy to whoever reads `kubectl describe`. The restart has
            // already happened and been counted; failing to write the note must not undo
            // the round or hide the restart from the log.
            logger.LogWarning(ex,
                "Could not record event {Reason} on deployment {Namespace}/{Deployment}",
                reason, deployment.Namespace, deployment.Name);
        }
    }
}
