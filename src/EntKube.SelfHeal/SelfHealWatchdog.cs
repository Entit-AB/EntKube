using System.Globalization;
using System.Text;

namespace EntKube.SelfHeal;

/// <summary>A Deployment's address in the cluster.</summary>
public readonly record struct DeploymentKey(string Namespace, string Name);

/// <summary>
/// A Deployment as the watchdog found it, together with what its owner said on the
/// <c>entkube.io/self-heal</c> label: true (watch it), false (leave it alone), or nothing.
/// </summary>
public sealed record ObservedDeployment(DeploymentState State, bool? SelfHealLabel)
{
    public DeploymentKey Key => new DeploymentKey(State.Namespace, State.Name);
}

/// <summary>
/// The few things the watchdog asks of a cluster. It exists as an interface so the
/// watchdog's judgement can be tested without a cluster; the one real implementation is
/// <see cref="KubernetesDeploymentCluster"/>.
/// </summary>
public interface IDeploymentCluster
{
    Task<IReadOnlyList<ObservedDeployment>> ListDeploymentsAsync(CancellationToken ct);

    /// <summary>The Deployments a KEDA ScaledObject scales. Empty when KEDA is not installed.</summary>
    Task<IReadOnlySet<DeploymentKey>> ListKedaTargetsAsync(CancellationToken ct);

    /// <summary>Does what <c>kubectl rollout restart</c> does, and leaves the Restarted mark.</summary>
    Task RestartAsync(DeploymentState deployment, DateTimeOffset now, CancellationToken ct);

    Task SetMarkAsync(DeploymentState deployment, SelfHealMark mark, CancellationToken ct);

    Task RecordEventAsync(DeploymentState deployment, string reason, string message, CancellationToken ct);

    /// <summary>
    /// How many times leadership of the kube-controller-manager has changed hands, read from its
    /// leader lease. Null when the lease cannot be seen from inside this cluster.
    /// </summary>
    Task<long?> ReadControllerManagerLeaderTransitionsAsync(CancellationToken ct);
}

