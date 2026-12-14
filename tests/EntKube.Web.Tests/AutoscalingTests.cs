using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using EntKube.Web.Services.BareMetal.ExternalGrpc;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>The rules of a cluster that scales by itself that need no database and no machine.</summary>
public class AutoscalingRulesTests
{
    private static readonly DateTime Today = new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0, 1, null)]
    [InlineData(3, 3, null)]
    [InlineData(0, 500, null)]
    [InlineData(-1, 3, "The smallest number of machines cannot be less than none.")]
    [InlineData(0, 0, "The largest number of machines must be at least one, or the cluster could never grow.")]
    [InlineData(4, 3, "The largest number of machines (3) is below the smallest (4).")]
    [InlineData(0, 501, "The largest number of machines cannot be above 500.")]
    public void ARange_IsTurnedAwayWithTheReason_WhenAClusterCouldNotBeKeptWithinIt(int smallest, int largest, string? why)
    {
        // Act
        string? reason = AutoscalingRules.WhyNot(smallest, largest);

        // Assert
        reason.Should().Be(why);
    }

    [Fact]
    public void TheNameANodeCarries_IsMadeFromTheRowTheMachineWaitedOn()
    {
        // Arrange
        Guid waited = Guid.Parse("0f0e0d0c-0b0a-0908-0706-050403020100");

        // Act
        string name = AutoscalingRules.ProviderIdOf(waited);

        // Assert
        name.Should().Be("entkube://0f0e0d0c-0b0a-0908-0706-050403020100");
    }

    [Fact]
    public void TheAutoscalersCertificate_ProvesACallerAndNothingElse_AndIsKnownByItsFingerprint()
    {
        // Act
        (string certificatePem, string keyPem, string fingerprint) = AutoscalingRules.NewCertificate("rack: one/ö", Today);

        // Assert: it is a certificate with its own key, for two years, for showing who calls.
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(certificatePem, keyPem);
        certificate.HasPrivateKey.Should().BeTrue();
        certificate.Subject.Should().Be("CN=autoscaler of rack one");
        certificate.NotBefore.ToUniversalTime().Should().Be(Today.AddMinutes(-5));
        certificate.NotAfter.ToUniversalTime().Should().Be(Today.AddDays(730));

        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single()
            .EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Select(o => o.Value)
            .Should().Equal("1.3.6.1.5.5.7.3.2");

        keyPem.Should().StartWith("-----BEGIN PRIVATE KEY-----", "that is the form the autoscaler reads");

        // The fingerprint is of the certificate, so the key is not needed to recognise it.
        fingerprint.Should().Be(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(certificate.RawData)));
        fingerprint.Should().Be(AutoscalingRules.FingerprintOf(certificate));
    }

    [Theory]
    [InlineData(-6, null)]
    [InlineData(-4, "known")]
    [InlineData(0, "known")]
    [InlineData(730 * 24 * 60 - 1, "known")]
    [InlineData(730 * 24 * 60 + 1, null)]
    public void ACaller_IsKnownByTheirCertificate_OnlyWhileItIsValid(int minutesAfterItWasMade, string? expected)
    {
        // Arrange
        (string certificatePem, _, string fingerprint) = AutoscalingRules.NewCertificate("rack-one", Today);
        using X509Certificate2 shown = X509Certificate2.CreateFromPem(certificatePem);

        // Act
        string? caller = AutoscalerCaller.Of(shown, Today.AddMinutes(minutesAfterItWasMade));

        // Assert
        caller.Should().Be(expected is null ? null : fingerprint);
    }

    [Fact]
    public void ACallerWhoShowsNoCertificate_IsNobody()
    {
        // Act
        string? caller = AutoscalerCaller.Of(null, Today);

        // Assert
        caller.Should().BeNull();
    }

    [Fact]
    public void TwoCertificates_AreNeverTheSame()
    {
        // Act
        string one = AutoscalingRules.NewCertificate("rack-one", Today).Fingerprint;
        string other = AutoscalingRules.NewCertificate("rack-one", Today).Fingerprint;

        // Assert
        one.Should().NotBe(other);
    }

    [Fact]
    public void WhatIsInstalledInTheCluster_IsASecretTheUpstreamAutoscalerIsPointedAt()
    {
        // Act
        string text = AutoscalingRules.Instructions(
            "entkube.example.com:8443",
            "-----BEGIN CERTIFICATE-----\nAUTHORITY\n-----END CERTIFICATE-----\n",
            "-----BEGIN CERTIFICATE-----\nCALLER\n-----END CERTIFICATE-----\r\n",
            "-----BEGIN PRIVATE KEY-----\nKEY\n-----END PRIVATE KEY-----");

        // Assert: the Secret, with the autoscaler's own settings file pointing at its other files.
        text.Should().Contain("""
            apiVersion: v1
            kind: Secret
            metadata:
              name: entkube-autoscaler
              namespace: kube-system
            stringData:
              cloud-config: |
                address: "entkube.example.com:8443"
                key: /etc/entkube-autoscaler/tls.key
                cert: /etc/entkube-autoscaler/tls.crt
                cacert: /etc/entkube-autoscaler/ca.crt
              ca.crt: |
                -----BEGIN CERTIFICATE-----
                AUTHORITY
                -----END CERTIFICATE-----
              tls.crt: |
                -----BEGIN CERTIFICATE-----
                CALLER
                -----END CERTIFICATE-----
              tls.key: |
                -----BEGIN PRIVATE KEY-----
                KEY
                -----END PRIVATE KEY-----
            """.ReplaceLineEndings("\n"));

        text.Should().NotContain("\r");

        // And the upstream chart told to use the external provider with that Secret.
        // Without a cluster name the upstream chart installs nothing and says "deployed".
        text.Should().Contain("--set autoDiscovery.clusterName=entkube");
        text.Should().Contain("--set cloudProvider=externalgrpc")
            .And.Contain("--set extraArgs.cloud-config=/etc/entkube-autoscaler/cloud-config")
            .And.Contain("--set extraVolumeSecrets.entkube-autoscaler.name=entkube-autoscaler")
            .And.Contain("--set extraVolumeSecrets.entkube-autoscaler.mountPath=/etc/entkube-autoscaler");
    }
}

/// <summary>
/// A cluster that grows and shrinks by itself: the upstream autoscaler calls, and EntKube
/// answers from the workers that announced themselves and the machines that wait.
/// </summary>
public partial class TalosClusterServiceTests
{
    private const string Group = AutoscalingRules.GroupId;

    private static readonly string EntKubesCertificate = "-----BEGIN CERTIFICATE-----\nENTKUBE\n-----END CERTIFICATE-----\n";

    private AutoscalerSettings autoscalerSettings = SettingsWith(EntKubesCertificate);

    private static AutoscalerSettings SettingsWith(string certificate)
    {
        string file = Path.Combine(Path.GetTempPath(), $"entkube-autoscaler-test-{Guid.NewGuid():N}.pem");
        File.WriteAllText(file, certificate);

        return new AutoscalerSettings { Port = 8443, Address = "entkube.example.com:8443", CertificatePath = file, KeyPath = file };
    }

    private BareMetalAutoscaling Autoscaling() =>
        new BareMetalAutoscaling(testDb.Factory, Enrolment(), Build(), Power(), autoscalerSettings, NullLogger<BareMetalAutoscaling>.Instance);

    /// <summary>A cluster that takes machines that announce themselves and scales by itself; returns what its autoscaler is known by.</summary>
    private async Task<(Guid ClusterId, string Key, string Caller)> AScalingCluster(int smallest = 0, int largest = 5)
    {
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        string caller = await TurnedOn(clusterId, smallest, largest);
        return (clusterId, key, caller);
    }

