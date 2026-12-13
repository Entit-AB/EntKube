using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Upgrading Kubernetes on a Talos cluster. Talos does the whole cluster in one go when one
/// control plane is asked, so there is one order to give and one answer to read. The
/// machines are the pretend ones of <see cref="TalosClusterServiceTests"/>.
/// </summary>
public partial class TalosClusterServiceTests
{
    private const string NewerKubernetes = "1.37.4";

    private KubernetesUpgrade Upgrading() =>
        new KubernetesUpgrade(testDb.Factory, Build(), NoKubeadm(), NullLogger<KubernetesUpgrade>.Instance);

    [Fact]
    public async Task UpgradeKubernetes_AsksTheFirstControlPlane_AndWritesTheNewReleaseDown()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeKubernetesAsync(tenantId, clusterId, NewerKubernetes, onlyLook: false);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain($"This cluster runs Kubernetes {NewerKubernetes} now");
        machines.KubernetesUpgrades.Should().Equal(("10.0.0.21", NewerKubernetes, false));
        machines.Restarts.Should().BeEmpty("no machine is restarted for this");

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesVersion.Should().Be(NewerKubernetes);
        stored.ChangeInProgress.Should().BeNull();
    }

    [Fact]
    public async Task UpgradeKubernetes_OnlyLooking_ChangesNothing()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeKubernetesAsync(tenantId, clusterId, NewerKubernetes, onlyLook: true);

        // Assert
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        machines.KubernetesUpgrades.Should().Equal(("10.0.0.21", NewerKubernetes, true));
        (await Stored(clusterId)).KubernetesVersion.Should().Be("1.37.1");
    }

    [Fact]
    public async Task WhenTalosCannotUpgrade_TheOperatorReadsItsLastWord_AndTheClusterKeepsItsRelease()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        machines.KubernetesUpgradeFails = "error updating kube-apiserver: config version mismatch";

        // Act
        BareMetalOutcome outcome = await Build().UpgradeKubernetesAsync(tenantId, clusterId, NewerKubernetes, onlyLook: false);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.NothingWasTried.Should().BeFalse();
        outcome.Message.Should().Contain("Kubernetes was not upgraded on every machine").And.Contain("config version mismatch").And.NotContain("automatically detected");

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesVersion.Should().Be("1.37.1");
        stored.ChangeInProgress.Should().BeNull();
    }

    [Theory]
    [InlineData("1.37.1", "already runs Kubernetes 1.37.1")]
    [InlineData("1.36.4", "not taken back")]
    [InlineData("1.39.0", "one minor release at a time")]
    public async Task AnUpgradeTheRulesDoNotAllow_IsNotEvenAskedOfTalos(string to, string why)
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeKubernetesAsync(tenantId, clusterId, to, onlyLook: false);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain(why);
        machines.KubernetesUpgrades.Should().BeEmpty();
    }

    [Fact]
    public async Task WhileSomethingElseIsChangingTheCluster_KubernetesIsNotUpgraded_AndTheAnswerIsToWait()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            BareMetalCluster busy = await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId);
            busy.ChangeInProgress = "adding control plane 10.0.0.24";
            busy.ChangeStartedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        // Act
        BareMetalOutcome outcome = await Build().UpgradeKubernetesAsync(tenantId, clusterId, NewerKubernetes, onlyLook: false);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.NothingWasTried.Should().BeTrue();
        machines.KubernetesUpgrades.Should().BeEmpty();
    }

    [Fact]
    public async Task UpgradeKubernetes_OfAnotherTenantsCluster_IsNotFound()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Build().UpgradeKubernetesAsync(Guid.NewGuid(), clusterId, NewerKubernetes, onlyLook: false);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("not found");
        machines.KubernetesUpgrades.Should().BeEmpty();
    }

    // ──────── In the background ────────

    [Fact]
    public async Task AskingForAnUpgrade_HasTalosLookFirst_AndThenWritesItDown()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();

        // Act
        BareMetalOutcome outcome = await Upgrading().AskAsync(tenantId, clusterId, NewerKubernetes, withoutMovingWork: false, RestartDay);

        // Assert — looked, and changed nothing yet.
        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Message.Should().Contain($"Kubernetes {NewerKubernetes}").And.Contain("no machine is restarted");
        machines.KubernetesUpgrades.Should().Equal(("10.0.0.21", NewerKubernetes, true));

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeTo.Should().Be(NewerKubernetes);
        stored.KubernetesUpgradeStartedAt.Should().Be(RestartDay);
    }

    [Fact]
    public async Task WhenTalosLooksAndSaysNo_NothingBegins_AndTheOperatorReadsWhy()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        machines.KubernetesLookFails = "unsupported upgrade path 1.37->1.38 (from \"1.37.1\" to \"1.38.0\")";

        // Act
        BareMetalOutcome outcome = await Upgrading().AskAsync(tenantId, clusterId, "1.38.0", withoutMovingWork: false, RestartDay);

        // Assert
        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("unsupported upgrade path");
        (await Stored(clusterId)).KubernetesUpgradeStartedAt.Should().BeNull();
    }

    [Fact]
    public async Task APass_UpgradesTheWholeCluster_AndEndsTheRunWithANote()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, NewerKubernetes, withoutMovingWork: false, RestartDay);

        // Act
        await Upgrading().RunOnceAsync(RestartDay);
        await Upgrading().RunOnceAsync(RestartDay.AddMinutes(1));

        // Assert — once, not once a pass.
        machines.KubernetesUpgrades.Where(u => !u.OnlyLook).Should().HaveCount(1);

        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeStartedAt.Should().BeNull();
        stored.KubernetesUpgradeNote.Should().StartWith($"The cluster runs Kubernetes {NewerKubernetes} now");
        stored.KubernetesVersion.Should().Be(NewerKubernetes);
    }

    [Fact]
    public async Task APass_ThatTalosGivesUpOn_EndsTheRun_AndTheNoteSaysWhy()
    {
        // Arrange
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, NewerKubernetes, withoutMovingWork: false, RestartDay);
        machines.KubernetesUpgradeFails = "timeout waiting for kube-apiserver on 10.0.0.22";

        // Act
        await Upgrading().RunOnceAsync(RestartDay);

        // Assert
        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeStartedAt.Should().BeNull();
        stored.KubernetesUpgradeNote.Should().StartWith("Stopped: Kubernetes was not upgraded").And.Contain("timeout waiting for kube-apiserver");
        stored.KubernetesVersion.Should().Be("1.37.1");
    }

    [Fact]
    public async Task ARunThatFailsOutright_EndsWithTheReason_InsteadOfTryingForEver()
    {
        // Arrange — a kubeadm cluster whose SSH key is not in the vault: the step does not
        // answer "no", it fails.
        Guid clusterId = await AClusterOfFive();
        await Upgrading().AskAsync(tenantId, clusterId, NewerKubernetes, withoutMovingWork: false, RestartDay);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        // Act
        await Upgrading().RunOnceAsync(RestartDay);

        // Assert
        BareMetalCluster stored = await Stored(clusterId);
        stored.KubernetesUpgradeStartedAt.Should().BeNull();
        stored.KubernetesUpgradeNote.Should().StartWith("Stopped:").And.Contain("SSH key is not in the vault");
    }
}
