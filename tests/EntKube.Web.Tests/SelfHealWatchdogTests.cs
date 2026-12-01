using EntKube.SelfHeal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Tests for one round of the watchdog: which Deployments it looks after, how it keeps
/// time on a stuck one, and what it leaves behind when it acts — the restart itself, an
/// Event on the Deployment, and the counter the SelfHealRestart alert reads.
///
/// The cluster is a fake that remembers what it was asked to do. What is NOT covered here
/// is the real Kubernetes adapter (the list calls and the patch body on the wire); that is
/// exercised by the runbook's reproduction in a test namespace.
/// </summary>
public class SelfHealWatchdogTests
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero);

    private sealed class FakeCluster : IDeploymentCluster
    {
        public List<ObservedDeployment> Deployments { get; } = new List<ObservedDeployment>();

        public HashSet<DeploymentKey> ScaledByKeda { get; } = new HashSet<DeploymentKey>();

        public List<string> Restarted { get; } = new List<string>();

        public List<(string Name, SelfHealMark Mark)> Marks { get; } = new List<(string, SelfHealMark)>();

        public List<(string Name, string Reason, string Message)> Events { get; } =
            new List<(string, string, string)>();

        public string? RefusesToPatch { get; set; }

        public long? LeaderTransitions { get; set; }

        public Task<long?> ReadControllerManagerLeaderTransitionsAsync(CancellationToken ct)
        {
            return Task.FromResult(LeaderTransitions);
        }

        public Task<IReadOnlyList<ObservedDeployment>> ListDeploymentsAsync(CancellationToken ct)
        {
            return Task.FromResult<IReadOnlyList<ObservedDeployment>>(Deployments.ToList());
        }

        public Task<IReadOnlySet<DeploymentKey>> ListKedaTargetsAsync(CancellationToken ct)
        {
            return Task.FromResult<IReadOnlySet<DeploymentKey>>(ScaledByKeda);
        }

        public Task RestartAsync(DeploymentState deployment, DateTimeOffset now, CancellationToken ct)
        {
            if (deployment.Name == RefusesToPatch)
            {
                throw new InvalidOperationException("the API server said no");
            }

            Restarted.Add(deployment.Name);
            return Task.CompletedTask;
        }

        public Task SetMarkAsync(DeploymentState deployment, SelfHealMark mark, CancellationToken ct)
        {
            Marks.Add((deployment.Name, mark));
            return Task.CompletedTask;
        }

        public Task RecordEventAsync(
            DeploymentState deployment, string reason, string message, CancellationToken ct)
        {
            Events.Add((deployment.Name, reason, message));
            return Task.CompletedTask;
        }
    }

    private static DeploymentState Stuck(string name, int updated = 0, int desired = 1, int replicas = 0) =>
        new DeploymentState("flow", name, 5, 4, desired, replicas, updated, replicas, false, null, SelfHealMark.None);

    private static DeploymentState Healthy(string name, SelfHealMark mark = SelfHealMark.None) =>
        new DeploymentState("flow", name, 4, 4, 1, 1, 1, 1, false, null, mark);

    private static (SelfHealWatchdog Watchdog, FakeCluster Cluster, SelfHealMetrics Metrics) Build()
    {
        FakeCluster cluster = new FakeCluster();
        SelfHealMetrics metrics = new SelfHealMetrics();
        SelfHealWatchdog watchdog = new SelfHealWatchdog(
            cluster, metrics, SelfHealPolicy.Default, NullLogger<SelfHealWatchdog>.Instance);

        return (watchdog, cluster, metrics);
    }

    /// <summary>Two looks, four minutes apart: long enough for a stuck Deployment to be restarted.</summary>
    private static async Task LookTwiceAsync(SelfHealWatchdog watchdog)
    {
        await watchdog.TickAsync(Start, CancellationToken.None);
        await watchdog.TickAsync(Start.AddMinutes(4), CancellationToken.None);
    }

    [Fact]
    public async Task Tick_ADeploymentKedaScalesThatStaysStuck_IsRestartedOnce()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics metrics) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Stuck("flow-sql-activity"), null));
        cluster.ScaledByKeda.Add(new DeploymentKey("flow", "flow-sql-activity"));

        await LookTwiceAsync(watchdog);

        cluster.Restarted.Should().Equal("flow-sql-activity");
        metrics.Render().Should().Contain(
            "entkube_selfheal_restarts_total{namespace=\"flow\",deployment=\"flow-sql-activity\"} 1");
    }

    [Fact]
    public async Task Tick_ARestart_LeavesAnEventOnTheDeploymentSayingWhy()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics _) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Stuck("flow-sql-activity"), null));
        cluster.ScaledByKeda.Add(new DeploymentKey("flow", "flow-sql-activity"));

        await LookTwiceAsync(watchdog);

        cluster.Events.Should().ContainSingle();
        cluster.Events[0].Reason.Should().Be("SelfHealRestart");
        cluster.Events[0].Message.Should().Contain("generation 5").And.Contain("observed 4");
    }

    [Fact]
    public async Task Tick_ADeploymentNobodyAskedUsToWatch_IsNeverTouched()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics metrics) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Stuck("someone-elses"), null));

        await LookTwiceAsync(watchdog);

        cluster.Restarted.Should().BeEmpty();
        metrics.Render().Should().NotContain("someone-elses");
    }

    [Fact]
    public async Task Tick_ADeploymentLabelledForSelfHeal_IsWatchedWithoutKeda()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics _) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Stuck("labelled"), true));

        await LookTwiceAsync(watchdog);

        cluster.Restarted.Should().Equal("labelled");
    }

    [Fact]
    public async Task Tick_AKedaTargetLabelledFalse_IsLeftAlone()
    {
        // The label is also the way out: an owner who does not want restarts says so.
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics _) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Stuck("opted-out"), false));
        cluster.ScaledByKeda.Add(new DeploymentKey("flow", "opted-out"));

        await LookTwiceAsync(watchdog);

        cluster.Restarted.Should().BeEmpty();
    }

    [Fact]
    public async Task Tick_BeforeAnyRestart_TheCounterAlreadyExistsAtZero()
    {
        // increase() over a series that is BORN at 1 is 0, so an alert on it would miss
        // the first restart of every Deployment. The series has to exist before it moves.
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics metrics) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Healthy("flow-sql-activity"), true));

        await watchdog.TickAsync(Start, CancellationToken.None);

        metrics.Render().Should().Contain(
            "entkube_selfheal_restarts_total{namespace=\"flow\",deployment=\"flow-sql-activity\"} 0");
    }

    [Fact]
    public async Task Tick_ARolloutThatKeepsMoving_IsNotRestarted()
    {
        // Each look happens to catch it between pods — all existing pods available, more
        // still to come — but the count of updated pods moved, so it is not stuck.
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics _) = Build();

        for (int minute = 0; minute <= 6; minute += 2)
        {
            int updated = 1 + (minute / 2);
            cluster.Deployments.Clear();
            cluster.Deployments.Add(new ObservedDeployment(
                new DeploymentState("flow", "rolling", 4, 4, 8, 8, updated, 8, false, null, SelfHealMark.None),
                true));

            await watchdog.TickAsync(Start.AddMinutes(minute), CancellationToken.None);
        }

        cluster.Restarted.Should().BeEmpty();
    }

    [Fact]
    public async Task Tick_ADeploymentThatRecoversInBetween_StartsItsThreeMinutesAgain()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics _) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Stuck("flapping"), true));
        await watchdog.TickAsync(Start, CancellationToken.None);

        cluster.Deployments[0] = new ObservedDeployment(Healthy("flapping"), true);
        await watchdog.TickAsync(Start.AddMinutes(2), CancellationToken.None);

        cluster.Deployments[0] = new ObservedDeployment(Stuck("flapping"), true);
        await watchdog.TickAsync(Start.AddMinutes(4), CancellationToken.None);

        cluster.Restarted.Should().BeEmpty();
    }

    [Fact]
    public async Task Tick_StillStuckFiveMinutesAfterTheRestart_MarksItGivenUpAndSaysSo()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics _) = Build();
        DeploymentState restartedAndStillStuck = Stuck("flow-sql-activity") with
        {
            LastSelfHealRestart = Start.AddMinutes(-5),
            Mark = SelfHealMark.Restarted,
        };
        cluster.Deployments.Add(new ObservedDeployment(restartedAndStillStuck, true));

        await watchdog.TickAsync(Start, CancellationToken.None);

        cluster.Restarted.Should().BeEmpty();
        cluster.Marks.Should().Equal(("flow-sql-activity", SelfHealMark.GaveUp));
        cluster.Events.Should().ContainSingle().Which.Reason.Should().Be("SelfHealGaveUp");
        cluster.Events[0].Message.Should().Contain("kubectl rollout restart deployment/flow-sql-activity -n flow");
    }

    [Fact]
    public async Task Tick_HealthyAgain_RemovesTheMark()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics _) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Healthy("flow-sql-activity", SelfHealMark.Restarted), true));

        await watchdog.TickAsync(Start, CancellationToken.None);

        cluster.Marks.Should().Equal(("flow-sql-activity", SelfHealMark.None));
    }

    [Fact]
    public async Task Tick_OneDeploymentThatCannotBePatched_DoesNotStopTheOthers()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics metrics) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Stuck("a-refuses"), true));
        cluster.Deployments.Add(new ObservedDeployment(Stuck("b-works"), true));
        cluster.RefusesToPatch = "a-refuses";

        await LookTwiceAsync(watchdog);

        cluster.Restarted.Should().Equal("b-works");

        // A restart that did not happen is not counted as one.
        metrics.Render().Should().Contain("deployment=\"a-refuses\"} 0");
    }

    [Fact]
    public async Task Tick_ADeploymentThatIsDeleted_TakesItsCounterWithIt()
    {
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics metrics) = Build();
        cluster.Deployments.Add(new ObservedDeployment(Healthy("short-lived"), true));
        await watchdog.TickAsync(Start, CancellationToken.None);

        cluster.Deployments.Clear();
        await watchdog.TickAsync(Start.AddMinutes(1), CancellationToken.None);

        metrics.Render().Should().NotContain("short-lived");
    }

    [Fact]
    public async Task Tick_PublishesHowOftenTheControllerManagerHasChangedLeader()
    {
        // The incident began with a controller-manager failover. Nothing else in a hosted
        // cluster exposes that, so the watchdog reads the leader lease and reports the count.
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics metrics) = Build();
        cluster.LeaderTransitions = 17;

        await watchdog.TickAsync(Start, CancellationToken.None);

        metrics.Render().Should().Contain("entkube_selfheal_controller_manager_leader_transitions 17\n");
    }

    [Fact]
    public async Task Tick_WhenTheLeaseCannotBeSeen_PublishesNoNumberRatherThanAZero()
    {
        // A zero would read as "no failovers". Absent is the honest answer, and the alert
        // on it simply never fires.
        (SelfHealWatchdog watchdog, FakeCluster cluster, SelfHealMetrics metrics) = Build();
        cluster.LeaderTransitions = null;

        await watchdog.TickAsync(Start, CancellationToken.None);

        metrics.Render().Should().NotContain("entkube_selfheal_controller_manager_leader_transitions ");
    }

    [Fact]
    public void Render_LabelValuesWithQuotes_AreEscaped()
    {
        SelfHealMetrics metrics = new SelfHealMetrics();
        metrics.Track(new DeploymentKey("flow", "odd\"name"));

        metrics.Render().Should().Contain("deployment=\"odd\\\"name\"");
    }
}
