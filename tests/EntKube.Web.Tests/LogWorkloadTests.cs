using System.Text.RegularExpressions;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// A log line records the pod that wrote it and nothing about what owns that pod. These tests pin
/// how a pod's name is read back into the workload behind it — the Deployment, StatefulSet,
/// DaemonSet, Job or CronJob an operator actually thinks in — and how a chosen workload is turned
/// into the question "which pods are yours?" that every log store can answer.
/// </summary>
public class LogWorkloadTests
{
    [Theory]
    [InlineData("api-7d9f8c6b5d-x2k4p", LogWorkloadKind.Deployment, "api")]
    [InlineData("payments-api-5b6c7d8f9-zk2m4", LogWorkloadKind.Deployment, "payments-api")]
    [InlineData("postgres-0", LogWorkloadKind.StatefulSet, "postgres")]
    [InlineData("kafka-broker-12", LogWorkloadKind.StatefulSet, "kafka-broker")]
    [InlineData("node-exporter-x7k2p", LogWorkloadKind.DaemonSetOrJob, "node-exporter")]
    [InlineData("nightly-backup-29871360-q8w7z", LogWorkloadKind.CronJob, "nightly-backup")]
    [InlineData("debug-shell", LogWorkloadKind.Pod, "debug-shell")]
    public void FromPod_RecognisedPodName_ReturnsTheOwningWorkload(string pod, LogWorkloadKind kind, string name)
    {
        // Act
        LogWorkload? workload = LogWorkload.FromPod(pod);

        // Assert
        workload.Should().NotBeNull();
        workload!.Kind.Should().Be(kind);
        workload.Name.Should().Be(name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a pod name")]
    [InlineData("quote\"in-name")]
    public void FromPod_NotAKubernetesName_ReturnsNull(string? pod)
    {
        // Act
        LogWorkload? workload = LogWorkload.FromPod(pod);

        // Assert — a line with no usable pod belongs to no workload, rather than to a made-up one
        workload.Should().BeNull();
    }

    [Fact]
    public void FromPod_VowelsInTheLastSegment_IsNotMistakenForAGeneratedSuffix()
    {
        // Kubernetes never puts a vowel in a generated suffix, so "store" here is part of the name.
        // Reading it as a suffix would file this pod under a workload called "object".

        // Act
        LogWorkload? workload = LogWorkload.FromPod("object-store");

        // Assert
        workload!.Kind.Should().Be(LogWorkloadKind.Pod);
        workload.Name.Should().Be("object-store");
    }

    [Fact]
    public void Owns_PodOfADifferentWorkloadSharingThePrefix_ReturnsFalse()
    {
        // Arrange — "api" and "api-gateway" are different Deployments in the same namespace
        LogWorkload api = LogWorkload.TryCreate(LogWorkloadKind.Deployment, "api")!;

        // Act + Assert
        api.Owns("api-7d9f8c6b5d-x2k4p").Should().BeTrue();
        api.Owns("api-gateway-7d9f8c6b5d-x2k4p").Should().BeFalse();
    }

    [Fact]
    public void Owns_SameNameButAnotherKind_ReturnsFalse()
    {
        // Arrange — a Deployment and a StatefulSet may share a name
        LogWorkload deployment = LogWorkload.TryCreate(LogWorkloadKind.Deployment, "redis")!;

        // Act + Assert
        deployment.Owns("redis-0").Should().BeFalse();
    }

    [Fact]
    public void Owns_KindNotGiven_AcceptsEveryKindWithThatName()
    {
        // Arrange — a query that says only `workload == "redis"` has not said which kind it means
        LogWorkload anyKind = LogWorkload.TryCreate(null, "redis")!;

        // Act + Assert
        anyKind.Owns("redis-0").Should().BeTrue();
        anyKind.Owns("redis-7d9f8c6b5d-x2k4p").Should().BeTrue();
        anyKind.Owns("redis-sentinel-0").Should().BeFalse();
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("quote\"")]
    [InlineData("")]
    public void TryCreate_NameThatCannotBeAKubernetesName_ReturnsNull(string name)
    {
        // Act
        LogWorkload? workload = LogWorkload.TryCreate(LogWorkloadKind.Deployment, name);

        // Assert — the name ends up inside a pattern sent to a log store, so it is refused here
        workload.Should().BeNull();
    }

    [Theory]
    [InlineData("api-7d9f8c6b5d-x2k4p")]
    [InlineData("postgres-0")]
    [InlineData("node-exporter-x7k2p")]
    [InlineData("nightly-backup-29871360-q8w7z")]
    [InlineData("debug-shell")]
    [InlineData("svc.with.dots-0")]
    public void PodPattern_PodTheWorkloadOwns_IsMatchedByThePattern(string pod)
    {
        // Arrange — the pattern is what the store is asked; it must never lose a pod the workload owns
        LogWorkload workload = LogWorkload.FromPod(pod)!;

        // Act
        bool matched = Regex.IsMatch(pod, "^(?:" + workload.PodPattern + ")$");

        // Assert
        matched.Should().BeTrue();
    }

    [Fact]
    public void PodPattern_DotInTheName_MatchesOnlyALiteralDot()
    {
        // Arrange
        LogWorkload workload = LogWorkload.TryCreate(LogWorkloadKind.StatefulSet, "svc.db")!;

        // Act + Assert — and no backslash, which a LogQL string literal would read as an escape
        Regex.IsMatch("svc.db-0", "^(?:" + workload.PodPattern + ")$").Should().BeTrue();
        Regex.IsMatch("svcxdb-0", "^(?:" + workload.PodPattern + ")$").Should().BeFalse();
        workload.PodPattern.Should().NotContain("\\");
    }

    [Fact]
    public void Group_PodsOfSeveralWorkloads_ListsEachWorkloadWithItsPods()
    {
        // Arrange
        string[] pods =
        [
            "api-7d9f8c6b5d-x2k4p", "api-7d9f8c6b5d-b7n2q", "api-gateway-5b6c7d8f9-zk2m4",
            "postgres-0", "postgres-1", "", "debug-shell",
        ];

        // Act
        IReadOnlyList<LogWorkloadGroup> groups = LogWorkload.Group(pods);

        // Assert — ordered by kind, then name; the blank pod belongs to nobody
        groups.Select(g => (g.Workload.Kind, g.Workload.Name)).Should().Equal(
            (LogWorkloadKind.Deployment, "api"),
            (LogWorkloadKind.Deployment, "api-gateway"),
            (LogWorkloadKind.StatefulSet, "postgres"),
            (LogWorkloadKind.Pod, "debug-shell"));
        groups[0].Pods.Should().Equal("api-7d9f8c6b5d-b7n2q", "api-7d9f8c6b5d-x2k4p");
        groups[2].Pods.Should().Equal("postgres-0", "postgres-1");
    }

    [Fact]
    public void StreamsOf_StreamsFromSeveralWorkloads_KeepsOnlyTheChosenWorkloads()
    {
        // Arrange — an older in-cluster node ignores a filter it has never heard of and answers
        // with every pod in the namespace
        List<LokiLogStream> streams =
        [
            new() { Labels = new() { ["pod"] = "api-7d9f8c6b5d-x2k4p" } },
            new() { Labels = new() { ["pod"] = "api-gateway-5b6c7d8f9-zk2m4" } },
            new() { Labels = new() },
        ];
        LogWorkload api = LogWorkload.TryCreate(LogWorkloadKind.Deployment, "api")!;

        // Act
        List<LokiLogStream> kept = api.StreamsOf(streams);

        // Assert
        kept.Should().ContainSingle().Which.Labels["pod"].Should().Be("api-7d9f8c6b5d-x2k4p");
    }
}
