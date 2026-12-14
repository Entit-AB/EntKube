using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Upgrading Kubernetes on a kubeadm cluster, one machine at a time: the control planes
/// first, because the machines that run the cluster have to be the newer ones, then the
/// workers. The machines are the pretend ones of <see cref="KubeadmClusterServiceTests"/>;
/// the real ones are in <c>KubernetesUpgradeLiveTests</c>.
/// </summary>
public partial class KubeadmClusterServiceTests
{
    private const string Newer = "1.37.5";

    private Task<KubernetesStep> NextMachine(Guid clusterId, bool withoutMovingWork = false) =>
        Build().UpgradeKubernetesOnNextMachineAsync(tenantId, clusterId, Newer, withoutMovingWork);

    [Fact]
    public async Task TheFirstStep_TakesTheFirstControlPlane_WhichUpgradesTheClusterAsAWhole()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert — kubeadm first, then the work is moved, then the kubelet, then the node is opened.
        step.Outcome.Succeeded.Should().BeTrue(step.Outcome.Message);
        step.Finished.Should().BeFalse("three machines are still to come");
        step.Outcome.Message.Should().Contain($"10.0.0.21 runs Kubernetes {Newer} now").And.Contain("moved to other machines first");
        machines.KubeadmUpgrades.Should().Equal(("10.0.0.21", "cluster"));
        machines.KubeletUpgrades.Should().Equal("10.0.0.21");
        nodesEmptied.Select(n => n.Address).Should().Equal("10.0.0.21");
        nodesReopened.Select(n => n.Address).Should().Equal("10.0.0.21");

        List<string> steps = StepsOn("10.0.0.21").ToList();
        steps.IndexOf("upgrade-kubeadm").Should().BeLessThan(steps.IndexOf("upgrade-kubelet"));

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesVersion.Should().Be("1.37.3", "the cluster is on the new release only when every machine is");
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task StepAfterStep_ControlPlanesComeFirst_ThenWorkers_AndOnlyTheFirstUpgradesTheCluster()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        List<KubernetesStep> steps = [];

        for (int turn = 0; turn < 6; turn++)
        {
            steps.Add(await NextMachine(clusterId));
        }

        // Assert
        steps.Should().OnlyContain(s => s.Outcome.Succeeded);
        steps.Select(s => s.Finished).Should().Equal(false, false, false, false, false, true);
        machines.KubeadmUpgrades.Should().Equal(
            ("10.0.0.21", "cluster"), ("10.0.0.22", "machine"), ("10.0.0.23", "machine"), ("10.0.0.31", "machine"), ("10.0.0.32", "machine"));
        machines.KubeletUpgrades.Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23", "10.0.0.31", "10.0.0.32");
        steps[5].Outcome.Message.Should().Contain($"Every machine runs Kubernetes {Newer}");

