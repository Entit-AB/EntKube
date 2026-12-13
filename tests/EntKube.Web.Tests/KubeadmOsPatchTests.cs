using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The rules about operating-system patches on the Linux machines of a kubeadm cluster:
/// how a machine is asked, how its answer is read, and when a person should be told.
/// EntKube only looks. It installs nothing and restarts nothing by itself.
/// </summary>
public class OsPatchWatchTests
{
    private static readonly DateTime Now = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TheQuestion_IsARehearsal_AndChangesNothingOnTheMachine()
    {
        // Act
        string script = KubeadmScripts.OsPatches();

        // Assert — apt is asked what it would do, with -s. Nothing is fetched or installed,
        // and nobody else's work with the packages is held up by a lock.
        script.Should().StartWith("# entkube: os-patches\n");
        script.Should().Contain("apt-get -s ").And.Contain("dist-upgrade").And.Contain("Debug::NoLocking=true");
        script.Should().Contain("/var/run/reboot-required");
        script.Should().NotContain("apt-get update").And.NotContain(" install ").And.NotContain("$APT").And.NotContain("reboot\n");
    }

    [Fact]
    public void ReadOsPatches_TakesWhatTheMachineSaid()
    {
        // Act
        OsPatchReport? report = KubeadmScripts.ReadOsPatches("waiting=12\nsecurity=3\nrestart=yes\nlists-from=1797051600\n");

        // Assert
        report.Should().Be(new OsPatchReport(12, 3, RestartNeeded: true, new DateTime(2026, 12, 12, 5, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData("waiting=0\nsecurity=0\nrestart=no\nlists-from=unknown\n")]
    [InlineData("waiting=0\nsecurity=0\nrestart=no\n")]
    [InlineData("waiting=0\nsecurity=0\nrestart=no\nlists-from=\n")]
    public void ReadOsPatches_OfAMachineThatCannotSayHowOldItsListsAre_HasNoDayForThem(string answer)
    {
        // Act
        OsPatchReport? report = KubeadmScripts.ReadOsPatches(answer);

        // Assert
        report.Should().Be(new OsPatchReport(0, 0, RestartNeeded: false, ListsFrom: null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("waiting=12\n")]
    [InlineData("waiting=12\nsecurity=3\n")]
    [InlineData("security=3\nrestart=yes\n")]
    [InlineData("waiting=many\nsecurity=3\nrestart=yes\n")]
    [InlineData("waiting=12\nsecurity=some\nrestart=yes\n")]
    [InlineData("waiting=12\nsecurity=3\nrestart=maybe\n")]
    [InlineData("waiting=-1\nsecurity=0\nrestart=no\n")]
    public void ReadOsPatches_OfAnAnswerThatWasCutShort_IsNoAnswer(string answer)
    {
        // A machine that did not say everything has not said "nothing waits".

        // Act
        OsPatchReport? report = KubeadmScripts.ReadOsPatches(answer);

        // Assert
        report.Should().BeNull();
    }

    [Theory]
    [InlineData(0, 0, false, false)]
    [InlineData(5, 0, false, false)]
    [InlineData(5, 1, false, true)]
    [InlineData(0, 0, true, true)]
    public void AMachine_NeedsAPerson_WhenSecurityPatchesWait_OrItWaitsForARestart(int waiting, int security, bool restart, bool needs)
    {
        // Ordinary updates that wait are shown on the panel and nobody is told: that is
        // the usual state of a machine between two maintenance windows.

        // Arrange
        BareMetalMachine machine = Seen(waiting, security, restart);

        // Act + Assert
        OsPatchWatch.NeedsAPerson(machine).Should().Be(needs);
    }

    [Fact]
    public void AMachineNobodyHasLookedAt_AndOneThatIsNotAMember_NeedNobody()
    {
        // Arrange
        BareMetalMachine neverSeen = new BareMetalMachine { Address = "10.0.0.21", State = BareMetalMachineState.Member };
        BareMetalMachine leaving = Seen(3, 3, true);
        leaving.State = BareMetalMachineState.Failed;

        // Act + Assert
        OsPatchWatch.NeedsAPerson(neverSeen).Should().BeFalse();
        OsPatchWatch.NeedsAPerson(leaving).Should().BeFalse();
    }

    [Fact]
    public void OnlyKubeadmClusters_HaveMachinesToTellAbout()
    {
        // Talos has no packages: a Talos machine is patched by upgrading Talos.

        // Arrange
        BareMetalCluster talos = ClusterOf(BareMetalBase.Talos, Seen(3, 3, true));
        BareMetalCluster kubeadm = ClusterOf(BareMetalBase.Kubeadm, Seen(0, 0, false, "10.0.0.21"), Seen(3, 3, false, "10.0.0.23"), Seen(0, 0, true, "10.0.0.22"));

        // Act + Assert
        OsPatchWatch.MachinesThatNeedAPerson(talos).Should().BeEmpty();
        OsPatchWatch.MachinesThatNeedAPerson(kubeadm).Select(m => m.Address).Should().Equal("10.0.0.22", "10.0.0.23");
    }

    [Theory]
    [InlineData(0, 0, false, "up to date")]
    [InlineData(1, 0, false, "1 update waits")]
    [InlineData(12, 0, false, "12 updates wait")]
    [InlineData(12, 1, false, "12 updates wait, 1 of them a security patch")]
    [InlineData(12, 3, false, "12 updates wait, 3 of them security patches")]
    [InlineData(0, 0, true, "up to date, waits for a restart")]
    [InlineData(2, 2, true, "2 updates wait, 2 of them security patches, waits for a restart")]
    public void TheReport_InWords(int waiting, int security, bool restart, string words)
    {
        OsPatchWatch.InWords(Seen(waiting, security, restart)).Should().Be(words);
    }

    [Fact]
    public void AMachineNobodyHasLookedAt_HasNoWords()
    {
        OsPatchWatch.InWords(new BareMetalMachine { Address = "10.0.0.21" }).Should().BeNull();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, false)]
    [InlineData(6, false)]
    [InlineData(8, true)]
    public void ListsOlderThanAWeek_AreSaidToBeOld(int? daysOld, bool old)
    {
        // "Nothing waits" from a machine that has not asked for new packages in a month
        // means little, so the panel says how old its knowledge is.

        // Arrange
        BareMetalMachine machine = Seen(0, 0, false);
        machine.OsPackageListsFrom = daysOld is null ? null : Now.AddDays(-daysOld.Value);

        // Act + Assert
        OsPatchWatch.ListsAreOld(machine, Now).Should().Be(old);
    }

    [Fact]
    public void WhatThePanelAddsUnderAReport_IsHowFarItCanBeTrusted()
    {
        // Arrange
        BareMetalMachine fresh = Seen(0, 0, false);

        BareMetalMachine oldLists = Seen(0, 0, false);
        oldLists.OsPackageListsFrom = Now.AddDays(-9);

        BareMetalMachine noLists = Seen(0, 0, false);
        noLists.OsPackageListsFrom = null;

        BareMetalMachine silent = Seen(0, 0, false);
        silent.OsPatchesCheckedAt = Now.AddDays(-3);
        silent.OsPackageListsFrom = Now.AddDays(-3).AddHours(-4);

        // Act + Assert
        OsPatchWatch.Caveat(fresh, Now).Should().BeNull();
        OsPatchWatch.Caveat(oldLists, Now).Should().Be("the machine last asked for new package lists 9 days ago");
        OsPatchWatch.Caveat(noLists, Now).Should().Be("the machine could not say when it last asked for new package lists");
        OsPatchWatch.Caveat(silent, Now).Should().Be("no answer since 2026-12-09", "a machine that has stopped answering is the first thing to say");
        OsPatchWatch.Caveat(new BareMetalMachine { Address = "10.0.0.21" }, Now).Should().BeNull();
    }

    [Fact]
    public void ALook_IsDueOnceADay_AndEveryTimeForAMachineSomebodyWasToldAbout()
    {
        // The person patches and restarts the machine; the advisor should stop saying so
        // within the hour, not the next day.

        // Arrange
        BareMetalMachine fine = Seen(4, 0, false);
        BareMetalMachine told = Seen(4, 1, false);
        BareMetalMachine never = new BareMetalMachine { Address = "10.0.0.24", State = BareMetalMachineState.Member };

        // Act + Assert
        OsPatchWatch.LookIsDue(fine, Now.AddHours(23)).Should().BeFalse();
        OsPatchWatch.LookIsDue(fine, Now.AddHours(24)).Should().BeTrue();
        OsPatchWatch.LookIsDue(told, Now.AddHours(1)).Should().BeTrue();
        OsPatchWatch.LookIsDue(never, Now).Should().BeTrue();
    }

    private static BareMetalMachine Seen(int waiting, int security, bool restart, string address = "10.0.0.21") =>
        new BareMetalMachine
        {
            Address = address,
            State = BareMetalMachineState.Member,
            OsPatchesWaiting = waiting,
            OsSecurityPatchesWaiting = security,
            OsRestartNeeded = restart,
            OsPackageListsFrom = Now.AddHours(-4),
            OsPatchesCheckedAt = Now,
        };

    private static BareMetalCluster ClusterOf(BareMetalBase kind, params BareMetalMachine[] machines) =>
        new BareMetalCluster { Endpoint = "https://10.0.0.10:6443", KubernetesVersion = "1.37.3", Base = kind, Machines = [.. machines] };
}

/// <summary>
/// Looking at the machines of a kubeadm cluster, with the pretend machines of
/// <see cref="KubeadmClusterServiceTests"/>.
/// </summary>
public partial class KubeadmClusterServiceTests
{
    private static readonly DateTime Monday = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    private KubeadmOsPatchWatch PatchWatch() =>
        new KubeadmOsPatchWatch(testDb.Factory, Build(), NullLogger<KubeadmOsPatchWatch>.Instance);

    /// <summary>Another cluster of the same tenant, on one machine of its own.</summary>
    private async Task<Guid> ASecondKubeadmCluster()
    {
        machines.Fresh("10.0.0.51");
        BareMetalOutcome created = await Build().CreateAsync(
            tenantId, Request(controlPlanes: 1, address: "10.0.0.51", endpoint: "https://10.0.0.50:6443") with { Name = "rack-two" });
        created.Succeeded.Should().BeTrue(created.Message);
        machines.Asked.Clear();
        return created.ClusterId!.Value;
    }

    /// <summary>Take a cluster's SSH key out of the vault: EntKube can then reach none of its machines.</summary>
    private async Task LoseTheSshKeyOf(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        db.RemoveRange(db.Set<VaultSecret>().Where(s => s.OwnerClusterId == clusterId && s.Name == KubeadmClusterService.SshKeyName));
        await db.SaveChangesAsync();
    }

    private int LooksAt(string address) => machines.Asked.Count(a => a.Address == address && a.Step == "os-patches");

    [Fact]
    public async Task ALook_WritesDownWhatEachMachineSaid()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.22").SecurityPatchesWaiting = 2;
        machines.On("10.0.0.22").PatchesWaiting = 9;
        machines.On("10.0.0.31").WaitsForARestart = true;
        machines.On("10.0.0.31").ListsFrom = Monday.AddDays(-3);

        // Act
        int answered = await Build().LookAtOsPatchesAsync(tenantId, clusterId, Monday, onlyWhatIsDue: false);

        // Assert
        answered.Should().Be(4);

        BareMetalCluster stored = await Stored(clusterId);
        stored.Machines.Should().OnlyContain(m => m.OsPatchesCheckedAt == Monday);

        BareMetalMachine second = stored.Machines.Single(m => m.Address == "10.0.0.22");
        second.OsPatchesWaiting.Should().Be(9);
        second.OsSecurityPatchesWaiting.Should().Be(2);
        second.OsRestartNeeded.Should().BeFalse();

        BareMetalMachine worker = stored.Machines.Single(m => m.Address == "10.0.0.31");
        worker.OsPatchesWaiting.Should().Be(0);
        worker.OsRestartNeeded.Should().BeTrue();
        worker.OsPackageListsFrom.Should().Be(Monday.AddDays(-3));

        OsPatchWatch.MachinesThatNeedAPerson(stored).Select(m => m.Address).Should().Equal("10.0.0.22", "10.0.0.31");
    }

    [Fact]
    public async Task ALook_OnlyAsks_AndGivesNoOtherOrder()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();

        // Act
        await Build().LookAtOsPatchesAsync(tenantId, clusterId, Monday, onlyWhatIsDue: false);

        // Assert
        machines.Asked.Select(a => a.Step).Distinct().Should().Equal("os-patches");
        machines.Restarts.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty();
    }

    [Fact]
    public async Task AMachineThatDoesNotAnswer_KeepsWhatWasKnownAboutIt_AndWhen()
    {
        // Arrange — seen on Monday with a patch waiting, and silent on Tuesday.
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.31").SecurityPatchesWaiting = 1;
        machines.On("10.0.0.31").PatchesWaiting = 1;
        await Build().LookAtOsPatchesAsync(tenantId, clusterId, Monday, onlyWhatIsDue: false);
        machines.Dies("10.0.0.31");

        // Act
        int answered = await Build().LookAtOsPatchesAsync(tenantId, clusterId, Monday.AddDays(1), onlyWhatIsDue: false);

        // Assert
        answered.Should().Be(3);

        BareMetalMachine worker = (await Stored(clusterId)).Machines.Single(m => m.Address == "10.0.0.31");
        worker.OsSecurityPatchesWaiting.Should().Be(1, "what a machine said last is still the best EntKube knows");
        worker.OsPatchesCheckedAt.Should().Be(Monday, "and the day shows how old that is");
    }

    [Fact]
    public async Task AMachineWhoseAnswerCannotBeRead_IsNotWrittenDownAsUpToDate()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.On("10.0.0.21").PatchAnswer = "waiting=3\n";

        // Act
        int answered = await Build().LookAtOsPatchesAsync(tenantId, clusterId, Monday, onlyWhatIsDue: false);

        // Assert
        answered.Should().Be(0);
        (await Stored(clusterId)).Machines.Single().OsPatchesCheckedAt.Should().BeNull();
    }

    [Fact]
    public async Task AMachineThatIsNotAMember_IsNotAsked()
    {
        // Arrange — a machine that failed to join has no place in the report.
        Guid clusterId = await AClusterOfThreeAndAWorker();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalMachine worker = db.BareMetalMachines.Single(m => m.Address == "10.0.0.31");
            worker.State = BareMetalMachineState.Failed;
            await db.SaveChangesAsync();
        }

        // Act
        int answered = await Build().LookAtOsPatchesAsync(tenantId, clusterId, Monday, onlyWhatIsDue: false);

        // Assert
        answered.Should().Be(3);
        LooksAt("10.0.0.31").Should().Be(0);
    }

