using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// How often a cluster's etcd is snapshotted, and how long the snapshots are kept, are the
/// operator's to choose for each cluster. A cluster nobody has chosen for keeps what it
/// always had: one an hour, kept for a week.
/// </summary>
public partial class TalosClusterServiceTests
{
    private BareMetalClusters TheDoor() => new BareMetalClusters(Build(), NoKubeadm(), Essentials(), Rolling());

    /// <summary>Another cluster of the same tenant, on a machine of its own, with somewhere to keep snapshots.</summary>
    private async Task<Guid> ASecondCluster()
    {
        machines.Waiting("10.0.0.51");
        BareMetalOutcome created = await Build().CreateAsync(tenantId, Request(address: "10.0.0.51") with { Name = "rack-two", Endpoint = "https://10.0.0.50:6443" });
        created.Succeeded.Should().BeTrue(created.Message);
        (await Build().SetSnapshotDestinationAsync(tenantId, created.ClusterId!.Value, storageLinkId)).Succeeded.Should().BeTrue();
        return created.ClusterId!.Value;
    }

    [Fact]
    public async Task AClusterNobodyHasChosenFor_IsSnapshottedEveryHour_AndKeepsAWeek()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalCluster stored = await Stored(clusterId);

        // Assert
        SnapshotPlan.Every(stored).Should().Be(TimeSpan.FromHours(1));
        SnapshotPlan.KeepFor(stored).Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public async Task SettingTheSchedule_WritesItDown_AndSaysWhatWillHappen()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome outcome = await TheDoor().SetSnapshotScheduleAsync(tenantId, clusterId, everyHours: 6, keepDays: 30);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("every 6 hours").And.Contain("kept for 30 days").And.Contain("three newest");

