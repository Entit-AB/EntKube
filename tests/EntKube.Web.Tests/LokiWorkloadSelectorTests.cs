using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// A cluster that ships its logs to Loki has to be narrowed to one workload too. Loki knows a line's
/// pod and nothing of what owns it, so the workload is asked for as the shape of its pods' names.
/// </summary>
public class LokiWorkloadSelectorTests
{
    [Fact]
    public void BuildLogQL_WorkloadChosen_AsksForPodsNamedTheWayThatWorkloadNamesThem()
    {
        // Arrange
        LogWorkload postgres = LogWorkload.TryCreate(LogWorkloadKind.StatefulSet, "postgres")!;

        // Act
        string selector = LokiService.BuildLogQL(["prod"], pod: null, container: null, text: null, postgres);

        // Assert — Loki anchors a label pattern at both ends, so this cannot match "postgres-exporter-0"
        selector.Should().Be("{namespace=\"prod\", pod=~\"postgres-[0-9]+\"}");
    }

    [Fact]
    public void BuildLogQL_NoWorkload_LeavesTheSelectorAsItWas()
    {
        // Act
        string selector = LokiService.BuildLogQL(["prod"], pod: "api", container: null, text: null, workload: null);

        // Assert
        selector.Should().Be("{namespace=\"prod\", pod=~\"api.*\"}");
    }
}
