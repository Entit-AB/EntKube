using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The resource tree could show the logs of one pod at a time. A Deployment with three replicas
/// meant opening three panels to find the one that failed. These tests pin the two decisions behind
/// "the logs of a workload": which pods count as the workload's, and how several pods' output is
/// shown without losing track of which pod said what.
/// </summary>
public class ResourceTreeWorkloadLogsTests
{
    private static DeploymentResource Node(string kind, string name, params DeploymentResource[] children) => new()
    {
        Id = Guid.NewGuid(), Group = "", Version = "v1", Kind = kind, Name = name,
        ChildResources = [.. children],
    };

    [Fact]
    public void PodsUnder_DeploymentWithTwoReplicaSets_ReturnsEveryPodBeneathIt()
    {
        // Arrange — a rollout in progress: the old ReplicaSet still has a pod
        DeploymentResource deployment = Node("Deployment", "web",
            Node("ReplicaSet", "web-7d9f8c6b5d", Node("Pod", "web-7d9f8c6b5d-x2k4p"), Node("Pod", "web-7d9f8c6b5d-b7n2q")),
            Node("ReplicaSet", "web-5b6c7d8f9", Node("Pod", "web-5b6c7d8f9-zk2m4")));

        // Act
        IReadOnlyList<string> pods = ResourceTreePanel.PodsUnder(deployment);

        // Assert
        pods.Should().Equal("web-5b6c7d8f9-zk2m4", "web-7d9f8c6b5d-b7n2q", "web-7d9f8c6b5d-x2k4p");
    }

    [Fact]
    public void PodsUnder_ResourceThatRunsNothing_ReturnsNoPods()
    {
        // Act
        IReadOnlyList<string> pods = ResourceTreePanel.PodsUnder(Node("Secret", "db-creds"));

        // Assert — so a Secret is never offered a logs button
        pods.Should().BeEmpty();
    }

    [Fact]
    public void JoinPodLogs_TwoPods_KeepsEachPodsLinesUnderItsOwnHeading()
    {
        // Act
        string text = ResourceTreePanel.JoinPodLogs(
        [
            ("web-1", "app", "started\nlistening"),
            ("web-2", "app", ""),
        ]);

        // Assert — the heading names the pod and container; a silent pod says so instead of vanishing
        text.Should().Be(
            "── pod web-1 · container app ──\nstarted\nlistening\n\n"
            + "── pod web-2 · container app ──\n(no log output retained)");
    }
}
