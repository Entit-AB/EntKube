namespace EntKube.SelfHeal;

/// <summary>
/// Why a Deployment looks abandoned by the Kubernetes deployment controller.
/// </summary>
public enum StuckReason
{
    NotStuck,

    /// <summary>Somebody changed the Deployment and the controller has not looked at it since.</summary>
    ChangeNotObserved,

    /// <summary>Replicas are wanted and not a single pod exists.</summary>
    NoPodsCreated,

    /// <summary>Fewer up-to-date pods than wanted, and nothing the controller could be waiting for.</summary>
    RolloutNotProgressing,
}

/// <summary>
/// What the watchdog left on a Deployment the last time it acted, so that the next look —
/// even by a freshly started watchdog — knows where the story stands.
/// </summary>
public enum SelfHealMark
{
    None,

    /// <summary>A restart was issued and we are waiting to see whether it helped.</summary>
    Restarted,

    /// <summary>The restart did not help. No more restarts until the Deployment is healthy again.</summary>
    GaveUp,
}

/// <summary>What the watchdog should do with one Deployment right now.</summary>
public enum SelfHealAction
{
    None,
    Restart,
    GiveUp,
    ClearMark,
}

/// <summary>
/// The patience the watchdog has, in one place. The numbers come from the incident review:
/// three minutes is longer than any healthy scale-from-zero, fifteen keeps a flapping
/// Deployment from being restarted in a loop, and five is how long a restart gets to work.
/// </summary>
public sealed record SelfHealPolicy(
    TimeSpan StuckBeforeRestart,
    TimeSpan BetweenRestarts,
    TimeSpan GiveUpAfterRestart)
{
    public static SelfHealPolicy Default { get; } = new SelfHealPolicy(
        TimeSpan.FromMinutes(3),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(5));
}

/// <summary>
/// The handful of facts about a Deployment the watchdog reads, and its own verdict on them.
/// </summary>
public sealed record DeploymentState(
    string Namespace,
    string Name,
    long Generation,
    long ObservedGeneration,
    int DesiredReplicas,
    int Replicas,
    int UpdatedReplicas,
    int AvailableReplicas,
    bool Paused,
    DateTimeOffset? LastSelfHealRestart,
    SelfHealMark Mark)
{
    /// <summary>
    /// Does this Deployment look like the controller has stopped working on it?
    /// The three signs are checked from the most certain to the least.
    /// </summary>
    public StuckReason Stuck
    {
        get
        {
            // The clearest sign: the Deployment was changed, and the controller's own
            // record of what it last looked at is older than that change.

            if (Generation > ObservedGeneration)
            {
                return StuckReason.ChangeNotObserved;
            }

            // Pods are wanted and none exist at all. A working controller creates the
            // first pod within a second or two of being asked.

            if (DesiredReplicas > 0 && Replicas == 0)
            {
                return StuckReason.NoPodsCreated;
            }

            // Fewer up-to-date pods than wanted. That alone is just a rollout in flight,
            // so we only call it stuck when every pod that exists is already available:
            // then there is nothing for the controller to be waiting on, and it still has
            // not made the next one. A pod that is slow to start, or cannot start, is a
            // different problem that a restart would only make worse.

            if (UpdatedReplicas < DesiredReplicas && Replicas == AvailableReplicas)
            {
                return StuckReason.RolloutNotProgressing;
            }

            return StuckReason.NotStuck;
        }
    }
}

public static class SelfHealDecision
{
    /// <summary>
    /// The watchdog looks at one Deployment and decides what, if anything, to do.
    /// <paramref name="stuckSince"/> is when the watchdog first saw it stuck in this
    /// unbroken stretch, or null when it is not stuck.
    /// </summary>
    public static SelfHealAction Decide(
        DeploymentState deployment, DateTimeOffset? stuckSince, DateTimeOffset now, SelfHealPolicy policy)
    {
        // A paused Deployment is somebody's deliberate choice. We neither heal it nor
        // tidy up after ourselves while it is paused.

        if (deployment.Paused)
        {
            return SelfHealAction.None;
        }

        // Healthy. The only thing left to do is remove the mark of an earlier episode,
        // so the next time it gets stuck we start again from the beginning.

        if (deployment.Stuck == StuckReason.NotStuck || stuckSince is null)
        {
            return deployment.Mark == SelfHealMark.None ? SelfHealAction.None : SelfHealAction.ClearMark;
        }

        // We already gave up on this episode. A second restart will not do what the
        // first could not; the alert brings a person.

        if (deployment.Mark == SelfHealMark.GaveUp)
        {
            return SelfHealAction.None;
        }

        // We restarted it and it is still stuck. Give the restart its five minutes,
        // then stop trying.

        if (deployment.Mark == SelfHealMark.Restarted)
        {
            bool restartHadItsChance = deployment.LastSelfHealRestart is null
                || now - deployment.LastSelfHealRestart.Value >= policy.GiveUpAfterRestart;

            return restartHadItsChance ? SelfHealAction.GiveUp : SelfHealAction.None;
        }

        // Stuck, and nothing tried yet in this episode. Wait out the three minutes —
        // most short stalls resolve themselves.

        if (now - stuckSince.Value <= policy.StuckBeforeRestart)
        {
            return SelfHealAction.None;
        }

        // An earlier episode was healed recently. Hold back so a Deployment that keeps
        // falling over is not restarted more than once a quarter of an hour.

        bool restartedRecently = deployment.LastSelfHealRestart is not null
            && now - deployment.LastSelfHealRestart.Value < policy.BetweenRestarts;

        return restartedRecently ? SelfHealAction.None : SelfHealAction.Restart;
    }
}