        // From now on a machine that is added gets the new release.
        (await Stored(clusterId)).KubernetesVersion.Should().Be(Newer);
    }

    [Fact]
    public async Task AWorker_IsGivenTheScriptThatCannotUpgradeTheCluster()
    {
        // Arrange — only the worker is behind.
        Guid clusterId = await AClusterOfThreeAndAWorker();

        foreach (string address in new[] { "10.0.0.21", "10.0.0.22", "10.0.0.23" })
        {
            machines.On(address).Kubelet = Newer;
        }

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeTrue(step.Outcome.Message);
        machines.Asked.Single(a => a.Step == "upgrade-kubeadm").Script.Should().NotContain("kubeadm upgrade apply");
        machines.Asked.Where(a => a.Step == "upgrade-kubeadm").Select(a => a.Address).Should().Equal("10.0.0.31");
    }

    [Fact]
    public async Task ARunThatWasBrokenOff_GoesOnWithTheFirstMachineThatIsStillBehind()
    {
        // Arrange — the first control plane had its whole turn before EntKube was stopped.
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.21").Kubelet = Newer;
        machines.ClusterRuns = Newer;

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeTrue(step.Outcome.Message);
        machines.KubeadmUpgrades.Should().Equal(("10.0.0.22", "machine"));
        machines.KubeletUpgrades.Should().Equal("10.0.0.22");
    }

    [Fact]
    public async Task WithoutMovingWork_NothingIsAskedOfKubernetes_AndTheMachineIsUpgradedAnyway()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();

        // Act
        KubernetesStep step = await NextMachine(clusterId, withoutMovingWork: true);

        // Assert
        step.Outcome.Succeeded.Should().BeTrue(step.Outcome.Message);
        nodesEmptied.Should().BeEmpty();
        nodesReopened.Should().BeEmpty();
        machines.KubeletUpgrades.Should().Equal("10.0.0.21");
        step.Outcome.Message.Should().NotContain("moved to other machines");
    }

    [Fact]
    public async Task WorkThatCannotBeMoved_LeavesTheKubeletAsItIs_OpensTheNode_AndSaysWhy()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: false, Problem: "pod shop/web-1 could not be evicted: it would violate its disruption budget.");

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.NothingWasTried.Should().BeFalse();
        step.Outcome.Message.Should().Contain("What runs on 10.0.0.21 could not be moved to other machines").And.Contain("disruption budget").And.Contain("its kubelet was not upgraded");
        machines.KubeletUpgrades.Should().BeEmpty();
        nodesReopened.Select(n => n.Address).Should().Equal("10.0.0.21");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task ANodeSomebodyHadClosed_IsLeftClosed()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        nodeEmptiedAnswer = new NodeEmptied(WasAlreadyClosed: true, Problem: null);

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeTrue(step.Outcome.Message);
        nodesReopened.Should().BeEmpty();
        step.Outcome.Message.Should().Contain("was left closed");
    }

    [Fact]
    public async Task WhenKubeadmFails_TheKubeletIsNotTouched_AndTheOperatorReadsWhatKubeadmSaid()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.FailStep("upgrade-kubeadm", "[upgrade/health] FATAL: the control plane is not healthy");

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.NothingWasTried.Should().BeFalse();
        step.Outcome.Message.Should().Contain("Kubernetes on 10.0.0.21 was not upgraded").And.Contain("the control plane is not healthy");
        machines.KubeletUpgrades.Should().BeEmpty();
        nodesEmptied.Should().BeEmpty("nothing is moved for an upgrade that did not begin");
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task AMachineThatDoesNotAnswer_StopsTheStep_BeforeAnyMachineAfterItIsTouched()
    {
        // Arrange — the first control plane is done, the second is away.
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.21").Kubelet = Newer;
        machines.ClusterRuns = Newer;
        machines.Dies("10.0.0.22");

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert — a machine is never skipped: the worker would end up newer than a control plane.
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.Message.Should().Contain("10.0.0.22 does not answer");
        machines.KubeadmUpgrades.Should().BeEmpty();
        machines.KubeletUpgrades.Should().BeEmpty();
    }

    [Fact]
    public async Task AControlPlaneTheOthersCannotSpare_IsNotUpgraded()
    {
        // Arrange — one of three is away already. Upgrading another restarts its etcd and
        // API server, and for that moment one of three would be left.
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.23").EtcdDown = true;

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.Message.Should().Contain("1 of 3");
        machines.KubeadmUpgrades.Should().BeEmpty();
        (await Stored(clusterId)).ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task ANodeThatDoesNotReportInWithTheNewKubelet_IsNotCalledUpgraded_AndItsNodeIsOpenedAgain()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.21").KubeletNeverReportsIn = true;

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.Message.Should().Contain("10.0.0.21").And.Contain($"has not reported in to Kubernetes as ready on {Newer}");
        nodesReopened.Select(n => n.Address).Should().Equal("10.0.0.21");
        machines.Asked.Should().Contain(a => a.Step == "node-runs" && a.Address != "10.0.0.21", "Kubernetes is asked through another control plane when there is one");
    }

    [Fact]
    public async Task WhileSomethingElseIsChangingTheCluster_TheStepWaits_AndTouchesNothing()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        await SomebodyElseIsChanging(clusterId);

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.NothingWasTried.Should().BeTrue("the run looks again later instead of ending");
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task AMachineOnANewerReleaseThanAskedFor_StopsTheStep()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        machines.On("10.0.0.21").Kubelet = "1.38.0";

        // Act
        KubernetesStep step = await NextMachine(clusterId);

        // Assert
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.Message.Should().Contain("10.0.0.21").And.Contain("not taken back");
        machines.KubeadmUpgrades.Should().BeEmpty();
    }

    [Fact]
    public async Task AKubernetesUpgrade_OfAnotherTenantsCluster_IsNotFound()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();

        // Act
        KubernetesStep step = await Build().UpgradeKubernetesOnNextMachineAsync(Guid.NewGuid(), clusterId, Newer, withoutMovingWork: false);

        // Assert
        step.Outcome.Succeeded.Should().BeFalse();
        step.Outcome.Message.Should().Contain("not found");
        machines.Asked.Should().BeEmpty();
    }

    // ──────── The whole cluster, in the background ────────

    private KubernetesUpgrade Upgrading() =>
        new KubernetesUpgrade(testDb.Factory, NoTalos(), Build(), NullLogger<KubernetesUpgrade>.Instance);

    [Fact]
    public async Task AskingForAnUpgrade_WritesItDown_AndTouchesNoMachineYet()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain($"Kubernetes {Newer}").And.Contain("one machine at a time").And.Contain("control planes first");

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeTo.Should().Be(Newer);
        stored.KubernetesUpgradeStartedAt.Should().Be(TheDayItWasBuilt);
        stored.KubernetesUpgradeWithoutMovingWork.Should().BeFalse();
        stored.KubernetesVersion.Should().Be("1.37.3");
        machines.Asked.Should().BeEmpty();
    }

    [Theory]
    [InlineData("1.37.3", "already runs Kubernetes 1.37.3")]
    [InlineData("1.37.1", "not taken back")]
    [InlineData("1.39.0", "one minor release at a time")]
    [InlineData("newest", "like 1.37.3")]
    public async Task AnUpgradeTheRulesDoNotAllow_IsRefused_AndNothingBegins(string to, string why)
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();

        // Act
        BareMetalOutcome outcome = await Upgrading().AskAsync(tenantId, clusterId, to, withoutMovingWork: false, TheDayItWasBuilt);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain(why);
        (await Stored(clusterId)).KubernetesUpgradeStartedAt.Should().BeNull();
        machines.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task AskingTwice_IsRefusedTheSecondTime()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);

        // Act
        BareMetalOutcome again = await Upgrading().AskAsync(tenantId, clusterId, "1.37.6", withoutMovingWork: true, TheDayItWasBuilt.AddMinutes(1));

        // Assert — and the run that is under way keeps what it was asked.
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain("already being upgraded");

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeTo.Should().Be(Newer);
        stored.KubernetesUpgradeWithoutMovingWork.Should().BeFalse();
    }

    [Fact]
    public async Task AnUpgrade_AndARestartOfAllMachines_DoNotRunAtTheSameTime()
    {
        // Arrange
        Guid restarting = await AClusterOfThreeAndAWorker();
        await Rolling().AskAsync(tenantId, restarting, withoutMovingWork: false, TheDayItWasBuilt);

        // Act
        BareMetalOutcome upgrade = await Upgrading().AskAsync(tenantId, restarting, Newer, withoutMovingWork: false, TheDayItWasBuilt);
        await Rolling().StopAsync(tenantId, restarting);
        await Upgrading().AskAsync(tenantId, restarting, Newer, withoutMovingWork: false, TheDayItWasBuilt);
        BareMetalOutcome restart = await Rolling().AskAsync(tenantId, restarting, withoutMovingWork: false, TheDayItWasBuilt);

        // Assert
        upgrade.Succeeded.Should().BeFalse();
        upgrade.Message.Should().Contain("machines are being restarted");
        restart.Succeeded.Should().BeFalse();
        restart.Message.Should().Contain("Kubernetes is being upgraded");
        (await StillWaiting(restarting)).Should().BeEmpty();
    }

    [Fact]
    public async Task PassAfterPass_EveryMachineIsUpgraded_AndThenTheRunSaysSoAndEnds()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);

        // Act — more passes than machines: the extra ones must find nothing to do.
        for (int pass = 0; pass < 9; pass++)
        {
            await Upgrading().RunOnceAsync(TheDayItWasBuilt.AddMinutes(pass));
        }

        // Assert
        machines.KubeletUpgrades.Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23", "10.0.0.31", "10.0.0.32");
        nodesEmptied.Select(n => n.Address).Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23", "10.0.0.31", "10.0.0.32");

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeStartedAt.Should().BeNull();
        stored.KubernetesUpgradeNote.Should().StartWith($"The cluster runs Kubernetes {Newer} now");
        stored.KubernetesVersion.Should().Be(Newer);
    }

    [Fact]
    public async Task OnePass_TakesOneMachine()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: true, TheDayItWasBuilt);

        // Act
        await Upgrading().RunOnceAsync(TheDayItWasBuilt);

        // Assert — and the choice made when asking is the one the machine is upgraded with.
        machines.KubeletUpgrades.Should().Equal("10.0.0.21");
        nodesEmptied.Should().BeEmpty();
        (await Stored(clusterId)).KubernetesUpgradeStartedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task AMachineThatCannotBeUpgraded_EndsTheRun_AndTheNoteSaysWhereAndWhy()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);
        await Upgrading().RunOnceAsync(TheDayItWasBuilt);
        machines.Dies("10.0.0.22");

        // Act
        for (int pass = 0; pass < 4; pass++)
        {
            await Upgrading().RunOnceAsync(TheDayItWasBuilt.AddMinutes(pass));
        }

        // Assert — nothing after the machine that is away was touched.
        machines.KubeletUpgrades.Should().Equal("10.0.0.21");

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeStartedAt.Should().BeNull();
        stored.KubernetesUpgradeNote.Should().StartWith("Stopped: 10.0.0.22 does not answer");
        stored.KubernetesVersion.Should().Be("1.37.3", "not every machine is on the new release");
    }

    [Fact]
    public async Task WhileSomethingElseIsChangingTheCluster_TheRunWaits_AndDoesNotEnd()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);
        await SomebodyElseIsChanging(clusterId);

        // Act
        await Upgrading().RunOnceAsync(TheDayItWasBuilt);

        // Assert
        machines.Asked.Should().BeEmpty();
        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeStartedAt.Should().NotBeNull();
        stored.KubernetesUpgradeNote.Should().BeNull();
    }

    [Fact]
    public async Task Stopping_EndsTheRun_AndLaterPassesTouchNothing()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);
        await Upgrading().RunOnceAsync(TheDayItWasBuilt);

        // Act
        BareMetalOutcome stopped = await Upgrading().StopAsync(tenantId, clusterId);
        await Upgrading().RunOnceAsync(TheDayItWasBuilt.AddMinutes(1));
        BareMetalOutcome stoppedAgain = await Upgrading().StopAsync(tenantId, clusterId);

        // Assert
        stopped.Succeeded.Should().BeTrue(stopped.Message);
        stopped.Message.Should().Contain("The upgrade of Kubernetes was stopped");
        stoppedAgain.Succeeded.Should().BeFalse();
        machines.KubeletUpgrades.Should().Equal("10.0.0.21");

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeStartedAt.Should().BeNull();
        stored.KubernetesUpgradeNote.Should().StartWith("Stopped by an operator");
    }

    [Fact]
    public async Task AskingAgainAfterAStop_GoesOnWithTheMachinesThatAreStillBehind()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);
        await Upgrading().RunOnceAsync(TheDayItWasBuilt);
        await Upgrading().StopAsync(tenantId, clusterId);

        // Act
        BareMetalOutcome again = await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt.AddHours(1));

        for (int pass = 0; pass < 5; pass++)
        {
            await Upgrading().RunOnceAsync(TheDayItWasBuilt.AddHours(1).AddMinutes(pass));
        }

        // Assert
        again.Succeeded.Should().BeTrue(again.Message);
        machines.KubeletUpgrades.Should().Equal("10.0.0.21", "10.0.0.22", "10.0.0.23", "10.0.0.31");
        machines.KubeadmUpgrades.Count(u => u.What == "cluster").Should().Be(1);
        (await Stored(clusterId)).KubernetesVersion.Should().Be(Newer);
    }

    [Fact]
    public async Task AnotherTenant_CanNeitherAskForNorStopAnUpgradeOfThisCluster()
    {
        // Arrange
        Guid clusterId = await AClusterOfThreeAndAWorker();
        await Upgrading().AskAsync(tenantId, clusterId, Newer, withoutMovingWork: false, TheDayItWasBuilt);
        Guid stranger = Guid.NewGuid();

        // Act
        BareMetalOutcome asked = await Upgrading().AskAsync(stranger, clusterId, "1.37.6", withoutMovingWork: false, TheDayItWasBuilt);
        BareMetalOutcome stopped = await Upgrading().StopAsync(stranger, clusterId);

        // Assert
        asked.Succeeded.Should().BeFalse();
        stopped.Succeeded.Should().BeFalse();
        (await Stored(clusterId)).KubernetesUpgradeStartedAt.Should().NotBeNull();
    }
}
