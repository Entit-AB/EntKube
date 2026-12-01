using EntKube.SelfHeal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// Tests for the rule that decides whether a Deployment has been abandoned by the
/// Kubernetes deployment controller, and what the watchdog does about it.
///
/// The failure being guarded against happened on 2026-11-30: KEDA asked for replicas,
/// the controller-manager had just failed over, and two Deployments sat at zero pods
/// for six hours with messages queueing. A rollout restart fixed both at once. Every
/// case here is about restarting exactly that situation, once, and nothing else — a
/// watchdog that restarts healthy rollouts is its own incident.
/// </summary>
public class SelfHealDecisionTests
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero);

    private static readonly SelfHealPolicy Policy = SelfHealPolicy.Default;

    /// <summary>A healthy single-replica Deployment; each test bends the one field it is about.</summary>
    private static DeploymentState Deployment(
        long generation = 4,
        long observedGeneration = 4,
        int desired = 1,
        int replicas = 1,
        int updated = 1,
        int available = 1,
        bool paused = false,
        DateTimeOffset? lastRestart = null,
        SelfHealMark mark = SelfHealMark.None)
    {
        return new DeploymentState(
            "flow", "flow-sql-activity",
            generation, observedGeneration,
            desired, replicas, updated, available,
            paused, lastRestart, mark);
    }

    // ── What counts as stuck ────────────────────────────────────────────────────────

    [Fact]
    public void Stuck_AHealthyDeployment_IsNotStuck()
    {
        Deployment().Stuck.Should().Be(StuckReason.NotStuck);
    }

    [Fact]
    public void Stuck_ScaledToZeroOnPurpose_IsNotStuck()
    {
        // Scale-to-zero is the whole point: nothing asked for, nothing running.
        Deployment(desired: 0, replicas: 0, updated: 0, available: 0)
            .Stuck.Should().Be(StuckReason.NotStuck);
    }

    [Fact]
    public void Stuck_TheControllerHasNotSeenTheLatestChange_IsStuck()
    {
        // The incident itself: KEDA wrote spec.replicas, the generation moved, and the
        // controller never caught up.
        Deployment(generation: 5, observedGeneration: 4)
            .Stuck.Should().Be(StuckReason.ChangeNotObserved);
    }

    [Fact]
    public void Stuck_ReplicasWantedButNoPodsExist_IsStuck()
    {
        Deployment(desired: 2, replicas: 0, updated: 0, available: 0)
            .Stuck.Should().Be(StuckReason.NoPodsCreated);
    }

    [Fact]
    public void Stuck_TooFewUpdatedPodsAndNothingLeftToWaitFor_IsStuck()
    {
        // Every pod that exists is available, so the controller has no reason to be
        // waiting — and yet it has not created the rest.
        Deployment(desired: 3, replicas: 1, updated: 1, available: 1)
            .Stuck.Should().Be(StuckReason.RolloutNotProgressing);
    }

    [Fact]
    public void Stuck_TooFewUpdatedPodsWhileANewPodIsStillStarting_IsNotStuck()
    {
        // A slow start or a broken image: the controller did its part and is waiting on
        // the pod. Restarting would only throw away the progress, so this is left to the
        // ordinary rollout alerts.
        Deployment(desired: 3, replicas: 4, updated: 1, available: 3)
            .Stuck.Should().Be(StuckReason.NotStuck);
    }

    // ── What the watchdog does about it ─────────────────────────────────────────────

    [Fact]
    public void Decide_StuckForLessThanThreeMinutes_Waits()
    {
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(generation: 5), Now.AddMinutes(-2), Now, Policy);

        action.Should().Be(SelfHealAction.None);
    }

    [Fact]
    public void Decide_StuckForMoreThanThreeMinutes_Restarts()
    {
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(generation: 5), Now.AddMinutes(-3).AddSeconds(-1), Now, Policy);

        action.Should().Be(SelfHealAction.Restart);
    }

    [Fact]
    public void Decide_RestartedLessThanFifteenMinutesAgo_DoesNotRestartAgain()
    {
        // An earlier episode was healed (so no mark is left), and it has gone wrong again
        // within the quarter hour. One restart per Deployment per fifteen minutes.
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(generation: 5, lastRestart: Now.AddMinutes(-14)),
            Now.AddMinutes(-4), Now, Policy);

        action.Should().Be(SelfHealAction.None);
    }

    [Fact]
    public void Decide_RestartedMoreThanFifteenMinutesAgo_MayRestartAgain()
    {
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(generation: 5, lastRestart: Now.AddMinutes(-16)),
            Now.AddMinutes(-4), Now, Policy);

        action.Should().Be(SelfHealAction.Restart);
    }

    [Fact]
    public void Decide_StillStuckFourMinutesAfterARestart_KeepsWaiting()
    {
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(generation: 6, observedGeneration: 4,
                lastRestart: Now.AddMinutes(-4), mark: SelfHealMark.Restarted),
            Now.AddMinutes(-8), Now, Policy);

        action.Should().Be(SelfHealAction.None);
    }

    [Fact]
    public void Decide_StillStuckFiveMinutesAfterARestart_GivesUp()
    {
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(generation: 6, observedGeneration: 4,
                lastRestart: Now.AddMinutes(-5), mark: SelfHealMark.Restarted),
            Now.AddMinutes(-9), Now, Policy);

        action.Should().Be(SelfHealAction.GiveUp);
    }

    [Fact]
    public void Decide_AfterGivingUp_NeverRestartsAgainHoweverLongItStaysStuck()
    {
        // The restart did not help, so another will not either. From here it is the
        // alert's job to bring a person.
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(generation: 6, observedGeneration: 4,
                lastRestart: Now.AddHours(-3), mark: SelfHealMark.GaveUp),
            Now.AddHours(-4), Now, Policy);

        action.Should().Be(SelfHealAction.None);
    }

    [Theory]
    [InlineData(SelfHealMark.Restarted)]
    [InlineData(SelfHealMark.GaveUp)]
    public void Decide_HealthyAgainWithAMarkLeftBehind_ClearsTheMark(SelfHealMark mark)
    {
        // Clearing the mark is what lets the next episode be healed.
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(lastRestart: Now.AddMinutes(-2), mark: mark), null, Now, Policy);

        action.Should().Be(SelfHealAction.ClearMark);
    }

    [Fact]
    public void Decide_HealthyWithNoMark_DoesNothing()
    {
        SelfHealAction action = SelfHealDecision.Decide(Deployment(), null, Now, Policy);

        action.Should().Be(SelfHealAction.None);
    }

    [Fact]
    public void Decide_APausedDeployment_IsLeftAlone()
    {
        // Someone paused it on purpose; an unfinished rollout is what they asked for.
        SelfHealAction action = SelfHealDecision.Decide(
            Deployment(desired: 3, replicas: 1, updated: 1, available: 1, paused: true),
            Now.AddHours(-1), Now, Policy);

        action.Should().Be(SelfHealAction.None);
    }
}
