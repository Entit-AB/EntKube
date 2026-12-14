using EntKube.Web.Services.BareMetal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The rules for taking a Talos machine to another Talos release: which release may follow
/// which, and which image holds the new one. No machine is asked anything here.
/// </summary>
public class TalosUpgradeRulesTests
{
    private const string Empty = "376567988ad370138ad8b2698212367b8edcb69b5fd68c80be1f2ec7d603b4ba";

    // ──────── Which release may follow which ────────

    [Theory]
    [InlineData("v1.14.6", "v1.14.7")]
    [InlineData("v1.14.0", "v1.14.7")]
    [InlineData("v1.13.13", "v1.14.7")]
    [InlineData("1.13.2", "v1.14.7")]
    public void MayUpgrade_ToALaterPatch_OrToTheNextMinorRelease_IsAllowed(string runs, string to)
    {
        // Act
        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade(runs, to);

        // Assert
        decision.Allowed.Should().BeTrue(decision.Reason);
        decision.NothingToDo.Should().BeFalse();
    }

    [Theory]
    [InlineData("v1.14.7")]
    [InlineData("1.14.7")]
    public void MayUpgrade_ToTheReleaseTheMachineAlreadyRuns_SaysThereIsNothingToDo(string runs)
    {
        // Act — Talos itself would install the same release again and restart the machine.
        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade(runs, "v1.14.7");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.NothingToDo.Should().BeTrue();
        decision.Reason.Should().Contain("already runs Talos v1.14.7");
    }

    [Theory]
    [InlineData("v1.14.8")]
    [InlineData("v1.15.0")]
    [InlineData("v2.0.0")]
    public void MayUpgrade_FromANewerRelease_IsRefused_BecauseThatWouldBeGoingBack(string runs)
    {
        // Act
        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade(runs, "v1.14.7");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.NothingToDo.Should().BeFalse();
        decision.Reason.Should().Contain(runs).And.Contain("newer than v1.14.7").And.Contain("Upgrade EntKube");
    }

    [Theory]
    [InlineData("v1.12.12", "v1.13")]
    [InlineData("v1.11.0", "v1.12")]
    public void MayUpgrade_PastAMinorRelease_IsRefused_AndSaysWhichOneComesFirst(string runs, string first)
    {
        // Act — Talos tests upgrades between neighbouring minor releases only.
        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade(runs, "v1.14.7");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.NothingToDo.Should().BeFalse();
        decision.Reason.Should().Contain(runs).And.Contain("one minor release at a time").And.Contain(first);
    }

    [Fact]
    public void MayUpgrade_FromAnotherMajorRelease_IsRefused()
    {
        // Act
        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade("v0.14.3", "v1.14.7");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("v0.14.3");
    }

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v1.14")]
    [InlineData("v1.x.7")]
    public void MayUpgrade_FromSomethingThatIsNoRelease_IsRefused(string runs)
    {
        // Act
        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade(runs, "v1.14.7");

        // Assert
        decision.Allowed.Should().BeFalse();
        decision.NothingToDo.Should().BeFalse();
        decision.Reason.Should().Contain("cannot tell");
    }

    [Fact]
    public void MayUpgrade_FromAReleaseCandidateOfTheSameRelease_IsAllowed()
    {
        // Act — "v1.14.7-rc.1" comes before "v1.14.7".
        TalosUpgradeDecision decision = TalosUpgradeRules.MayUpgrade("v1.14.7-rc.1", "v1.14.7");

        // Assert
        decision.Allowed.Should().BeTrue(decision.Reason);
    }

    // ──────── Which image holds the new release ────────

    [Fact]
    public void ImageFor_AClusterOnStockTalos_IsTheFactorysImageWithNothingAdded()
    {
        // Act
        TalosUpgradeImage image = TalosUpgradeRules.ImageFor(null, "v1.14.7");

        // Assert
        image.Problem.Should().BeNull();
        image.Image.Should().Be($"factory.talos.dev/metal-installer/{Empty}:v1.14.7");
    }

    [Theory]
    [InlineData("factory.talos.dev/metal-installer/abc123:v1.14.6", "factory.talos.dev/metal-installer/abc123:v1.14.7")]
    [InlineData("registry.internal:5000/talos/installer:v1.13.13", "registry.internal:5000/talos/installer:v1.14.7")]
    [InlineData("registry.internal/talos/installer:1.14.6", "registry.internal/talos/installer:v1.14.7")]
    public void ImageFor_AClusterWithItsOwnImage_KeepsTheImageAndChangesOnlyTheRelease(string installedFrom, string expected)
    {
        // Act — what was added to the image (iSCSI, say) must still be there after the upgrade.
        TalosUpgradeImage image = TalosUpgradeRules.ImageFor(installedFrom, "v1.14.7");

        // Assert
        image.Problem.Should().BeNull();
        image.Image.Should().Be(expected);
    }

    [Theory]
    [InlineData("registry.internal/talos/installer")]
    [InlineData("registry.internal:5000/talos/installer")]
    [InlineData("registry.internal/talos/installer:latest")]
    [InlineData("registry.internal/talos/installer:production")]
    [InlineData("registry.internal/talos/installer@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("registry.internal/talos/installer:v1.14.6@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void ImageFor_AnImageWhoseNameDoesNotEndInARelease_IsAProblem_NotAGuess(string installedFrom)
    {
        // Act
        TalosUpgradeImage image = TalosUpgradeRules.ImageFor(installedFrom, "v1.14.7");

        // Assert
        image.Image.Should().BeNull();
        image.Problem.Should().Contain(installedFrom).And.Contain("v1.14.7");
    }
}