    [Fact]
    public async Task AnotherTenant_CannotHaveThisClustersMachinesAsked()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        int answered = await Build().LookAtOsPatchesAsync(Guid.NewGuid(), clusterId, Monday, onlyWhatIsDue: false);

        // Assert
        answered.Should().Be(0);
        machines.Asked.Should().BeEmpty();
        (await Stored(clusterId)).Machines.Single().OsPatchesCheckedAt.Should().BeNull();
    }

    [Fact]
    public async Task TheWatch_LooksAtEachMachineOnceADay_AndEveryHourAtOneSomebodyWasToldAbout()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.23").WaitsForARestart = true;

        // Act — three runs an hour apart, and one the next day.
        await PatchWatch().RunOnceAsync(Monday);
        await PatchWatch().RunOnceAsync(Monday.AddHours(1));
        await PatchWatch().RunOnceAsync(Monday.AddHours(2));

        // Assert
        LooksAt("10.0.0.21").Should().Be(1);
        LooksAt("10.0.0.31").Should().Be(1);
        LooksAt("10.0.0.23").Should().Be(3);

        await PatchWatch().RunOnceAsync(Monday.AddDays(1));
        LooksAt("10.0.0.21").Should().Be(2);
    }

    [Fact]
    public async Task OnceTheMachineWasRestarted_TheNextLookSaysSo_AndNobodyIsToldAnyMore()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.31").WaitsForARestart = true;
        await PatchWatch().RunOnceAsync(Monday);
        OsPatchWatch.MachinesThatNeedAPerson(await Stored(clusterId)).Should().ContainSingle();

        // Act — the operator restarts it with the button, and the watch comes by an hour later.
        BareMetalOutcome restarted = await Build().RestartMachineAsync(tenantId, clusterId, await MachineAt(clusterId, "10.0.0.31"));
        restarted.Succeeded.Should().BeTrue(restarted.Message);
        await PatchWatch().RunOnceAsync(Monday.AddHours(1));

        // Assert
        OsPatchWatch.MachinesThatNeedAPerson(await Stored(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheWatch_GoesOnToTheNextCluster_WhenOneCannotBeReached()
    {
        // Arrange — the first cluster's key is gone from the vault; the second is fine.
        Guid broken = await ACluster();
        Guid other = await ASecondKubeadmCluster();
        await LoseTheSshKeyOf(broken);

        // Act
        await PatchWatch().RunOnceAsync(Monday);

        // Assert
        (await Stored(other)).Machines.Single().OsPatchesCheckedAt.Should().Be(Monday);
        (await Stored(broken)).Machines.Single().OsPatchesCheckedAt.Should().BeNull();
    }

    [Fact]
    public async Task TheDoor_SaysHowManyMachinesAnswered_AndWhichDidNot()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.Dies("10.0.0.23");

        // Act
        BareMetalOutcome outcome = await Build().LookAtOsPatchesNowAsync(tenantId, clusterId, Monday);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain("3 of 4 machines answered").And.Contain("10.0.0.23");
    }

    [Fact]
    public async Task TheDoor_ForAnotherTenant_FindsNoCluster()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome outcome = await Build().LookAtOsPatchesNowAsync(Guid.NewGuid(), clusterId, Monday);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        machines.Asked.Should().BeEmpty();
    }
}
