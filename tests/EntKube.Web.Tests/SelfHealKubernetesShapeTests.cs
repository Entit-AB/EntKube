using System.Text.Json.Nodes;
using EntKube.SelfHeal;
using FluentAssertions;
using k8s.Models;

namespace EntKube.Web.Tests;

/// <summary>
/// Tests for the translation between Kubernetes' own shapes and the watchdog's: reading a
/// Deployment, reading which Deployments KEDA scales, and the body of the patches it sends.
///
/// These pin the words on the wire — the annotation a rollout restart sets, and the marks
/// the watchdog leaves for itself. The calls that carry them are not covered here.
/// </summary>
public class SelfHealKubernetesShapeTests
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero);

    private static V1Deployment Deployment(
        int? replicas = 2,
        IDictionary<string, string>? labels = null,
        IDictionary<string, string>? annotations = null,
        V1DeploymentStatus? status = null)
    {
        return new V1Deployment
        {
            Metadata = new V1ObjectMeta
            {
                Name = "flow-sql-activity",
                NamespaceProperty = "flow",
                Generation = 7,
                Labels = labels,
                Annotations = annotations,
            },
            Spec = new V1DeploymentSpec { Replicas = replicas },
            Status = status,
        };
    }

    [Fact]
    public void Read_ADeployment_CarriesOverWhatTheWatchdogJudgesBy()
    {
        V1Deployment deployment = Deployment(status: new V1DeploymentStatus
        {
            ObservedGeneration = 6,
            Replicas = 2,
            UpdatedReplicas = 1,
            AvailableReplicas = 2,
        });

        ObservedDeployment read = KubernetesShapes.Read(deployment);

        read.State.Should().Be(new DeploymentState(
            "flow", "flow-sql-activity", 7, 6, 2, 2, 1, 2, false, null, SelfHealMark.None));
        read.SelfHealLabel.Should().BeNull();
    }

    [Fact]
    public void Read_ADeploymentTheControllerNeverTouched_CountsEverythingAsZero()
    {
        // A brand-new Deployment has no status at all yet.
        ObservedDeployment read = KubernetesShapes.Read(Deployment(status: null));

        read.State.ObservedGeneration.Should().Be(0);
        read.State.Replicas.Should().Be(0);
        read.State.Stuck.Should().Be(StuckReason.ChangeNotObserved);
    }

    [Fact]
    public void Read_NoReplicaCountGiven_MeansOne()
    {
        // Kubernetes' own default; reading it as zero would hide a Deployment with no pods.
        KubernetesShapes.Read(Deployment(replicas: null)).State.DesiredReplicas.Should().Be(1);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("yes please", null)]
    public void Read_TheSelfHealLabel_IsTheOwnersWord(string value, bool? expected)
    {
        V1Deployment deployment = Deployment(
            labels: new Dictionary<string, string> { ["entkube.io/self-heal"] = value });

        KubernetesShapes.Read(deployment).SelfHealLabel.Should().Be(expected);
    }

    [Fact]
    public void Read_TheMarksTheWatchdogLeft_ComeBack()
    {
        V1Deployment deployment = Deployment(annotations: new Dictionary<string, string>
        {
            ["entkube.io/self-heal-restarted-at"] = "2026-11-30T06:55:00Z",
            ["entkube.io/self-heal-state"] = "gave-up",
        });

        DeploymentState state = KubernetesShapes.Read(deployment).State;

        state.LastSelfHealRestart.Should().Be(Now.AddMinutes(-5));
        state.Mark.Should().Be(SelfHealMark.GaveUp);
    }

    [Fact]
    public void KedaTargets_ReadsTheDeploymentEachScaledObjectScales()
    {
        JsonNode list = JsonNode.Parse("""
            {"items":[
              {"metadata":{"namespace":"flow","name":"sql"},
               "spec":{"scaleTargetRef":{"name":"flow-sql-activity"}}},
              {"metadata":{"namespace":"flow","name":"store"},
               "spec":{"scaleTargetRef":{"kind":"Deployment","name":"flow-data-store-activity"}}},
              {"metadata":{"namespace":"db","name":"sts"},
               "spec":{"scaleTargetRef":{"kind":"StatefulSet","name":"not-a-deployment"}}},
              {"metadata":{"namespace":"odd","name":"empty"},"spec":{}}
            ]}
            """)!;

        IReadOnlySet<DeploymentKey> targets = KubernetesShapes.KedaTargets(list);

        // No kind means Deployment — that is KEDA's default, and the incident's two
        // ScaledObjects were written exactly that way.
        targets.Should().BeEquivalentTo(new[]
        {
            new DeploymentKey("flow", "flow-sql-activity"),
            new DeploymentKey("flow", "flow-data-store-activity"),
        });
    }

    [Fact]
    public void RestartPatch_SetsTheSameAnnotationRolloutRestartDoes_AndLeavesTheMark()
    {
        JsonNode patch = JsonNode.Parse(KubernetesShapes.RestartPatch(Now))!;

        patch["spec"]!["template"]!["metadata"]!["annotations"]!["kubectl.kubernetes.io/restartedAt"]!
            .GetValue<string>().Should().Be("2026-11-30T07:00:00Z");
        patch["metadata"]!["annotations"]!["entkube.io/self-heal-restarted-at"]!
            .GetValue<string>().Should().Be("2026-11-30T07:00:00Z");
        patch["metadata"]!["annotations"]!["entkube.io/self-heal-state"]!
            .GetValue<string>().Should().Be("restarted");
    }

    [Fact]
    public void MarkPatch_GivingUp_TouchesNothingThatWouldRollThePods()
    {
        JsonNode patch = JsonNode.Parse(KubernetesShapes.MarkPatch(SelfHealMark.GaveUp))!;

        patch["metadata"]!["annotations"]!["entkube.io/self-heal-state"]!.GetValue<string>().Should().Be("gave-up");
        patch["spec"].Should().BeNull();
    }

    [Fact]
    public void MarkPatch_Clearing_RemovesTheStateButKeepsWhenItWasLastRestarted()
    {
        // The time of the last restart has to survive: it is what holds the next episode
        // to one restart per fifteen minutes.
        JsonObject annotations = JsonNode.Parse(KubernetesShapes.MarkPatch(SelfHealMark.None))!
            ["metadata"]!["annotations"]!.AsObject();

        annotations.ContainsKey("entkube.io/self-heal-state").Should().BeTrue();
        annotations["entkube.io/self-heal-state"].Should().BeNull();
        annotations.ContainsKey("entkube.io/self-heal-restarted-at").Should().BeFalse();
    }
}