/// <summary>
/// The watchdog itself. Every half minute it takes one look at the cluster: it works out
/// which Deployments it is responsible for, notices the ones the deployment controller has
/// stopped working on, and — after giving them time to recover on their own — restarts
/// them the way an operator would with <c>kubectl rollout restart</c>.
/// </summary>
public sealed class SelfHealWatchdog(
    IDeploymentCluster cluster,
    SelfHealMetrics metrics,
    SelfHealPolicy policy,
    ILogger<SelfHealWatchdog> logger)
{
    /// <summary>
    /// What we remember between looks about a Deployment that is currently stuck: when we
    /// first saw it that way, and how many up-to-date pods it had then.
    /// </summary>
    private sealed record StuckMemory(DateTimeOffset Since, StuckReason Reason, int UpdatedReplicas);

    private readonly Dictionary<DeploymentKey, StuckMemory> stuck = new Dictionary<DeploymentKey, StuckMemory>();

    /// <summary>One look at the cluster.</summary>
    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        // First we find out who we are responsible for: every Deployment KEDA scales,
        // plus any that carries the self-heal label.

        IReadOnlySet<DeploymentKey> kedaTargets = await cluster.ListKedaTargetsAsync(ct);
        IReadOnlyList<ObservedDeployment> all = await cluster.ListDeploymentsAsync(ct);

        List<ObservedDeployment> watched = new List<ObservedDeployment>();

        foreach (ObservedDeployment deployment in all)
        {
            if (IsWatched(deployment, kedaTargets))
            {
                watched.Add(deployment);
            }
        }

        // Deployments that were deleted, or that we no longer watch, are forgotten —
        // both the stopwatch we kept on them and their counter.

        HashSet<DeploymentKey> watchedKeys = watched.Select(d => d.Key).ToHashSet();
        metrics.KeepOnly(watchedKeys);

        foreach (DeploymentKey gone in stuck.Keys.Where(key => !watchedKeys.Contains(key)).ToList())
        {
            stuck.Remove(gone);
        }

        // While we are here we note how often the controller-manager has changed leader.
        // A failover is what the incident started with, and frequent ones are worth a warning
        // long before a Deployment gets stuck.

        metrics.SetLeaderTransitions(await cluster.ReadControllerManagerLeaderTransitionsAsync(ct));

        // Then each one gets looked at on its own. A Deployment we fail to patch must not
        // cost the others their turn, so a failure is logged and the round carries on.

        foreach (ObservedDeployment deployment in watched)
        {
            metrics.Track(deployment.Key);

            try
            {
                await LookAtAsync(deployment.State, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "Self-heal could not act on deployment {Namespace}/{Deployment}",
                    deployment.State.Namespace, deployment.State.Name);
            }
        }
    }

    private static bool IsWatched(ObservedDeployment deployment, IReadOnlySet<DeploymentKey> kedaTargets)
    {
        // The label is the owner's word and it wins either way: "false" keeps us away
        // from a Deployment KEDA scales, "true" brings us to one it does not.

        if (deployment.SelfHealLabel is bool labelled)
        {
            return labelled;
        }

        return kedaTargets.Contains(deployment.Key);
    }

    private async Task LookAtAsync(DeploymentState deployment, DateTimeOffset now, CancellationToken ct)
    {
        DateTimeOffset? stuckSince = KeepTime(deployment, now);
        SelfHealAction action = SelfHealDecision.Decide(deployment, stuckSince, now, policy);
        DeploymentKey key = new DeploymentKey(deployment.Namespace, deployment.Name);

        if (action == SelfHealAction.Restart)
        {
            // The restart comes first and is counted only once it has really happened.
            // The Event is for whoever later runs `kubectl describe` and wonders why the
            // pods are younger than the last deploy.

            await cluster.RestartAsync(deployment, now, ct);
            metrics.CountRestart(key);

            string why = Describe(deployment);

            logger.LogWarning(
                "Self-heal restarted deployment {Namespace}/{Deployment}: {Why}",
                deployment.Namespace, deployment.Name, why);

            await cluster.RecordEventAsync(deployment, "SelfHealRestart",
                $"Restarted by the EntKube self-heal watchdog: {why}, for more than "
                + $"{policy.StuckBeforeRestart.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes.",
                ct);

            return;
        }

        if (action == SelfHealAction.GiveUp)
        {
            // The restart did not help. We say so on the Deployment, with the command a
            // person would try next, and from here the alert takes over.

            await cluster.SetMarkAsync(deployment, SelfHealMark.GaveUp, ct);

            logger.LogError(
                "Self-heal gave up on deployment {Namespace}/{Deployment}: still stuck after a restart ({Why})",
                deployment.Namespace, deployment.Name, Describe(deployment));

            await cluster.RecordEventAsync(deployment, "SelfHealGaveUp",
                $"Still stuck after an automatic restart ({Describe(deployment)}). The watchdog will not "
                + "retry until the deployment is healthy again. Check the kube-controller-manager, then try: "
                + $"kubectl rollout restart deployment/{deployment.Name} -n {deployment.Namespace}",
                ct);

            return;
        }

        if (action == SelfHealAction.ClearMark)
        {
            await cluster.SetMarkAsync(deployment, SelfHealMark.None, ct);
        }
    }

    /// <summary>
    /// Keeps the stopwatch on a stuck Deployment and answers when this unbroken stretch began.
    /// </summary>
    private DateTimeOffset? KeepTime(DeploymentState deployment, DateTimeOffset now)
    {
        DeploymentKey key = new DeploymentKey(deployment.Namespace, deployment.Name);
        StuckReason reason = deployment.Stuck;

        if (reason == StuckReason.NotStuck)
        {
            stuck.Remove(key);
            return null;
        }

        // A rollout that looks stalled but has more up-to-date pods than last time is
        // moving after all; we just happened to look between two pods. Its clock starts over.

        bool movedSinceLastLook = stuck.TryGetValue(key, out StuckMemory? before)
            && reason == StuckReason.RolloutNotProgressing
            && before.Reason == StuckReason.RolloutNotProgressing
            && before.UpdatedReplicas != deployment.UpdatedReplicas;

        if (before is null || movedSinceLastLook)
        {
            stuck[key] = new StuckMemory(now, reason, deployment.UpdatedReplicas);
            return now;
        }

        stuck[key] = before with { Reason = reason, UpdatedReplicas = deployment.UpdatedReplicas };
        return before.Since;
    }

    private static string Describe(DeploymentState deployment)
    {
        return deployment.Stuck switch
        {
            StuckReason.ChangeNotObserved =>
                $"the deployment controller has not acted on the latest change (generation "
                + $"{deployment.Generation}, observed {deployment.ObservedGeneration})",
            StuckReason.NoPodsCreated =>
                $"{deployment.DesiredReplicas} replica(s) wanted and no pods exist",
            StuckReason.RolloutNotProgressing =>
                $"{deployment.UpdatedReplicas} of {deployment.DesiredReplicas} replicas up to date and no progress",
            _ => "it recovered",
        };
    }
}

