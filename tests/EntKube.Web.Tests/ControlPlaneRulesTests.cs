using EntKube.Web.Services.BareMetal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The rules EntKube applies before it lets anyone change which machines hold a cluster's etcd.
/// Each test is one situation an operator can be in, and what EntKube says about it.
/// </summary>
public class ControlPlaneRulesTests
{
    private static EtcdMember Healthy(string name) =>
        new EtcdMember(Id: $"id-{name}", Hostname: name, Address: $"10.0.0.{name[^1]}", IsLearner: false, IsHealthy: true);

    private static EtcdMember Dead(string name) => Healthy(name) with { IsHealthy = false };

    private static EtcdMember Learner(string name) => Healthy(name) with { IsLearner = true };

    // ──────── Adding a control plane ────────

    [Fact]
    public void MayAdd_AHealthyClusterBelowItsIntendedSize_IsAllowed()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayAdd(members, intendedSize: 3, anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeTrue();
    }

    [Fact]
    public void MayAdd_WhileAnotherChangeIsRunning_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayAdd(members, intendedSize: 3, anotherChangeIsRunning: true);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("one at a time");
    }

    [Fact]
    public void MayAdd_WithADeadMemberStillListed_IsRefusedAndNamesTheMemberToRemoveFirst()
    {
        // Arrange — the order etcd itself insists on: the dead member goes before a new one comes.
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayAdd(members, intendedSize: 3, anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("cp3").And.Contain("Remove it first");
    }

    [Fact]
    public void MayAdd_WhileAnEarlierJoinerIsStillCatchingUp_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1"), Learner("cp2")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayAdd(members, intendedSize: 3, anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("cp2").And.Contain("still joining");
    }

    [Fact]
    public void MayAdd_WhenTheClusterAlreadyHasItsIntendedSize_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Healthy("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayAdd(members, intendedSize: 3, anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("already has 3");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(7, false)]
    [InlineData(0, false)]
    public void IsSupportedSize_AcceptsOneThreeAndFiveOnly(int size, bool supported)
    {
        ControlPlaneRules.IsSupportedSize(size).Should().Be(supported);
    }

    // ──────── Removing a control plane ────────

    [Fact]
    public void MayRemove_ADeadMemberWhileAMajorityIsAlive_IsAllowed()
    {
        // Arrange — this is how a cluster gets its health back.
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(members, "id-cp3", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeTrue();
    }

    [Fact]
    public void MayRemove_AHealthyMemberWhileAnotherIsDead_IsRefusedWithTheArithmetic()
    {
        // Arrange — three members, one dead. Taking a healthy one away leaves one alive of two.
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(members, "id-cp2", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("1 of 2").And.Contain("cp3");
    }

    [Fact]
    public void MayRemove_WhenAMajorityIsAlreadyGone_IsRefusedAndPointsAtTheSnapshot()
    {
        // Arrange — etcd cannot agree on anything any more, including a removal.
        List<EtcdMember> members = [Healthy("cp1"), Dead("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(members, "id-cp2", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("1 of 3").And.Contain("snapshot");
    }

    [Fact]
    public void MayRemove_TheLastMember_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(members, "id-cp1", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("last control plane");
    }

    [Fact]
    public void MayRemove_AHealthyMemberOfAHealthyThree_IsAllowedButSaysWhatItCosts()
    {
        // Arrange — allowed, because it is how a machine is replaced, but two members
        // tolerate no loss at all and the operator should hear that before confirming.
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Healthy("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(members, "id-cp3", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeTrue();
        decision.Caution.Should().Contain("2 control planes").And.Contain("cannot lose");
    }

    [Fact]
    public void MayRemove_AMemberThatIsNotListed_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Healthy("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(members, "id-nobody", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("not a member");
    }

    [Fact]
    public void MayRemove_WhileAnotherChangeIsRunning_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRemove(members, "id-cp3", anotherChangeIsRunning: true);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("one at a time");
    }

    // ──────── Restarting a control plane ────────

    [Fact]
    public void MayRestart_AHealthyMemberOfAHealthyThree_IsAllowedWithNothingToWarnAbout()
    {
        // Arrange — two stay up while the third restarts, and two of three can agree.
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Healthy("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp2", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeTrue();
        decision.Caution.Should().BeNull();
    }

    [Fact]
    public void MayRestart_AHealthyMemberWhileAnotherIsDead_IsRefusedWithTheArithmetic()
    {
        // Arrange — three members, one dead. With a second one restarting, one of three is left.
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp2", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("1 of 3").And.Contain("cp3");
    }

    [Fact]
    public void MayRestart_WhileAnotherMemberIsStillJoining_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Learner("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp1", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("cp3").And.Contain("still joining");
    }

    [Fact]
    public void MayRestart_TheMemberThatIsNotAnswering_IsAllowed()
    {
        // Arrange — a restart may be what brings it back, and it takes nothing away that is still there.
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp3", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeTrue();
    }

    [Fact]
    public void MayRestart_OneOfTwoMembersThatAreNotAnswering_IsAllowed()
    {
        // Arrange — etcd has already stopped agreeing. Restarting a machine that is down takes
        // nothing more away, and it is how an operator tries to get the cluster back.
        List<EtcdMember> members = [Healthy("cp1"), Dead("cp2"), Dead("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp3", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeTrue(decision.Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void MayRestart_InAControlPlaneTooSmallToSpareOne_IsAllowedButSaysTheApiWillBeAway(int size)
    {
        // Arrange
        List<EtcdMember> members = Enumerable.Range(1, size).Select(i => Healthy($"cp{i}")).ToList();

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp1", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeTrue();
        decision.Caution.Should().Contain("API").And.Contain("until it is back");
    }

    [Fact]
    public void MayRestart_WhileAnotherChangeIsRunning_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1"), Healthy("cp2"), Healthy("cp3")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp1", anotherChangeIsRunning: true);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("one at a time");
    }

    [Fact]
    public void MayRestart_AMachineWithoutASeat_IsRefused()
    {
        // Arrange
        List<EtcdMember> members = [Healthy("cp1")];

        // Act
        ControlPlaneDecision decision = ControlPlaneRules.MayRestart(members, "id-cp9", anotherChangeIsRunning: false);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("not a member");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 3)]
    [InlineData(5, 3)]
    public void Majority_IsMoreThanHalf(int members, int majority)
    {
        ControlPlaneRules.Majority(members).Should().Be(majority);
    }
}
