using EntKube.Web.Services.BareMetal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// Which Kubernetes release may follow which on a cluster EntKube built. Kubernetes is
/// upgraded forward, and one minor release at a time.
/// </summary>
public sealed class KubernetesUpgradeRulesTests
{
    [Theory]
    [InlineData("1.37.1", "1.37.3")]
    [InlineData("1.36.9", "1.37.0")]
    [InlineData("1.37.3", "1.38.0")]
    public void ALaterPatch_OrTheNextMinor_MayFollow(string runs, string to)
    {
        // Act
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade(runs, to);

        // Assert
        decision.Allowed.Should().BeTrue(decision.Reason);
        decision.NothingToDo.Should().BeFalse();
    }

    [Fact]
    public void TheReleaseTheClusterAlreadyRuns_IsNothingToDo()
    {
        // Act
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade("1.37.3", "1.37.3");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.NothingToDo.Should().BeTrue();
        decision.Reason.Should().Contain("already runs Kubernetes 1.37.3");
    }

    [Theory]
    [InlineData("1.37.3", "1.37.1")]
    [InlineData("1.37.3", "1.36.9")]
    public void AnOlderRelease_IsRefused_BecauseKubernetesIsNotTakenBack(string runs, string to)
    {
        // Act
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade(runs, to);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.NothingToDo.Should().BeFalse();
        decision.Reason.Should().Contain($"older than {runs}").And.Contain("not taken back");
    }

    [Fact]
    public void TwoMinorReleasesAhead_IsRefused_AndTheAnswerNamesTheStepToTakeFirst()
    {
        // Act
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade("1.35.4", "1.37.3");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("one minor release at a time").And.Contain("1.36");
    }

    [Fact]
    public void AnotherMajorRelease_IsRefused()
    {
        // Act
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade("1.37.3", "2.0.0");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("one minor release at a time");
    }

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v1.37.3")]
    [InlineData("1.37")]
    [InlineData("1.37.3; rm -rf /")]
    public void SomethingThatIsNotARelease_IsRefused_AndTheAnswerShowsHowToWriteOne(string to)
    {
        // Act
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade("1.37.1", to);

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.NothingToDo.Should().BeFalse();
        decision.Reason.Should().Contain("like 1.37.3");
    }

    [Fact]
    public void AClusterWhoseOwnReleaseCannotBeRead_IsRefused()
    {
        // Act
        KubernetesUpgradeDecision decision = KubernetesUpgradeRules.MayUpgrade("stable", "1.37.3");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("cannot tell");
    }
}