/// <summary>
/// The one number the watchdog publishes: how many times it restarted each Deployment.
/// Written in the Prometheus text format by hand — it is a single counter, and a metrics
/// library would be the larger part of this program.
/// </summary>
public sealed class SelfHealMetrics
{
    private readonly Lock gate = new Lock();

    private readonly SortedDictionary<(string Namespace, string Name), long> restarts =
        new SortedDictionary<(string Namespace, string Name), long>();

    private long? leaderTransitions;

    /// <summary>
    /// Makes sure a watched Deployment has a series, starting at zero. Without this the
    /// series would first appear already at 1, and <c>increase()</c> over a series that is
    /// born at 1 is 0 — the alert would sleep through the first restart.
    /// </summary>
    public void Track(DeploymentKey key)
    {
        lock (gate)
        {
            restarts.TryAdd((key.Namespace, key.Name), 0);
        }
    }

    public void CountRestart(DeploymentKey key)
    {
        lock (gate)
        {
            restarts.TryGetValue((key.Namespace, key.Name), out long soFar);
            restarts[(key.Namespace, key.Name)] = soFar + 1;
        }
    }

    public void SetLeaderTransitions(long? transitions)
    {
        lock (gate)
        {
            leaderTransitions = transitions;
        }
    }

    public void KeepOnly(IReadOnlySet<DeploymentKey> watched)
    {
        lock (gate)
        {
            foreach ((string Namespace, string Name) key in restarts.Keys.ToList())
            {
                if (!watched.Contains(new DeploymentKey(key.Namespace, key.Name)))
                {
                    restarts.Remove(key);
                }
            }
        }
    }

    public string Render()
    {
        StringBuilder text = new StringBuilder();
        text.Append("# HELP entkube_selfheal_restarts_total Restarts issued by the EntKube self-heal watchdog.\n");
        text.Append("# TYPE entkube_selfheal_restarts_total counter\n");

        lock (gate)
        {
            foreach (KeyValuePair<(string Namespace, string Name), long> series in restarts)
            {
                text.Append("entkube_selfheal_restarts_total{namespace=\"")
                    .Append(Escape(series.Key.Namespace))
                    .Append("\",deployment=\"")
                    .Append(Escape(series.Key.Name))
                    .Append("\"} ")
                    .Append(series.Value.ToString(CultureInfo.InvariantCulture))
                    .Append('\n');
            }

            // Published only when the lease could be read. A zero would claim "no failovers".
            if (leaderTransitions is long transitions)
            {
                text.Append("# HELP entkube_selfheal_controller_manager_leader_transitions ")
                    .Append("Times the kube-controller-manager leader lease has changed hands.\n");
                text.Append("# TYPE entkube_selfheal_controller_manager_leader_transitions gauge\n");
                text.Append("entkube_selfheal_controller_manager_leader_transitions ")
                    .Append(transitions.ToString(CultureInfo.InvariantCulture))
                    .Append('\n');
            }
        }

        return text.ToString();
    }

    private static string Escape(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
    }
}