    private async Task<string> TurnedOn(Guid clusterId, int smallest = 0, int largest = 5)
    {
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, smallest, largest, EnrolDay);
        on.Outcome.Succeeded.Should().BeTrue(on.Outcome.Message);
        return (await Stored(clusterId)).AutoscalerCertificateFingerprint!;
    }

    private static string AddressOf(int number) => $"10.0.0.{40 + number}";

    /// <summary>A machine starts and announces itself; nobody has accepted it. Returns the name its node would carry.</summary>
    private async Task<string> AMachineThatWaits(Guid clusterId, string key, int number, DateTime? at = null)
    {
        MachineAnnouncement who = new MachineAnnouncement(
            $"11111111-2222-3333-4444-5555555500{40 + number}", $"EK-SERIAL-00{40 + number}", $"52:54:00:09:00:{40 + number}");

        await Enrolment().AnswerAsync(key, who, AddressOf(number), at ?? EnrolDay);

        Guid waitingId = (await WaitingAt(clusterId)).Single(w => w.Address == AddressOf(number)).Id;
        return AutoscalingRules.ProviderIdOf(waitingId);
    }

    /// <summary>A machine that announced itself, was accepted by a person, took its configuration and, unless told otherwise, joined.</summary>
    private async Task<string> AnAnnouncedWorker(Guid clusterId, string key, int number, bool joined = true)
    {
        string providerId = await AMachineThatWaits(clusterId, key, number);
        Guid waitingId = (await WaitingAt(clusterId)).Single(w => w.Address == AddressOf(number)).Id;

        (await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay)).Succeeded.Should().BeTrue();

        MachineAnnouncement who = new MachineAnnouncement(
            $"11111111-2222-3333-4444-5555555500{40 + number}", $"EK-SERIAL-00{40 + number}", $"52:54:00:09:00:{40 + number}");

        (await Enrolment().AnswerAsync(key, who, AddressOf(number), EnrolDay)).Kind.Should().Be(EnrolmentAnswerKind.Configuration);

        if (joined)
        {
            machines.Running(AddressOf(number));
            await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay);
        }

        machines.Asked.Clear();
        return providerId;
    }

    // ──────── A machine that announced itself carries a name ────────

    [Fact]
    public async Task AMachineThatAnnouncedItself_IsConfiguredToWriteItsNameOnItsNode_WhetherOrNotTheClusterScales()
    {
        // Arrange: the name cannot be given to a node afterwards, so every such machine gets
        // one, and a cluster can be told to scale later.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        string providerId = await AMachineThatWaits(clusterId, key, 1);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;
        await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay);
        machines.Asked.Clear();

        // Act
        await Enrolment().AnswerAsync(key, new MachineAnnouncement("11111111-2222-3333-4444-555555550041", "EK-SERIAL-0041", "52:54:00:09:00:41"), AddressOf(1), EnrolDay);

        // Assert
        IReadOnlyList<string> generated = machines.Asked.Single(a => a.Contains("gen") && a.Contains("config"));
        generated.Should().ContainInOrder("--config-patch-worker", "{\"apiVersion\":\"v1alpha1\",\"kind\":\"KubeletConfig\",\"extraArgs\":{\"provider-id\":\"" + providerId + "\"}}");
        (await StoredMachine(clusterId, AddressOf(1))).ProviderId.Should().Be(providerId);
    }

    [Fact]
    public async Task AMachineAddedByItsAddress_CarriesNoName_SoTheAutoscalerIsNeverToldAboutIt()
    {
        // Arrange
        Guid clusterId = await ACluster();
        machines.Waiting("10.0.0.31");

        // Act
        (await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.31", BareMetalMachineRole.Worker, fingerprint: null)).Succeeded.Should().BeTrue();

        // Assert
        (await StoredMachine(clusterId, "10.0.0.31")).ProviderId.Should().BeNull();
        machines.Asked.Where(a => a.Contains("gen") && a.Contains("config")).Should().OnlyContain(a => !a.Contains("--config-patch-worker"));
    }

    // ──────── Turning it on and off ────────

    [Fact]
    public async Task TurningItOn_GivesWhatToInstallOnce_AndKeepsOnlyTheCertificatesFingerprint()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 1, 4, EnrolDay);

        // Assert
        on.Outcome.Succeeded.Should().BeTrue(on.Outcome.Message);
        BareMetalCluster stored = await Stored(clusterId);
        stored.AutoscaleSmallest.Should().Be(1);
        stored.AutoscaleLargest.Should().Be(4);

        // What is handed over names this EntKube and carries EntKube's certificate to know it by.
        on.Instructions.Should().Contain("address: \"entkube.example.com:8443\"").And.Contain("ENTKUBE");

        // The certificate in it is the one EntKube will recognise, made for this cluster on this day.
        int from = on.Instructions!.IndexOf("  tls.crt: |", StringComparison.Ordinal);
        int to = on.Instructions.IndexOf("  tls.key: |", StringComparison.Ordinal);
        string itsLines = string.Join("\n", on.Instructions[from..to].Split('\n').Skip(1).Select(line => line.Trim()));
        using X509Certificate2 handedOver = X509Certificate2.CreateFromPem(itsLines);
        stored.AutoscalerCertificateFingerprint.Should().Be(AutoscalingRules.FingerprintOf(handedOver));
        handedOver.Subject.Should().Be($"CN=autoscaler of {stored.Cluster.Name}");
        handedOver.NotAfter.ToUniversalTime().Should().Be(EnrolDay.AddDays(730));
        on.Instructions.Should().Contain("-----BEGIN PRIVATE KEY-----");
    }

    [Fact]
    public async Task TurningItOn_HandsOverTheSignersCertificate_WhenEntKubesOwnWasSignedBySomebodyElse()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);
        autoscalerSettings.AuthorityPath = SettingsWith("-----BEGIN CERTIFICATE-----\nTHE SIGNER\n-----END CERTIFICATE-----\n").CertificatePath;

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 0, 4, EnrolDay);

        // Assert
        on.Instructions.Should().Contain("THE SIGNER").And.NotContain("ENTKUBE");
    }

    [Fact]
    public async Task TurningItOnAgain_MakesANewCertificate_AndTheOldOneIsNoLongerKnown()
    {
        // Arrange
        (Guid clusterId, _, string old) = await AScalingCluster();

        // Act
        string fresh = await TurnedOn(clusterId);

        // Assert
        fresh.Should().NotBe(old);
        (await Autoscaling().GroupsAsync(old, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await Autoscaling().GroupsAsync(fresh, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.Done);
    }

    [Fact]
    public async Task TurningItOn_ForAnotherTenantsCluster_IsRefusedAsIfItDidNotExist()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(Guid.NewGuid(), clusterId, 0, 4, EnrolDay);

        // Assert
        on.Outcome.Succeeded.Should().BeFalse();
        on.Outcome.Message.Should().Be("Bare-metal cluster not found.");
        on.Instructions.Should().BeNull();
        (await Stored(clusterId)).AutoscalerCertificateFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task TurningItOn_ForAKubeadmCluster_IsRefused_BecauseOnlyTalosMachinesAnnounceThemselves()
    {
        // Arrange: everything else is in place, so the kind of cluster is the only reason left.
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 0, 4, EnrolDay);

        // Assert
        on.Outcome.Succeeded.Should().BeFalse();
        on.Outcome.Message.Should().StartWith("Only a Talos cluster can scale by itself");
        on.Instructions.Should().BeNull();
        (await Stored(clusterId)).AutoscalerCertificateFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task TurningItOn_IsRefused_WhenTheClusterTakesNoMachinesThatAnnounceThemselves()
    {
        // Arrange: there would be nothing to grow by.
        Guid clusterId = await ACluster();

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 0, 4, EnrolDay);

        // Assert
        on.Outcome.Succeeded.Should().BeFalse();
        on.Outcome.Message.Should().StartWith("This cluster takes no machines that announce themselves");
        (await Stored(clusterId)).AutoscalerCertificateFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task TurningItOn_IsRefused_WhenThisEntKubeTakesNoCallsFromAutoscalers()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);
        autoscalerSettings.Port = 0;

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 0, 4, EnrolDay);

        // Assert
        on.Outcome.Succeeded.Should().BeFalse();
        on.Outcome.Message.Should().StartWith("This EntKube does not take calls from autoscalers.");
        (await Stored(clusterId)).AutoscalerCertificateFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task TurningItOn_IsRefused_WithARangeNoClusterCouldBeKeptWithin()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 4, 3, EnrolDay);

        // Assert
        on.Outcome.Succeeded.Should().BeFalse();
        on.Outcome.Message.Should().Be("The largest number of machines (3) is below the smallest (4).");
        (await Stored(clusterId)).AutoscalerCertificateFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task TurningItOn_LeavesTheClusterAsItWas_WhenEntKubesCertificateCannotBeRead()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);
        File.Delete(autoscalerSettings.CertificatePath!);

        // Act
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 0, 4, EnrolDay);

        // Assert
        on.Outcome.Succeeded.Should().BeFalse();
        on.Outcome.Message.Should().StartWith("The certificate that autoscalers are to know this EntKube by could not be read.");
        (await Stored(clusterId)).AutoscalerCertificateFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task TheRange_CanBeChanged_AndTheAutoscalersCertificateStays()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster(0, 5);

        // Act
        BareMetalOutcome changed = await Autoscaling().SetRangeAsync(tenantId, clusterId, 2, 9);
        BareMetalOutcome wrong = await Autoscaling().SetRangeAsync(tenantId, clusterId, 9, 2);
        BareMetalOutcome stranger = await Autoscaling().SetRangeAsync(Guid.NewGuid(), clusterId, 1, 1);

        // Assert
        changed.Succeeded.Should().BeTrue(changed.Message);
        wrong.Message.Should().Be("The largest number of machines (2) is below the smallest (9).");
        stranger.Message.Should().Be("Bare-metal cluster not found.");

        BareMetalCluster stored = await Stored(clusterId);
        (stored.AutoscaleSmallest, stored.AutoscaleLargest).Should().Be((2, 9));
        stored.AutoscalerCertificateFingerprint.Should().Be(caller);
    }

    [Fact]
    public async Task TheRange_OfAClusterThatDoesNotScale_IsNotChanged()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        BareMetalOutcome changed = await Autoscaling().SetRangeAsync(tenantId, clusterId, 1, 3);

        // Assert
        changed.Succeeded.Should().BeFalse();
        changed.Message.Should().Be("This cluster does not scale by itself.");
        (await Stored(clusterId)).AutoscaleLargest.Should().Be(0);
    }

    [Fact]
    public async Task TurningItOff_TurnsTheAutoscalerAway_AndKeepsTheMachinesItWantedGone()
    {
        // Arrange: the autoscaler asked for a machine to go, and before its turn came a
        // person turned autoscaling off.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string worker = await AnAnnouncedWorker(clusterId, key, 1);
        (await Autoscaling().TakeOutAsync(caller, Group, [worker], EnrolDay)).Succeeded.Should().BeTrue();

        // Act
        BareMetalOutcome off = await Autoscaling().TurnOffAsync(tenantId, clusterId);
        await Autoscaling().TakeOutNextAsync(tenantId, clusterId, EnrolDay.AddMinutes(1));

        // Assert
        off.Succeeded.Should().BeTrue(off.Message);
        (await Autoscaling().GroupsAsync(caller, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await StoredMachine(clusterId, AddressOf(1))).RemovalQueuedAt.Should().BeNull();
        machines.Asked.Should().NotContain(a => a.Contains("reset"));
    }

    [Fact]
    public async Task TurningItOff_ForAnotherTenantsCluster_ChangesNothing()
    {
        // Arrange
        (Guid clusterId, _, string caller) = await AScalingCluster();

        // Act
        BareMetalOutcome off = await Autoscaling().TurnOffAsync(Guid.NewGuid(), clusterId);

        // Assert
        off.Message.Should().Be("Bare-metal cluster not found.");
        (await Stored(clusterId)).AutoscalerCertificateFingerprint.Should().Be(caller);
    }

    // ──────── Who calls ────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task ACallerNoClusterWasGivenACertificateFor_GetsNothingAndChangesNothing(string? caller)
    {
        // Arrange: one cluster that scales, with a machine waiting and a worker, and one
        // that does not scale and so has no fingerprint at all.
        (Guid clusterId, string key, _) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 1);
        string worker = await AnAnnouncedWorker(clusterId, key, 2);
        await ASecondTalosCluster();
        BareMetalAutoscaling autoscaling = Autoscaling();

        // Act and assert
        (await autoscaling.GroupsAsync(caller, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await autoscaling.GroupOfAsync(caller, worker, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await autoscaling.TargetSizeAsync(caller, Group, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await autoscaling.MachinesAsync(caller, Group, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await autoscaling.GrowAsync(caller, Group, 1, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await autoscaling.TakeOutAsync(caller, Group, [worker], EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);
        (await autoscaling.GiveUpOnAsync(caller, Group, 1, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownCaller);

        (await WaitingAt(clusterId)).Should().OnlyContain(w => w.AcceptedAt == null);
        (await StoredMachine(clusterId, AddressOf(2))).RemovalQueuedAt.Should().BeNull();
    }

    [Fact]
    public async Task ACaller_NamingAGroupItDoesNotHave_IsToldSo()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 1);
        BareMetalAutoscaling autoscaling = Autoscaling();

        // Act and assert
        (await autoscaling.TargetSizeAsync(caller, "control-planes", EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownGroup);
        (await autoscaling.MachinesAsync(caller, "", EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownGroup);
        (await autoscaling.GrowAsync(caller, null, 1, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownGroup);
        (await autoscaling.TakeOutAsync(caller, "other", ["entkube://x"], EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownGroup);
        (await autoscaling.GiveUpOnAsync(caller, "other", 1, EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.UnknownGroup);
        (await WaitingAt(clusterId)).Should().OnlyContain(w => w.AcceptedAt == null);
    }

    [Fact]
    public async Task ACaller_CanOnlyEverReachItsOwnCluster()
    {
        // Arrange: two clusters that scale, each with a worker that announced itself.
        (Guid one, string keyOfOne, string callerOfOne) = await AScalingCluster();
        string workerOfOne = await AnAnnouncedWorker(one, keyOfOne, 1);

        Guid two = await ASecondTalosCluster();
        string keyOfTwo = await AnOpenDoor(two);
        string callerOfTwo = await TurnedOn(two);
        string workerOfTwo = await AnAnnouncedWorker(two, keyOfTwo, 2);

        // Act: the first cluster's autoscaler names the second cluster's machine.
        AutoscalerReply<string> whose = await Autoscaling().GroupOfAsync(callerOfOne, workerOfTwo, EnrolDay);
        AutoscalerReply<int> takenOut = await Autoscaling().TakeOutAsync(callerOfOne, Group, [workerOfOne, workerOfTwo], EnrolDay);

        // Assert: it is not one of its machines, and naming it takes out nothing at all.
        whose.Value.Should().Be("");
        takenOut.Kind.Should().Be(AutoscalerReplyKind.Refused);
        takenOut.Message.Should().Be($"{workerOfTwo} is not a machine of this group, so nothing was taken out.");
        (await StoredMachine(one, AddressOf(1))).RemovalQueuedAt.Should().BeNull();
        (await StoredMachine(two, AddressOf(2))).RemovalQueuedAt.Should().BeNull();
        (await Autoscaling().MachinesAsync(callerOfTwo, Group, EnrolDay)).Value.Should().Equal(new AutoscalerMachine(workerOfTwo, AutoscalerMachineState.Running));
    }

    // ──────── What the autoscaler is told ────────

    [Fact]
    public async Task TheGroup_CanGrowByTheMachinesThatWait_AndNoFurtherThanAPersonAllowed()
    {
        // Arrange: one worker, two machines waiting, and room for five.
        (Guid clusterId, string key, string caller) = await AScalingCluster(smallest: 1, largest: 5);
        await AnAnnouncedWorker(clusterId, key, 1);
        await AMachineThatWaits(clusterId, key, 2);
        await AMachineThatWaits(clusterId, key, 3);

        // Act
        AutoscalerGroup threeReachable = (await Autoscaling().GroupsAsync(caller, EnrolDay)).Value!.Single();
        await Autoscaling().SetRangeAsync(tenantId, clusterId, 1, 2);
        AutoscalerGroup cappedAtTwo = (await Autoscaling().GroupsAsync(caller, EnrolDay)).Value!.Single();

        // Assert
        threeReachable.Should().Be(new AutoscalerGroup(Group, 1, 3, "1 workers that announced themselves, 2 more waiting, 0 switched off; kept between 1 and 5"));
        (cappedAtTwo.Smallest, cappedAtTwo.Largest).Should().Be((1, 2));
    }

    [Fact]
    public async Task TheGroup_IsNeverSaidToBeSmallerThanItIs()
    {
        // Arrange: two workers, and then a person lowers the largest size to one. Nothing is
        // waiting, and the smallest size is above what is there.
        (Guid clusterId, string key, string caller) = await AScalingCluster(smallest: 0, largest: 5);
        await AnAnnouncedWorker(clusterId, key, 1);
        await AnAnnouncedWorker(clusterId, key, 2);
        await Autoscaling().SetRangeAsync(tenantId, clusterId, 0, 1);

        // Act
        AutoscalerGroup group = (await Autoscaling().GroupsAsync(caller, EnrolDay)).Value!.Single();

        // Assert
        group.Largest.Should().Be(2);
    }

    [Fact]
    public async Task TheSmallestSize_IsNotSaidToBeAboveWhatCanBeReached()
    {
        // Arrange: a person wants at least three, and only one machine exists.
        (Guid clusterId, string key, string caller) = await AScalingCluster(smallest: 3, largest: 5);
        await AMachineThatWaits(clusterId, key, 1);

        // Act
        AutoscalerGroup group = (await Autoscaling().GroupsAsync(caller, EnrolDay)).Value!.Single();

        // Assert
        (group.Smallest, group.Largest).Should().Be((1, 1));
    }

    [Fact]
    public async Task AMachineThatStoppedAsking_OrWhoseAddressIsAlreadyInTheCluster_IsNotCountedAsWaiting()
    {
        // Arrange: one machine asked six minutes ago, one announces itself from a control
        // plane's address, one asked just now.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 1, at: EnrolDay.AddMinutes(-6));
        await Enrolment().AnswerAsync(key, new MachineAnnouncement("11111111-2222-3333-4444-555555550021", "EK-SERIAL-0021", null), "10.0.0.21", EnrolDay);
        await AMachineThatWaits(clusterId, key, 3);

        // Act
        AutoscalerGroup group = (await Autoscaling().GroupsAsync(caller, EnrolDay)).Value!.Single();
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay);

        // Assert
        group.Largest.Should().Be(1);
        grown.Succeeded.Should().BeTrue(grown.Message);
        (await WaitingAt(clusterId)).Where(w => w.AcceptedAt != null).Should().ContainSingle().Which.Address.Should().Be(AddressOf(3));
    }

    [Fact]
    public async Task ANode_BelongsToTheGroup_OnlyWhenItIsAWorkerThatAnnouncedItself()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string worker = await AnAnnouncedWorker(clusterId, key, 1);
        BareMetalAutoscaling autoscaling = Autoscaling();

        // Act and assert: a control plane and a worker added by address carry no name at
        // all, and a name nobody here has is somebody else's.
        (await autoscaling.GroupOfAsync(caller, worker, EnrolDay)).Value.Should().Be(Group);
        (await autoscaling.GroupOfAsync(caller, "", EnrolDay)).Value.Should().Be("");
        (await autoscaling.GroupOfAsync(caller, null, EnrolDay)).Value.Should().Be("");
        (await autoscaling.GroupOfAsync(caller, "entkube://" + Guid.NewGuid(), EnrolDay)).Value.Should().Be("");
        (await autoscaling.GroupOfAsync(caller, "", EnrolDay)).Kind.Should().Be(AutoscalerReplyKind.Done);
    }

    [Fact]
    public async Task TheGroupsSize_CountsWhatIsInAndOnItsWayIn_AndNotWhatIsOnItsWayOutOrFailed()
    {
        // Arrange: one that joined, one that took its configuration and is installing, one a
        // person accepted that has not come for its configuration, one that only waits, one
        // the autoscaler asked to be taken out, and one whose joining failed.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string joined = await AnAnnouncedWorker(clusterId, key, 1);
        string installing = await AnAnnouncedWorker(clusterId, key, 2, joined: false);
        string accepted = await AMachineThatWaits(clusterId, key, 3);
        await Enrolment().AcceptAsync(tenantId, clusterId, (await WaitingAt(clusterId)).Single(w => w.Address == AddressOf(3)).Id, EnrolDay);
        await AMachineThatWaits(clusterId, key, 4);
        string leaving = await AnAnnouncedWorker(clusterId, key, 5);
        (await Autoscaling().TakeOutAsync(caller, Group, [leaving], EnrolDay)).Succeeded.Should().BeTrue();
        await AnAnnouncedWorker(clusterId, key, 6, joined: false);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            await db.BareMetalMachines.Where(m => m.Address == AddressOf(6)).ExecuteUpdateAsync(set => set.SetProperty(m => m.State, BareMetalMachineState.Failed));
        }

        // Act
        AutoscalerReply<int> size = await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay);
        AutoscalerReply<IReadOnlyList<AutoscalerMachine>> list = await Autoscaling().MachinesAsync(caller, Group, EnrolDay);

        // Assert
        size.Value.Should().Be(3);

        list.Value.Should().BeEquivalentTo(new AutoscalerMachine[]
        {
            new AutoscalerMachine(joined, AutoscalerMachineState.Running),
            new AutoscalerMachine(installing, AutoscalerMachineState.Coming),
            new AutoscalerMachine(accepted, AutoscalerMachineState.Coming),
            new AutoscalerMachine(leaving, AutoscalerMachineState.Leaving),
        });
    }

    [Fact]
    public async Task AWorkerAPersonAddedByAddress_IsNotInTheGroup_BecauseTheAutoscalerNeverBroughtIt()
    {
        // Arrange: two workers that are in the cluster. One announced itself and carries a
        // name; the other was added by its address, so it has none.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string announced = await AnAnnouncedWorker(clusterId, key, 1);
        await AnAnnouncedWorker(clusterId, key, 2);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            await db.BareMetalMachines.Where(m => m.Address == AddressOf(2)).ExecuteUpdateAsync(set => set.SetProperty(m => m.ProviderId, (string?)null));
        }

        // Act
        AutoscalerReply<int> size = await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay);
        AutoscalerReply<IReadOnlyList<AutoscalerMachine>> list = await Autoscaling().MachinesAsync(caller, Group, EnrolDay);

        // Assert: the autoscaler is told of one machine, and can never ask for the other to be taken out.
        size.Value.Should().Be(1);
        list.Value.Should().BeEquivalentTo(new AutoscalerMachine[] { new AutoscalerMachine(announced, AutoscalerMachineState.Running) });
    }

    [Fact]
    public async Task AnAcceptanceThatRanOut_IsNoLongerOnItsWay()
    {
        // Arrange: accepted sixteen minutes ago, and the machine never came for its configuration.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Succeeded.Should().BeTrue();

        // Act
        int soonAfter = (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddMinutes(15))).Value;
        int later = (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddMinutes(16))).Value;

        // Assert
        soonAfter.Should().Be(1);
        later.Should().Be(0);
    }

    // ──────── Growing ────────

    [Fact]
    public async Task Growing_AcceptsTheMachinesThatWaitedLongest_AndTheyAreHandedTheirConfigurationWhenTheyAsk()
    {
        // Arrange: three wait; the second one announced itself first.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 2, at: EnrolDay.AddMinutes(-3));
        await AMachineThatWaits(clusterId, key, 2, at: EnrolDay);
        await AMachineThatWaits(clusterId, key, 1, at: EnrolDay.AddMinutes(-2));
        await AMachineThatWaits(clusterId, key, 1, at: EnrolDay);
        await AMachineThatWaits(clusterId, key, 3, at: EnrolDay.AddMinutes(-1));
        await AMachineThatWaits(clusterId, key, 3, at: EnrolDay);

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 2, EnrolDay.AddSeconds(10));

        // Assert
        grown.Kind.Should().Be(AutoscalerReplyKind.Done);
        grown.Value.Should().Be(2);

        List<BareMetalWaitingMachine> waiting = await WaitingAt(clusterId);
        waiting.Where(w => w.AcceptedAt != null).Select(w => w.Address).Should().BeEquivalentTo(new string[] { AddressOf(2), AddressOf(1) });
        waiting.Single(w => w.Address == AddressOf(2)).AcceptedFromAddress.Should().Be(AddressOf(2));
        (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddSeconds(10))).Value.Should().Be(2);

        // The machine asks again and gets its configuration, like one a person accepted.
        EnrolmentAnswer answer = await Enrolment().AnswerAsync(
            key, new MachineAnnouncement("11111111-2222-3333-4444-555555550042", "EK-SERIAL-0042", "52:54:00:09:00:42"), AddressOf(2), EnrolDay.AddSeconds(20));

        answer.Kind.Should().Be(EnrolmentAnswerKind.Configuration);
    }

    [Fact]
    public async Task Growing_ByMoreThanWait_AcceptsTheOnesThereAre()
    {
        // Arrange: the autoscaler was told the largest size a moment ago, and one of the two
        // machines has been switched off since.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 1);

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 2, EnrolDay);

        // Assert
        grown.Kind.Should().Be(AutoscalerReplyKind.Done);
        grown.Value.Should().Be(1);
    }

    [Fact]
    public async Task Growing_IsRefused_WhenNothingWaits()
    {
        // Arrange
        (_, _, string caller) = await AScalingCluster();

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay);

        // Assert
        grown.Kind.Should().Be(AutoscalerReplyKind.Refused);
        grown.Message.Should().Be("No machine is waiting to be taken in, and none is switched off that could be switched on. The cluster grows when a machine that starts announces itself.");
    }

    [Fact]
    public async Task Growing_IsRefused_AboveTheLargestSizeAPersonAllowed()
    {
        // Arrange: one worker, room for two, and two machines waiting.
        (Guid clusterId, string key, string caller) = await AScalingCluster(smallest: 0, largest: 2);
        await AnAnnouncedWorker(clusterId, key, 1);
        await AMachineThatWaits(clusterId, key, 2);
        await AMachineThatWaits(clusterId, key, 3);

        // Act
        AutoscalerReply<int> tooMany = await Autoscaling().GrowAsync(caller, Group, 2, EnrolDay);
        AutoscalerReply<int> justRight = await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay);

        // Assert
        tooMany.Kind.Should().Be(AutoscalerReplyKind.Refused);
        tooMany.Message.Should().Be("1 machines and 2 more would be above the 2 this cluster may have.");
        justRight.Succeeded.Should().BeTrue(justRight.Message);
        (await WaitingAt(clusterId)).Count(w => w.AcceptedAt != null).Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Growing_ByNothingOrLess_IsRefused(int by)
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AMachineThatWaits(clusterId, key, 1);

        // Act
        AutoscalerReply<int> grown = await Autoscaling().GrowAsync(caller, Group, by, EnrolDay);

        // Assert
        grown.Kind.Should().Be(AutoscalerReplyKind.Refused);
        grown.Message.Should().Be("A group grows by one machine or more.");
        (await WaitingAt(clusterId)).Should().OnlyContain(w => w.AcceptedAt == null);
    }

    // ──────── Shrinking ────────

    [Fact]
    public async Task TakingOut_MarksTheMachines_AndTheBackgroundTaskWipesThemOneAtATime_OldestFirst()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string first = await AnAnnouncedWorker(clusterId, key, 1);
        string second = await AnAnnouncedWorker(clusterId, key, 2);
        string third = await AnAnnouncedWorker(clusterId, key, 3);

        // Act: the autoscaler asks twice, a minute apart. Nothing is wiped by the asking.
        (await Autoscaling().TakeOutAsync(caller, Group, [second], EnrolDay)).Value.Should().Be(1);
        (await Autoscaling().TakeOutAsync(caller, Group, [first, second], EnrolDay.AddMinutes(1))).Value.Should().Be(1, "the second was marked already");
        machines.Asked.Should().NotContain(a => a.Contains("reset"));
        (await Autoscaling().TargetSizeAsync(caller, Group, EnrolDay.AddMinutes(1))).Value.Should().Be(1);

        await Autoscaling().TakeOutNextAsync(tenantId, clusterId, EnrolDay.AddMinutes(2));

        // Assert: one pass, one machine: the one asked for first.
        machines.Asked.Where(a => a.Contains("reset")).Should().ContainSingle().Which.Should().Contain(AddressOf(2));
        (await Stored(clusterId)).Machines.Select(m => m.Address).Should().Contain(new string[] { AddressOf(1), AddressOf(3) }).And.NotContain(AddressOf(2));

        // The next pass takes the other, and the one nobody named stays.
        await Autoscaling().TakeOutNextAsync(tenantId, clusterId, EnrolDay.AddMinutes(3));
        await Autoscaling().TakeOutNextAsync(tenantId, clusterId, EnrolDay.AddMinutes(4));

        (await Stored(clusterId)).Machines.Where(m => m.ProviderId != null).Should().ContainSingle().Which.ProviderId.Should().Be(third);
    }

    [Fact]
    public async Task TakingOut_Waits_WhileTheClusterIsBeingChangedInAnotherWay()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string worker = await AnAnnouncedWorker(clusterId, key, 1);
        await Autoscaling().TakeOutAsync(caller, Group, [worker], EnrolDay);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            await db.BareMetalClusters.Where(b => b.ClusterId == clusterId).ExecuteUpdateAsync(set => set
                .SetProperty(b => b.ChangeInProgress, "restarting 10.0.0.21")
                .SetProperty(b => b.ChangeStartedAt, EnrolDay));
        }

        // Act
        await Autoscaling().TakeOutNextAsync(tenantId, clusterId, EnrolDay.AddMinutes(1));

        // Assert: it keeps its place and nothing was sent to it.
        machines.Asked.Should().NotContain(a => a.Contains("reset"));
        (await StoredMachine(clusterId, AddressOf(1))).RemovalQueuedAt.Should().Be(EnrolDay);
    }

    [Fact]
    public async Task TakingOut_NeverTouchesAMachineNobodyAskedAbout()
    {
        // Arrange: a cluster that scales, where the autoscaler has asked for nothing.
        (Guid clusterId, string key, _) = await AScalingCluster();
        await AnAnnouncedWorker(clusterId, key, 1);

        // Act
        await Autoscaling().TakeOutNextAsync(tenantId, clusterId, EnrolDay.AddMinutes(1));
        await Autoscaling().TakeOutNextAsync(Guid.NewGuid(), clusterId, EnrolDay.AddMinutes(1));

        // Assert
        machines.Asked.Should().NotContain(a => a.Contains("reset"));
        (await Stored(clusterId)).Machines.Should().Contain(m => m.Address == AddressOf(1));
    }

    [Fact]
    public async Task TakingOut_IsRefused_BelowTheSmallestSize_AndNothingIsMarked()
    {
        // Arrange: three workers, at least two must stay.
        (Guid clusterId, string key, string caller) = await AScalingCluster(smallest: 2, largest: 5);
        string first = await AnAnnouncedWorker(clusterId, key, 1);
        string second = await AnAnnouncedWorker(clusterId, key, 2);
        string third = await AnAnnouncedWorker(clusterId, key, 3);

        // Act
        AutoscalerReply<int> two = await Autoscaling().TakeOutAsync(caller, Group, [first, second], EnrolDay);
        AutoscalerReply<int> one = await Autoscaling().TakeOutAsync(caller, Group, [third, third], EnrolDay);
        AutoscalerReply<int> sameAgain = await Autoscaling().TakeOutAsync(caller, Group, [third], EnrolDay);
        AutoscalerReply<int> oneMore = await Autoscaling().TakeOutAsync(caller, Group, [first], EnrolDay);

        // Assert
        two.Kind.Should().Be(AutoscalerReplyKind.Refused);
        two.Message.Should().Be("Taking out 2 of 3 machines would leave fewer than the 2 this cluster must keep.");
        one.Succeeded.Should().BeTrue(one.Message);
        sameAgain.Succeeded.Should().BeTrue("a machine that is on its way out is not counted a second time");
        oneMore.Kind.Should().Be(AutoscalerReplyKind.Refused);

        (await Stored(clusterId)).Machines.Where(m => m.RemovalQueuedAt != null).Should().ContainSingle().Which.ProviderId.Should().Be(third);
    }

    [Fact]
    public async Task TakingOut_NamingNobody_IsRefused()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AnAnnouncedWorker(clusterId, key, 1);

        // Act
        AutoscalerReply<int> nobody = await Autoscaling().TakeOutAsync(caller, Group, ["", ""], EnrolDay);

        // Assert
        nobody.Kind.Should().Be(AutoscalerReplyKind.Refused);
        nobody.Message.Should().Be("No machine was named.");
    }

    [Fact]
    public async Task TakingOut_AMachineThatWasAcceptedAndHasNotCome_TakesTheAcceptanceBack()
    {
        // Arrange: the autoscaler asked for a machine and changed its mind before it came.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string coming = await AMachineThatWaits(clusterId, key, 1);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Succeeded.Should().BeTrue();

        // Act
        AutoscalerReply<int> takenOut = await Autoscaling().TakeOutAsync(caller, Group, [coming], EnrolDay.AddSeconds(5));

        // Assert: it waits on the list as before, and gets nothing when it asks.
        takenOut.Value.Should().Be(1);
        BareMetalWaitingMachine waiting = (await WaitingAt(clusterId)).Single();
        waiting.AcceptedAt.Should().BeNull();
        waiting.AcceptedFromAddress.Should().BeNull();

        EnrolmentAnswer answer = await Enrolment().AnswerAsync(
            key, new MachineAnnouncement("11111111-2222-3333-4444-555555550041", "EK-SERIAL-0041", "52:54:00:09:00:41"), AddressOf(1), EnrolDay.AddSeconds(10));

        answer.Kind.Should().Be(EnrolmentAnswerKind.Wait);
    }

    [Fact]
    public async Task GivingUp_OnMachinesThatDidNotCome_TakesBackTheNewestAcceptances_AndNeverAMachineThatIsHere()
    {
        // Arrange: one worker, and two machines accepted a minute apart that have not come.
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        await AnAnnouncedWorker(clusterId, key, 1);
        await AMachineThatWaits(clusterId, key, 2, at: EnrolDay.AddMinutes(-1));
        await AMachineThatWaits(clusterId, key, 2);
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay)).Succeeded.Should().BeTrue();
        await AMachineThatWaits(clusterId, key, 3, at: EnrolDay.AddMinutes(1));
        (await Autoscaling().GrowAsync(caller, Group, 1, EnrolDay.AddMinutes(1))).Succeeded.Should().BeTrue();
        DateTime then = EnrolDay.AddMinutes(2);

        // Act
        AutoscalerReply<int> tooMany = await Autoscaling().GiveUpOnAsync(caller, Group, 3, then);
        AutoscalerReply<int> none = await Autoscaling().GiveUpOnAsync(caller, Group, 0, then);
        AutoscalerReply<int> one = await Autoscaling().GiveUpOnAsync(caller, Group, 1, then);

        // Assert
        tooMany.Kind.Should().Be(AutoscalerReplyKind.Refused);
        tooMany.Message.Should().Be("2 machines are on their way and have not come yet; that is how many can be given up on, and 3 was asked.");
        none.Kind.Should().Be(AutoscalerReplyKind.Refused);
        one.Value.Should().Be(1);

        List<BareMetalWaitingMachine> waiting = await WaitingAt(clusterId);
        waiting.Single(w => w.Address == AddressOf(3)).AcceptedAt.Should().BeNull("it was accepted last");
        waiting.Single(w => w.Address == AddressOf(2)).AcceptedAt.Should().NotBeNull();
        (await StoredMachine(clusterId, AddressOf(1))).RemovalQueuedAt.Should().BeNull();
        (await Autoscaling().TargetSizeAsync(caller, Group, then)).Value.Should().Be(2);
    }

    [Fact]
    public async Task TheBackgroundPass_TakesOutAMachineItsAutoscalerAskedToBeRidOf()
    {
        // Arrange
        (Guid clusterId, string key, string caller) = await AScalingCluster();
        string worker = await AnAnnouncedWorker(clusterId, key, 1);
        await AnAnnouncedWorker(clusterId, key, 2);
        await Autoscaling().TakeOutAsync(caller, Group, [worker], EnrolDay);

        // Act
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(1));

        // Assert
        machines.Asked.Where(a => a.Contains("reset")).Should().ContainSingle().Which.Should().Contain(AddressOf(1));
        (await Stored(clusterId)).Machines.Should().NotContain(m => m.Address == AddressOf(1)).And.Contain(m => m.Address == AddressOf(2));
    }

    // ──────── Over the wire, the way an autoscaler calls ────────

    /// <summary>Settings for a listener on a free port of this machine, with a certificate for "localhost" in two files.</summary>
    private static AutoscalerSettings AListenersSettings()
    {
        int port;

        using (TcpListener probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        string folder = Directory.CreateTempSubdirectory("entkube-autoscaler-test-").FullName;

        AutoscalerSettings settings = new AutoscalerSettings
        {
            Port = port,
            Address = $"localhost:{port}",
            CertificatePath = Path.Combine(folder, "tls.crt"),
            KeyPath = Path.Combine(folder, "tls.key"),
        };

        WriteAListenersCertificate(settings);
        return settings;
    }

    /// <summary>Write a new certificate for "localhost" where the settings say; returns its fingerprint.</summary>
    private static string WriteAListenersCertificate(AutoscalerSettings settings)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        SubjectAlternativeNameBuilder names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());

        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllText(settings.KeyPath!, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(settings.CertificatePath!, certificate.ExportCertificatePem());
        return AutoscalingRules.FingerprintOf(certificate);
    }

    /// <summary>The certificate and key a person would find in what turning autoscaling on showed them.</summary>
    private static X509Certificate2 TheCertificateIn(string instructions)
    {
        string Part(string from, string to)
        {
            int start = instructions.IndexOf(from, StringComparison.Ordinal);
            int end = instructions.IndexOf(to, start, StringComparison.Ordinal);
            return string.Join("\n", instructions[start..end].Split('\n').Skip(1).Select(line => line.Trim()));
        }

        return X509Certificate2.CreateFromPem(Part("  tls.crt: |", "  tls.key: |"), Part("  tls.key: |", "# -----"));
    }

    /// <summary>What the listener said its work was, once for each call it answered.</summary>
    private readonly List<string> listenerDeclared = [];

    private async Task<AutoscalerListener> AListener()
    {
        ServiceCollection services = new ServiceCollection();
        services.AddScoped(_ => Autoscaling());

        // Nobody is signed in when an autoscaler calls, so the listener says what the work
        // is before it does any. What it said is written down here.

        Mock<EntKube.Web.Services.ClusterChanges.IClusterChangeGate> gate = new Mock<EntKube.Web.Services.ClusterChanges.IClusterChangeGate>();

        gate.Setup(g => g.DeclareUnattended(It.IsAny<string>()))
            .Callback<string>(listenerDeclared.Add)
            .Returns(Mock.Of<IDisposable>());

        services.AddScoped(_ => gate.Object);

        AutoscalerListener listener = new AutoscalerListener(services.BuildServiceProvider(), autoscalerSettings, NullLoggerFactory.Instance);
        await listener.StartAsync(CancellationToken.None);
        return listener;
    }

    /// <summary>Somebody who calls the listener, showing this certificate or none. What the listener showed them is written down.</summary>
    private CloudProvider.CloudProviderClient ACaller(X509Certificate2? shows, List<string>? listenerShowed = null)
    {
        SocketsHttpHandler connection = new SocketsHttpHandler();

        connection.SslOptions.RemoteCertificateValidationCallback = (_, shown, _, _) =>
        {
            listenerShowed?.Add(Convert.ToHexStringLower(SHA256.HashData(shown!.GetRawCertData())));
            return true;
        };

        if (shows is not null)
        {
            connection.SslOptions.ClientCertificates = [shows];
        }

        GrpcChannel channel = GrpcChannel.ForAddress($"https://localhost:{autoscalerSettings.Port}", new GrpcChannelOptions { HttpHandler = connection });
        return new CloudProvider.CloudProviderClient(channel);
    }

    private static async Task<RpcException> Refusal<T>(AsyncUnaryCall<T> call)
    {
        Func<Task> calling = async () => await call;
        return (await calling.Should().ThrowAsync<RpcException>()).Which;
    }

    [Fact]
    public async Task OverTheWire_AnAutoscalerWithItsClustersCertificate_SeesItsGroupAndChangesIt()
    {
        // Arrange: a listener, a cluster with one worker and one that leaves, and two machines waiting.
        autoscalerSettings = AListenersSettings();
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 0, 5, DateTime.UtcNow);
        string caller = (await Stored(clusterId)).AutoscalerCertificateFingerprint!;

        string worker = await AnAnnouncedWorker(clusterId, key, 1);
        string leaving = await AnAnnouncedWorker(clusterId, key, 2);
        await Autoscaling().TakeOutAsync(caller, Group, [leaving], DateTime.UtcNow);

        // The machines that wait asked just now by the real clock, which is the one the listener reads.
        await AMachineThatWaits(clusterId, key, 3, at: DateTime.UtcNow);
        await AMachineThatWaits(clusterId, key, 4, at: DateTime.UtcNow);

        AutoscalerListener listener = await AListener();

        try
        {
            using X509Certificate2 itsCertificate = TheCertificateIn(on.Instructions!);
            CloudProvider.CloudProviderClient autoscaler = ACaller(itsCertificate);

            // Act and assert: the group, as the autoscaler reads it.
            NodeGroup group = (await autoscaler.NodeGroupsAsync(new NodeGroupsRequest())).NodeGroups.Single();
            (group.Id, group.MinSize, group.MaxSize).Should().Be((Group, 0, 3));
            group.Debug.Should().StartWith("1 workers that announced themselves, 2 more waiting");

            // Whose a node is: by the name it carries, and nobody's when it carries none.
            NodeGroup ofTheWorker = (await autoscaler.NodeGroupForNodeAsync(new NodeGroupForNodeRequest { Node = new ExternalGrpcNode { Name = "talos-1", ProviderID = worker } })).NodeGroup;
            (ofTheWorker.Id, ofTheWorker.MinSize, ofTheWorker.MaxSize).Should().Be((Group, 0, 3));
            (await autoscaler.NodeGroupForNodeAsync(new NodeGroupForNodeRequest { Node = new ExternalGrpcNode { Name = "talos-cp-1" } })).NodeGroup.Id.Should().Be("");

            (await autoscaler.NodeGroupTargetSizeAsync(new NodeGroupTargetSizeRequest { Id = Group })).TargetSize.Should().Be(1);

            (await autoscaler.NodeGroupNodesAsync(new NodeGroupNodesRequest { Id = Group })).Instances
                .Select(i => (i.Id, i.Status.InstanceState))
                .Should().BeEquivalentTo(new (string, InstanceStatus.Types.InstanceState)[]
                {
                    (worker, InstanceStatus.Types.InstanceState.InstanceRunning),
                    (leaving, InstanceStatus.Types.InstanceState.InstanceDeleting),
                });

            // Growing by two accepts the two that wait, and they show as being on their way.
            await autoscaler.NodeGroupIncreaseSizeAsync(new NodeGroupIncreaseSizeRequest { Id = Group, Delta = 2 });
            (await WaitingAt(clusterId)).Count(w => w.AcceptedAt != null).Should().Be(2);

            (await autoscaler.NodeGroupNodesAsync(new NodeGroupNodesRequest { Id = Group })).Instances
                .Count(i => i.Status.InstanceState == InstanceStatus.Types.InstanceState.InstanceCreating).Should().Be(2);

            // Giving up on one of them is said as "by minus one".
            await autoscaler.NodeGroupDecreaseTargetSizeAsync(new NodeGroupDecreaseTargetSizeRequest { Id = Group, Delta = -1 });
            (await WaitingAt(clusterId)).Count(w => w.AcceptedAt != null).Should().Be(1);

            // Taking the worker out marks it by the name its node carries.
            NodeGroupDeleteNodesRequest takeOut = new NodeGroupDeleteNodesRequest { Id = Group };
            takeOut.Nodes.Add(new ExternalGrpcNode { Name = "talos-1", ProviderID = worker });
            await autoscaler.NodeGroupDeleteNodesAsync(takeOut);
            (await StoredMachine(clusterId, AddressOf(1))).RemovalQueuedAt.Should().NotBeNull();

            // Every one of those calls was answered as work that nobody is signed in for.
            listenerDeclared.Should().NotBeEmpty().And.OnlyContain(said => said == "bare-metal-autoscaler");

            // What is asked at every pass and has nothing to do is answered.
            await autoscaler.RefreshAsync(new RefreshRequest());
            await autoscaler.CleanupAsync(new CleanupRequest());
            (await autoscaler.GPULabelAsync(new GPULabelRequest())).Label.Should().Be("");
            (await autoscaler.GetAvailableGPUTypesAsync(new GetAvailableGPUTypesRequest())).GpuTypes.Should().BeEmpty();

            // What the interface marks as optional is left unanswered, in the interface's word for that.
            (await Refusal(autoscaler.NodeGroupTemplateNodeInfoAsync(new NodeGroupTemplateNodeInfoRequest { Id = Group }))).StatusCode.Should().Be(StatusCode.Unimplemented);

            // What cannot be done is said with the reason, and a group that does not exist is not found.
            RpcException tooMany = await Refusal(autoscaler.NodeGroupIncreaseSizeAsync(new NodeGroupIncreaseSizeRequest { Id = Group, Delta = 9 }));
            tooMany.StatusCode.Should().Be(StatusCode.FailedPrecondition);
            tooMany.Status.Detail.Should().Contain("would be above the 5 this cluster may have");

            (await Refusal(autoscaler.NodeGroupTargetSizeAsync(new NodeGroupTargetSizeRequest { Id = "other" }))).StatusCode.Should().Be(StatusCode.NotFound);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OverTheWire_AStranger_IsTurnedAwayAtEveryCall_AndNothingChanges()
    {
        // Arrange: a cluster that scales, and a caller with a certificate of their own making.
        autoscalerSettings = AListenersSettings();
        (Guid clusterId, string key, _) = await AScalingCluster();
        string worker = await AnAnnouncedWorker(clusterId, key, 1);
        await AMachineThatWaits(clusterId, key, 2, at: DateTime.UtcNow);
        AutoscalerListener listener = await AListener();

        try
        {
            (string certificatePem, string keyPem, _) = AutoscalingRules.NewCertificate("somebody else", DateTime.UtcNow);
            using X509Certificate2 theirs = X509Certificate2.CreateFromPem(certificatePem, keyPem);
            CloudProvider.CloudProviderClient stranger = ACaller(theirs);

            NodeGroupDeleteNodesRequest takeOut = new NodeGroupDeleteNodesRequest { Id = Group };
            takeOut.Nodes.Add(new ExternalGrpcNode { ProviderID = worker });

            // Act
            List<RpcException> answers =
            [
                await Refusal(stranger.NodeGroupsAsync(new NodeGroupsRequest())),
                await Refusal(stranger.NodeGroupForNodeAsync(new NodeGroupForNodeRequest { Node = new ExternalGrpcNode { ProviderID = worker } })),
                await Refusal(stranger.NodeGroupTargetSizeAsync(new NodeGroupTargetSizeRequest { Id = Group })),
                await Refusal(stranger.NodeGroupNodesAsync(new NodeGroupNodesRequest { Id = Group })),
                await Refusal(stranger.NodeGroupIncreaseSizeAsync(new NodeGroupIncreaseSizeRequest { Id = Group, Delta = 1 })),
                await Refusal(stranger.NodeGroupDeleteNodesAsync(takeOut)),
                await Refusal(stranger.NodeGroupDecreaseTargetSizeAsync(new NodeGroupDecreaseTargetSizeRequest { Id = Group, Delta = -1 })),
                await Refusal(stranger.RefreshAsync(new RefreshRequest())),
                await Refusal(stranger.CleanupAsync(new CleanupRequest())),
                await Refusal(stranger.GPULabelAsync(new GPULabelRequest())),
                await Refusal(stranger.GetAvailableGPUTypesAsync(new GetAvailableGPUTypesRequest())),
            ];

            // Assert
            answers.Should().OnlyContain(a => a.StatusCode == StatusCode.Unauthenticated);
            (await WaitingAt(clusterId)).Should().OnlyContain(w => w.AcceptedAt == null);
            (await StoredMachine(clusterId, AddressOf(1))).RemovalQueuedAt.Should().BeNull();
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OverTheWire_ACallerWhoShowsNoCertificate_DoesNotGetAsFarAsAsking()
    {
        // Arrange
        autoscalerSettings = AListenersSettings();
        await AScalingCluster();
        AutoscalerListener listener = await AListener();

        try
        {
            // Act
            RpcException answer = await Refusal(ACaller(shows: null).NodeGroupsAsync(new NodeGroupsRequest()));

            // Assert: the connection itself is refused, so there is no answer from the provider at all.
            answer.StatusCode.Should().NotBe(StatusCode.OK).And.NotBe(StatusCode.Unauthenticated);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OverTheWire_ARenewedCertificateOfEntKubes_IsShownWithoutARestart()
    {
        // Arrange
        autoscalerSettings = AListenersSettings();
        (Guid clusterId, _, _) = await AScalingCluster();
        AutoscalingTurnedOn on = await Autoscaling().TurnOnAsync(tenantId, clusterId, 0, 5, DateTime.UtcNow);
        using X509Certificate2 itsCertificate = TheCertificateIn(on.Instructions!);
        AutoscalerListener listener = await AListener();

        try
        {
            List<string> before = [];
            await ACaller(itsCertificate, before).NodeGroupsAsync(new NodeGroupsRequest());

            // Act: whoever renews certificates writes new files.
            string renewed = WriteAListenersCertificate(autoscalerSettings);
            File.SetLastWriteTimeUtc(autoscalerSettings.CertificatePath!, DateTime.UtcNow.AddMinutes(1));

            List<string> after = [];
            await ACaller(itsCertificate, after).NodeGroupsAsync(new NodeGroupsRequest());

            // Assert
            before.Should().NotBeEmpty().And.NotContain(renewed);
            after.Should().NotBeEmpty().And.OnlyContain(shown => shown == renewed);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheListener_DoesNotListen_WhenEntKubesCertificateCannotBeRead_AndEntKubeStartsAllTheSame()
    {
        // Arrange
        autoscalerSettings = AListenersSettings();
        File.Delete(autoscalerSettings.CertificatePath!);

        // Act
        AutoscalerListener listener = await AListener();

        // Assert
        using TcpClient knock = new TcpClient();
        Func<Task> knocking = async () => await knock.ConnectAsync(IPAddress.Loopback, autoscalerSettings.Port);
        await knocking.Should().ThrowAsync<SocketException>();
        await listener.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheListener_DoesNotListen_WhenNoPortIsConfigured()
    {
        // Arrange
        int port = AListenersSettings().Port;
        autoscalerSettings = AListenersSettings();
        autoscalerSettings.Port = 0;

        // Act
        AutoscalerListener listener = await AListener();

        // Assert: nothing was started, here or on any port it might have guessed.
        using TcpClient knock = new TcpClient();
        Func<Task> knocking = async () => await knock.ConnectAsync(IPAddress.Loopback, port);
        await knocking.Should().ThrowAsync<SocketException>();
        await listener.StopAsync(CancellationToken.None);
    }
}