        BareMetalCluster stored = await Stored(clusterId);
        stored.SnapshotEveryHours.Should().Be(6);
        stored.SnapshotKeepDays.Should().Be(30);
        SnapshotPlan.Every(stored).Should().Be(TimeSpan.FromHours(6));
        SnapshotPlan.KeepFor(stored).Should().Be(TimeSpan.FromDays(30));
    }

    [Theory]
    [InlineData(0, 7, "between 1 and 168 hours")]
    [InlineData(-1, 7, "between 1 and 168 hours")]
    [InlineData(169, 30, "between 1 and 168 hours")]
    [InlineData(1, 0, "between 1 and 365 days")]
    [InlineData(1, 366, "between 1 and 365 days")]
    [InlineData(48, 1, "longer than the time between two snapshots")]
    public async Task AScheduleThatMakesNoSense_IsRefused_AndNothingChanges(int everyHours, int keepDays, string why)
    {
        // Arrange
        Guid clusterId = await ACluster();
        await TheDoor().SetSnapshotScheduleAsync(tenantId, clusterId, everyHours: 2, keepDays: 14);

        // Act
        BareMetalOutcome outcome = await TheDoor().SetSnapshotScheduleAsync(tenantId, clusterId, everyHours, keepDays);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain(why);

        BareMetalCluster stored = await Stored(clusterId);
        stored.SnapshotEveryHours.Should().Be(2);
        stored.SnapshotKeepDays.Should().Be(14);
    }

    [Fact]
    public async Task AnotherTenant_CannotSetThisClustersSchedule()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome outcome = await TheDoor().SetSnapshotScheduleAsync(Guid.NewGuid(), clusterId, everyHours: 24, keepDays: 1);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not found");
        (await Stored(clusterId)).SnapshotEveryHours.Should().BeNull();
    }

    [Theory]
    [InlineData(5 * 60 + 50, 0)]
    [InlineData(6 * 60 + 1, 1)]
    public async Task TheSchedule_TakesAnotherOnlyOnceTheNewestIsAsOldAsThisClusterChose(int minutesAgo, int expectedNew)
    {
        // Arrange — every six hours, not every hour.
        Guid clusterId = await ACluster();
        await TheDoor().SetSnapshotScheduleAsync(tenantId, clusterId, everyHours: 6, keepDays: 7);
        await ASnapshotFrom(clusterId, TimeSpan.FromMinutes(minutesAgo));

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert
        (await Build().ListSnapshotsAsync(tenantId, clusterId)).Should().HaveCount(1 + expectedNew);
    }

    [Fact]
    public async Task TheSchedule_KeepsSnapshotsForAsLongAsThisClusterChose()
    {
        // Arrange — kept for thirty days: what a week would have removed stays.
        Guid clusterId = await ACluster();
        await TheDoor().SetSnapshotScheduleAsync(tenantId, clusterId, everyHours: 1, keepDays: 30);

        foreach (double daysAgo in new[] { 40, 35, 20, 10, 1, 0.01 })
        {
            await ASnapshotFrom(clusterId, TimeSpan.FromDays(daysAgo));
        }

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert — only the two that are older than thirty days are gone.
        IReadOnlyList<EtcdSnapshot> kept = await Build().ListSnapshotsAsync(tenantId, clusterId);
        kept.Should().HaveCount(4);
        kept.Min(s => s.TakenAt).Should().BeCloseTo(DateTime.UtcNow.AddDays(-20), TimeSpan.FromMinutes(1));
        store.Objects.Select(o => o.Key).Should().BeEquivalentTo(kept.Select(s => s.ObjectKey));
    }

    [Fact]
    public async Task AShorterTime_RemovesWhatIsNowTooOld_ButNeverTheThreeNewest()
    {
        // Arrange — kept for one day from now on. Four snapshots are older than that.
        Guid clusterId = await ACluster();

        foreach (double daysAgo in new[] { 6, 5, 4, 3, 0.01 })
        {
            await ASnapshotFrom(clusterId, TimeSpan.FromDays(daysAgo));
        }

        BareMetalOutcome outcome = await TheDoor().SetSnapshotScheduleAsync(tenantId, clusterId, everyHours: 1, keepDays: 1);

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert — the operator was told, and two of the four stay as two of the three newest.
        outcome.Message.Should().Contain("Snapshots older than that are removed");
        IReadOnlyList<EtcdSnapshot> kept = await Build().ListSnapshotsAsync(tenantId, clusterId);
        kept.Should().HaveCount(3);
        kept.Min(s => s.TakenAt).Should().BeCloseTo(DateTime.UtcNow.AddDays(-4), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task ALongerTime_DoesNotSpeakOfRemovingAnything()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome outcome = await TheDoor().SetSnapshotScheduleAsync(tenantId, clusterId, everyHours: 1, keepDays: 60);

        // Assert
        outcome.Message.Should().NotContain("are removed");
    }

    [Fact]
    public async Task OneClustersSchedule_IsNotAnothers()
    {
        // Arrange — two clusters of one tenant, each with a snapshot two hours old.
        Guid hourly = await ACluster();
        Guid daily = await ASecondCluster();
        await TheDoor().SetSnapshotScheduleAsync(tenantId, daily, everyHours: 24, keepDays: 7);
        await ASnapshotFrom(hourly, TimeSpan.FromHours(2));
        await ASnapshotFrom(daily, TimeSpan.FromHours(2));

        // Act
        await Schedule().RunOnceAsync(DateTime.UtcNow);

        // Assert
        (await Build().ListSnapshotsAsync(tenantId, hourly)).Should().HaveCount(2);
        (await Build().ListSnapshotsAsync(tenantId, daily)).Should().HaveCount(1);
    }

    [Theory]
    [InlineData(null, 48)]
    [InlineData(1, 48)]
    [InlineData(24, 48)]
    [InlineData(25, 50)]
    [InlineData(72, 144)]
    [InlineData(168, 336)]
    public void TheAdvisor_CallsASnapshotOld_AfterTwoMissedTurns_AndNeverBeforeTwoDays(int? everyHours, int hours)
    {
        // Arrange — a cluster that is snapshotted once a week has a six-day-old snapshot
        // on most days. That is the plan working, and nothing to warn anybody about.
        BareMetalCluster cluster = new BareMetalCluster { Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.37.3", SnapshotEveryHours = everyHours };

        // Act
        TimeSpan staleAfter = SnapshotPlan.StaleAfter(cluster);

        // Assert
        staleAfter.Should().Be(TimeSpan.FromHours(hours));
    }

    [Theory]
    [InlineData(1, "every hour")]
    [InlineData(12, "every 12 hours")]
    public void TheWordsForTheInterval_AreSingularForOne(int hours, string words)
    {
        SnapshotPlan.InWords(hours, 7).Should().Contain(words);
    }
}
