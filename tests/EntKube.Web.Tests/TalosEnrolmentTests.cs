using System.Net;
using EntKube.Web.Data;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// The rules of enrolment at boot that need no cluster to be told: who a machine is, how
/// long things last, and what is written into the image a machine starts from.
/// </summary>
public class EnrolmentRulesTests
{
    [Theory]
    [InlineData("11111111-2222-3333-4444-555555550031", "52:54:00:09:00:31", "11111111-2222-3333-4444-555555550031")]
    [InlineData(" 11111111-2222-3333-4444-55555555AB31 ", null, "11111111-2222-3333-4444-55555555ab31")]
    [InlineData("00000000-0000-0000-0000-000000000000", "52:54:00:09:00:31", "52:54:00:09:00:31")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff", "52:54:00:09:00:31", "52:54:00:09:00:31")]
    [InlineData("${uuid}", "52:54:00:09:00:31", "52:54:00:09:00:31")]
    [InlineData(null, "52:54:00:09:00:3A", "52:54:00:09:00:3a")]
    [InlineData("", "", null)]
    [InlineData("${uuid}", "${mac}", null)]
    [InlineData("not a uuid", "not a mac", null)]
    public void WhoAMachineIs_IsItsUuid_OrItsNetworkCardWhenTheUuidSaysNothing(string? uuid, string? mac, string? expected)
    {
        // Act
        string? identity = EnrolmentRules.IdentityOf(new MachineAnnouncement(uuid, "EK-1", mac));

        // Assert: boards exist that report a UUID of all zeros or all f; a hundred such
        // machines must not be taken for one.
        identity.Should().Be(expected);
    }

    [Fact]
    public void TheLineForTheImage_AsksForWhatTalosFillsIn_AndNotForTheHostname()
    {
        // Act
        string line = EnrolmentRules.KernelArgument("https://entkube.example.com/", "k3y");

        // Assert: a new machine has no hostname, and Talos waits minutes for one before it
        // asks with the placeholder still in the address.
        line.Should().Be("talos.config=https://entkube.example.com/enrol/k3y?uuid=${uuid}&serial=${serial}&mac=${mac}");
    }

    [Fact]
    public void AKey_IsLongAndNeverTheSameTwice_AndOnlyItsFingerprintIsKept()
    {
        // Act
        string one = EnrolmentRules.NewKey();
        string other = EnrolmentRules.NewKey();

        // Assert
        one.Should().NotBe(other);
        one.Length.Should().BeGreaterThanOrEqualTo(40);
        one.Should().MatchRegex("^[A-Za-z0-9_-]+$", "it is part of an address");
        EnrolmentRules.FingerprintOf(one).Should().NotBe(one).And.HaveLength(64);
        EnrolmentRules.FingerprintOf(one).Should().Be(EnrolmentRules.FingerprintOf(one)).And.NotBe(EnrolmentRules.FingerprintOf(other));

        // It is a SHA-256, which cannot be turned back into the key; not the key written another way.
        EnrolmentRules.FingerprintOf("k3y").Should().Be(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("k3y"u8)));
    }

    [Theory]
    [InlineData("EK\n-1\t", "EK-1")]
    [InlineData("  EK-1  ", "EK-1")]
    [InlineData("${serial}", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void AWordAMachineSays_IsKeptWithoutControlCharacters_AndNotAtAllWhenTalosLeftItUnfilled(string? said, string? kept)
    {
        // Act
        string? tidy = EnrolmentRules.Tidy(said);

        // Assert
        tidy.Should().Be(kept);
    }
}

/// <summary>
/// Enrolment at boot: a Talos machine that starts from an image with EntKube's address in
/// it announces itself, waits until a person accepts it, and is then handed the worker
/// configuration the next time it asks.
/// </summary>
public partial class TalosClusterServiceTests
{
    private static readonly DateTime EnrolDay = PretendMachines.TheDayItWasBuilt.AddDays(30);

    private static readonly MachineAnnouncement NewMachine =
        new MachineAnnouncement("11111111-2222-3333-4444-555555550031", "EK-SERIAL-0031", "52:54:00:09:00:31");

    // Every time a machine that announced itself was said to have joined, and what the one
    // who is told does with it.
    private readonly List<Guid> joinedWasTold = [];
    private Exception? beingToldFails;

    private TalosEnrolment Enrolment() =>
        new TalosEnrolment(testDb.Factory, Build(), ToldThatAMachineJoined, NullLogger<TalosEnrolment>.Instance);

    private Task ToldThatAMachineJoined(Guid tenant, Guid cluster, CancellationToken ct)
    {
        joinedWasTold.Add(cluster);
        return beingToldFails is null ? Task.CompletedTask : Task.FromException(beingToldFails);
    }

    private async Task<string> AnOpenDoor(Guid clusterId)
    {
        EnrolmentOpened opened = await Enrolment().OpenAsync(tenantId, clusterId);
        opened.Outcome.Succeeded.Should().BeTrue(opened.Outcome.Message);
        return opened.Key!;
    }

    private async Task<List<BareMetalWaitingMachine>> WaitingAt(Guid clusterId) =>
        [.. await Enrolment().ListAsync(tenantId, clusterId)];

    /// <summary>A machine that has announced itself from 10.0.0.41 and that a person has accepted.</summary>
    private async Task<(Guid ClusterId, string Key)> AnAcceptedMachine() => await AnAcceptedMachine(EnrolDay);

    /// <summary>
    /// The same, with the machine first asking at <paramref name="askedAt"/> and a person accepting
    /// it half a minute later.
    /// </summary>
    private async Task<(Guid ClusterId, string Key)> AnAcceptedMachine(DateTime askedAt)
    {
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", askedAt);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        BareMetalOutcome accepted = await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, askedAt.AddSeconds(30));
        accepted.Succeeded.Should().BeTrue(accepted.Message);
        machines.Asked.Clear();
        return (clusterId, key);
    }

    // ──────── Opening and closing ────────

    [Fact]
    public async Task OpeningEnrolment_GivesAKeyOnce_AndKeepsOnlyItsFingerprint()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        EnrolmentOpened opened = await Enrolment().OpenAsync(tenantId, clusterId);

        // Assert: whoever reads the database cannot enrol a machine with what is in it.
        opened.Outcome.Succeeded.Should().BeTrue(opened.Outcome.Message);
        opened.Key.Should().NotBeNullOrWhiteSpace();
        BareMetalCluster stored = await Stored(clusterId);
        stored.EnrolmentKeyFingerprint.Should().Be(EnrolmentRules.FingerprintOf(opened.Key!)).And.NotBe(opened.Key);
    }

    [Fact]
    public async Task OpeningEnrolmentAgain_MakesANewKey_AndTheOldOneIsWorthNothing()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string old = await AnOpenDoor(clusterId);

        // Act
        string fresh = await AnOpenDoor(clusterId);

        // Assert
        fresh.Should().NotBe(old);
        (await Enrolment().AnswerAsync(old, NewMachine, "10.0.0.41", EnrolDay)).Kind.Should().Be(EnrolmentAnswerKind.Unknown);
        (await Enrolment().AnswerAsync(fresh, NewMachine, "10.0.0.41", EnrolDay)).Kind.Should().Be(EnrolmentAnswerKind.Wait);
    }

    [Fact]
    public async Task OpeningEnrolment_ForAnotherTenantsCluster_IsRefusedAsIfItDidNotExist()
    {
        // Arrange
        Guid clusterId = await ACluster();

        // Act
        EnrolmentOpened opened = await Enrolment().OpenAsync(Guid.NewGuid(), clusterId);

        // Assert
        opened.Outcome.Succeeded.Should().BeFalse();
        opened.Outcome.Message.Should().Be("Bare-metal cluster not found.");
        opened.Key.Should().BeNull();
        (await Stored(clusterId)).EnrolmentKeyFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task OpeningEnrolment_ForAKubeadmCluster_IsRefused_BecauseOnlyTalosAsksAtBoot()
    {
        // Arrange
        Guid clusterId = await ACluster();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        // Act
        EnrolmentOpened opened = await Enrolment().OpenAsync(tenantId, clusterId);

        // Assert
        opened.Outcome.Succeeded.Should().BeFalse();
        opened.Outcome.Message.Should().Contain("Talos");
        opened.Key.Should().BeNull();
    }

    [Fact]
    public async Task ClosingEnrolment_MakesTheKeyWorthless_AndForgetsWhoWaited()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);

        // Act
        BareMetalOutcome closed = await Enrolment().CloseAsync(tenantId, clusterId);

        // Assert
        closed.Succeeded.Should().BeTrue(closed.Message);
        (await Stored(clusterId)).EnrolmentKeyFingerprint.Should().BeNull();
        (await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay)).Kind.Should().Be(EnrolmentAnswerKind.Unknown);
        (await WaitingAt(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ClosingEnrolment_LeavesAMachineThatWasHandedItsConfiguration_SoThatItIsFollowedToTheEnd()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Act
        await Enrolment().CloseAsync(tenantId, clusterId);
        machines.Running("10.0.0.41");
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(3));

        // Assert
        (await StoredMachine(clusterId, "10.0.0.41")).State.Should().Be(BareMetalMachineState.Member);
    }

    [Fact]
    public async Task ClosingEnrolment_OfAnotherTenantsCluster_ChangesNothing()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        // Act
        BareMetalOutcome closed = await Enrolment().CloseAsync(Guid.NewGuid(), clusterId);

        // Assert
        closed.Succeeded.Should().BeFalse();
        (await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay)).Kind.Should().Be(EnrolmentAnswerKind.Wait);
    }

    // ──────── A machine announces itself ────────

    [Fact]
    public async Task AMachineThatAsksWithTheKey_IsWrittenDownAsWaiting_AndToldToAskAgain()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        // Act
        EnrolmentAnswer answer = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);

        // Assert: nothing of the cluster's is given to a machine nobody has accepted.
        answer.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        answer.Configuration.Should().BeNull();

        BareMetalWaitingMachine waiting = (await WaitingAt(clusterId)).Single();
        waiting.Uuid.Should().Be("11111111-2222-3333-4444-555555550031");
        waiting.Serial.Should().Be("EK-SERIAL-0031");
        waiting.Mac.Should().Be("52:54:00:09:00:31");
        waiting.Address.Should().Be("10.0.0.41");
        waiting.FirstAskedAt.Should().Be(EnrolDay);
        waiting.LastAskedAt.Should().Be(EnrolDay);
        waiting.AcceptedAt.Should().BeNull();
        machines.Asked.Should().BeEmpty("the cluster's configuration is not even produced for it");
    }

    [Fact]
    public async Task AMachineThatAsksAgain_IsTheSameMachine_AndWhenItLastAskedIsKept()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);

        // Act: a minute later, and its address has changed meanwhile.
        await Enrolment().AnswerAsync(key, NewMachine with { Uuid = "11111111-2222-3333-4444-555555550031".ToUpperInvariant() }, "10.0.0.42", EnrolDay.AddMinutes(1));

        // Assert
        BareMetalWaitingMachine waiting = (await WaitingAt(clusterId)).Single();
        waiting.FirstAskedAt.Should().Be(EnrolDay);
        waiting.LastAskedAt.Should().Be(EnrolDay.AddMinutes(1));
        waiting.Address.Should().Be("10.0.0.42");
    }

    [Fact]
    public async Task AnAskWithAKeyNobodyGaveOut_IsUnknown_AndNothingIsWrittenDown()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);

        // Act
        EnrolmentAnswer answer = await Enrolment().AnswerAsync(EnrolmentRules.NewKey(), NewMachine, "10.0.0.41", EnrolDay);
        EnrolmentAnswer empty = await Enrolment().AnswerAsync("", NewMachine, "10.0.0.41", EnrolDay);

        // Assert
        answer.Kind.Should().Be(EnrolmentAnswerKind.Unknown);
        empty.Kind.Should().Be(EnrolmentAnswerKind.Unknown);
        (await WaitingAt(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task AClusterWhoseDoorWasNeverOpened_AnswersNobody()
    {
        // Arrange: no key was ever made, so the fingerprint column is empty. An empty key
        // must not be taken for "the same as nothing".
        Guid clusterId = await ACluster();

        // Act
        EnrolmentAnswer answer = await Enrolment().AnswerAsync("", NewMachine, "10.0.0.41", EnrolDay);

        // Assert
        answer.Kind.Should().Be(EnrolmentAnswerKind.Unknown);
        (await WaitingAt(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task AKeyOfAClusterThatNoLongerRunsTalos_IsUnknown()
    {
        // Arrange: only a Talos machine can be handed a Talos configuration.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).Base = BareMetalBase.Kubeadm;
            await db.SaveChangesAsync();
        }

        // Act
        EnrolmentAnswer answer = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);

        // Assert
        answer.Kind.Should().Be(EnrolmentAnswerKind.Unknown);
    }

    [Fact]
    public async Task AMachineThatCannotSayWhoItIs_IsUnknown()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        // Act
        EnrolmentAnswer answer = await Enrolment().AnswerAsync(key, new MachineAnnouncement(null, "EK-1", null), "10.0.0.41", EnrolDay);

        // Assert
        answer.Kind.Should().Be(EnrolmentAnswerKind.Unknown);
        (await WaitingAt(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task WhatAMachineSaysAboutItself_IsCutToSize_BeforeItIsKept()
    {
        // Arrange: the address is open to anyone who holds the key.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        // Act
        await Enrolment().AnswerAsync(key, NewMachine with { Serial = new string('S', 5000) + "\n<script>" }, "10.0.0.41", EnrolDay);

        // Assert
        BareMetalWaitingMachine waiting = (await WaitingAt(clusterId)).Single();
        waiting.Serial!.Length.Should().BeLessThanOrEqualTo(EnrolmentRules.LongestWord);
        waiting.Serial.Should().NotContain("\n");
    }

    [Fact]
    public async Task NoMoreThanAHundredMachinesWait_AndTheRestAreToldToAskAgainUnrecorded()
    {
        // Arrange: whoever holds the key could otherwise fill the table.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        for (int i = 0; i < EnrolmentRules.MostWaiting; i++)
        {
            await Enrolment().AnswerAsync(key, new MachineAnnouncement(null, null, $"52:54:00:00:{i / 256:x2}:{i % 256:x2}"), "10.0.0.41", EnrolDay);
        }

        // Act
        EnrolmentAnswer oneMore = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);

        // Assert
        oneMore.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        (await WaitingAt(clusterId)).Should().HaveCount(EnrolmentRules.MostWaiting);
    }

    [Fact]
    public async Task TheListOfWaitingMachines_OfAnotherTenantsCluster_IsEmpty()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);

        // Act
        IReadOnlyList<BareMetalWaitingMachine> seen = await Enrolment().ListAsync(Guid.NewGuid(), clusterId);

        // Assert
        seen.Should().BeEmpty();
    }

    // ──────── A person accepts it ────────

    [Fact]
    public async Task AcceptingAMachine_HandsItNothingYet_AndSaysWhenItWillBe()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome accepted = await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay.AddSeconds(30));

        // Assert
        accepted.Succeeded.Should().BeTrue(accepted.Message);
        accepted.Message.Should().Contain("10.0.0.41").And.Contain("the next time it asks");

        BareMetalWaitingMachine waiting = (await WaitingAt(clusterId)).Single();
        waiting.AcceptedAt.Should().Be(EnrolDay.AddSeconds(30));
        waiting.AcceptedFromAddress.Should().Be("10.0.0.41");
        (await Stored(clusterId)).Machines.Should().NotContain(m => m.Address == "10.0.0.41");
    }

    [Fact]
    public async Task AcceptingAMachineThatStoppedAsking_IsRefused_AndSaysSinceWhen()
    {
        // Arrange: it asks about once a minute. Six minutes of silence means it is off, or
        // that it now has another address.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome accepted = await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay.AddMinutes(6));

        // Assert
        accepted.Succeeded.Should().BeFalse();
        accepted.Message.Should().Contain("has not asked").And.Contain("6 minutes");
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().BeNull();
    }

    [Fact]
    public async Task AcceptingAMachine_AtAnAddressTheClusterAlreadyHas_IsRefused()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.21", EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome accepted = await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay);

        // Assert
        accepted.Succeeded.Should().BeFalse();
        accepted.Message.Should().Contain("10.0.0.21 is already part of this cluster");
    }

    [Fact]
    public async Task AcceptingAMachine_AtTheAddressTheControlPlanesShare_IsRefused()
    {
        // Arrange: the cluster's API answers at 10.0.0.10, on whichever control plane holds it.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            (await db.BareMetalClusters.SingleAsync(b => b.ClusterId == clusterId)).SharedApiAddress = true;
            await db.SaveChangesAsync();
        }

        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.10", EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome accepted = await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay);

        // Assert
        accepted.Succeeded.Should().BeFalse();
        accepted.Message.Should().Contain("the control planes share");
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().BeNull();
    }

    [Fact]
    public async Task AcceptingAMachine_AtTheApiAddressOfAClusterThatSharesNothing_IsAllowed()
    {
        // Arrange: where the API address is somebody's own load balancer, it is not EntKube's
        // to say that no machine may sit behind it.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.10", EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome accepted = await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay);

        // Assert
        accepted.Succeeded.Should().BeTrue(accepted.Message);
    }

    [Fact]
    public async Task AcceptingAMachine_ThatAlreadyHasItsConfiguration_IsRefused()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome again = await Enrolment().AcceptAsync(tenantId, clusterId, waitingId, EnrolDay.AddMinutes(1));

        // Assert
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain("no longer waiting");
    }

    [Fact]
    public async Task AcceptingAMachine_ThroughAnotherTenant_IsRefusedAsIfItDidNotExist()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome accepted = await Enrolment().AcceptAsync(Guid.NewGuid(), clusterId, waitingId, EnrolDay);

        // Assert
        accepted.Succeeded.Should().BeFalse();
        accepted.Message.Should().Be("Bare-metal cluster not found.");
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().BeNull();
    }

    [Fact]
    public async Task AcceptingAMachineThatWaitsForAnotherCluster_IsRefused()
    {
        // Arrange: two clusters of one tenant; the machine waits at the first.
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        machines.Waiting("10.0.1.21");
        BareMetalOutcome second = await Build().CreateAsync(tenantId, Request(address: "10.0.1.21") with { Name = "rack-two", Endpoint = "https://10.0.1.10:6443" });
        second.Succeeded.Should().BeTrue(second.Message);

        // Act
        BareMetalOutcome accepted = await Enrolment().AcceptAsync(tenantId, second.ClusterId!.Value, waitingId, EnrolDay);

        // Assert
        accepted.Succeeded.Should().BeFalse();
        accepted.Message.Should().Contain("no longer waiting");
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().BeNull();
    }

    // ──────── It is handed its configuration ────────

    [Fact]
    public async Task AnAcceptedMachine_IsHandedTheWorkerConfiguration_TheNextTimeItAsks_AndBecomesAJoiningMachine()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();

        // Act
        EnrolmentAnswer answer = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Assert
        answer.Kind.Should().Be(EnrolmentAnswerKind.Configuration);
        answer.Configuration.Should().Be(PretendMachines.WorkerConfig);

        BareMetalMachine machine = await StoredMachine(clusterId, "10.0.0.41");
        machine.Role.Should().Be(BareMetalMachineRole.Worker);
        machine.State.Should().Be(BareMetalMachineState.Joining);

        BareMetalWaitingMachine waiting = (await WaitingAt(clusterId)).Single();
        waiting.HandedOutAt.Should().Be(EnrolDay.AddMinutes(1));
        waiting.MachineId.Should().Be(machine.Id);
    }

    [Fact]
    public async Task TheConfiguration_IsHandedOutOnce_AndWhoeverAsksAfterwardsIsToldToWait()
    {
        // Arrange: it holds the cluster's keys. A second asker with the same name, minutes
        // later, is either the machine after a failed install or somebody else; neither gets
        // another copy.
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Act: one second after the two minutes in which a lost copy is made good.
        EnrolmentAnswer again = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(3).AddSeconds(1));

        // Assert
        again.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        again.Configuration.Should().BeNull();
        (await Stored(clusterId)).Machines.Count(m => m.Address == "10.0.0.41").Should().Be(1);
    }

    [Fact]
    public async Task AMachineThatAsksAgainRightAfterTheHandOut_IsHandedItAgain_BecauseTheFirstCopyMayNotHaveArrived()
    {
        // Arrange: a machine that has just started asks several times in its first seconds
        // and throws away the answers to all but the last. A configuration handed out in
        // that moment never arrives, and the machine asks again at once.
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Act: at the very end of the two minutes.
        EnrolmentAnswer again = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(3));

        // Assert: the same configuration, and still one machine on its way in, counted from
        // the first hand-out.
        again.Kind.Should().Be(EnrolmentAnswerKind.Configuration);
        again.Configuration.Should().Be(PretendMachines.WorkerConfig);
        (await Stored(clusterId)).Machines.Count(m => m.Address == "10.0.0.41").Should().Be(1);
        (await WaitingAt(clusterId)).Single().HandedOutAt.Should().Be(EnrolDay.AddMinutes(1));
    }

    [Fact]
    public async Task ASecondCopy_IsNotHandedToAQuestionFromAnotherAddress()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Act: seconds later, in the machine's name, from somewhere else.
        EnrolmentAnswer elsewhere = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.99", EnrolDay.AddMinutes(1).AddSeconds(2));

        // Assert
        elsewhere.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        elsewhere.Configuration.Should().BeNull();
        (await Stored(clusterId)).Machines.Should().NotContain(m => m.Address == "10.0.0.99");
    }

    [Fact]
    public async Task ASecondCopy_IsNotHandedOut_OnceTheMachineWasTakenOutOfTheClusterAgain()
    {
        // Arrange: handed out, and then a person removed the machine that was on its way in.
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            await db.BareMetalMachines.Where(m => m.Address == "10.0.0.41").ExecuteDeleteAsync();
        }

        // Act
        EnrolmentAnswer again = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1).AddSeconds(2));

        // Assert
        again.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        (await Stored(clusterId)).Machines.Should().NotContain(m => m.Address == "10.0.0.41");
    }

    [Fact]
    public async Task AnAcceptedMachine_AskedForFromAnotherAddress_IsToldToWait_AndTheRealOneStillGetsIt()
    {
        // Arrange: the person accepted the machine they saw at 10.0.0.41.
        (Guid clusterId, string key) = await AnAcceptedMachine();

        // Act
        EnrolmentAnswer elsewhere = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.99", EnrolDay.AddMinutes(1));
        EnrolmentAnswer theRealOne = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(2));

        // Assert
        elsewhere.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        elsewhere.Configuration.Should().BeNull();
        theRealOne.Kind.Should().Be(EnrolmentAnswerKind.Configuration);
        (await Stored(clusterId)).Machines.Should().NotContain(m => m.Address == "10.0.0.99");
    }

    [Fact]
    public async Task AnAcceptedMachine_WhoseAddressWasGivenToAnotherMachineMeanwhile_IsToldToWait_AndNothingIsProduced()
    {
        // Arrange: between the acceptance and the next question, somebody added a machine by
        // hand at that very address.
        (Guid clusterId, string key) = await AnAcceptedMachine();
        machines.Waiting("10.0.0.41");
        (await Build().AddMachineAsync(tenantId, clusterId, "10.0.0.41", BareMetalMachineRole.Worker, null)).Succeeded.Should().BeTrue();
        machines.Asked.Clear();

        // Act
        EnrolmentAnswer answer = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Assert
        answer.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        machines.Asked.Should().BeEmpty("the cluster's configuration is not produced for a machine that cannot have it");
        (await WaitingAt(clusterId)).Single().HandedOutAt.Should().BeNull();
    }

    [Fact]
    public async Task AnAcceptance_LastsAQuarterOfAnHour_AndThenThePersonIsAskedAgain()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();

        // Act: the machine was switched off and comes back the next morning.
        EnrolmentAnswer late = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddSeconds(30).AddMinutes(16));

        // Assert
        late.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        BareMetalWaitingMachine waiting = (await WaitingAt(clusterId)).Single();
        waiting.AcceptedAt.Should().BeNull();
        waiting.AcceptedFromAddress.Should().BeNull();
        (await Stored(clusterId)).Machines.Should().NotContain(m => m.Address == "10.0.0.41");
    }

    [Fact]
    public async Task AnAcceptance_StillHoldsJustInsideTheQuarterOfAnHour()
    {
        // Arrange
        (_, string key) = await AnAcceptedMachine();

        // Act
        EnrolmentAnswer inTime = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddSeconds(30).AddMinutes(15));

        // Assert
        inTime.Kind.Should().Be(EnrolmentAnswerKind.Configuration);
    }

    [Fact]
    public async Task WhenTheConfigurationCannotBeProduced_TheMachineIsToldToWait_AndGetsItTheNextTime()
    {
        // Arrange: the cluster's secrets cannot be read at this moment.
        (Guid clusterId, string key) = await AnAcceptedMachine();
        machines.CannotGenerate = true;

        // Act
        EnrolmentAnswer failed = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));
        machines.CannotGenerate = false;
        EnrolmentAnswer next = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(2));

        // Assert: one failure must not use up the one hand-out.
        failed.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        next.Kind.Should().Be(EnrolmentAnswerKind.Configuration);
        (await Stored(clusterId)).Machines.Count(m => m.Address == "10.0.0.41").Should().Be(1);
    }

    [Fact]
    public async Task ForgettingAWaitingMachine_TakesItOffTheList_AndItMayAnnounceItselfAgain()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome forgotten = await Enrolment().ForgetAsync(tenantId, clusterId, waitingId);
        EnrolmentAnswer after = await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Assert: the acceptance went with it.
        forgotten.Succeeded.Should().BeTrue(forgotten.Message);
        after.Kind.Should().Be(EnrolmentAnswerKind.Wait);
        (await WaitingAt(clusterId)).Single().AcceptedAt.Should().BeNull();
    }

    [Fact]
    public async Task ForgettingAMachine_ThatAlreadyHasItsConfiguration_IsRefused_BecauseItIsOnItsWayIn()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome forgotten = await Enrolment().ForgetAsync(tenantId, clusterId, waitingId);

        // Assert: taking it out of the cluster is "remove", on the machine's own row.
        forgotten.Succeeded.Should().BeFalse();
        (await WaitingAt(clusterId)).Should().ContainSingle();
    }

    [Fact]
    public async Task ForgettingAMachineThatWaitsForAnotherCluster_ChangesNothing()
    {
        // Arrange
        (Guid clusterId, _) = await AnAcceptedMachine();
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;
        Guid other = await ASecondTalosCluster();

        // Act
        BareMetalOutcome forgotten = await Enrolment().ForgetAsync(tenantId, other, waitingId);

        // Assert
        forgotten.Succeeded.Should().BeFalse();
        (await WaitingAt(clusterId)).Should().ContainSingle();
    }

    [Fact]
    public async Task ForgettingAWaitingMachine_ThroughAnotherTenant_ChangesNothing()
    {
        // Arrange
        (Guid clusterId, _) = await AnAcceptedMachine();
        Guid waitingId = (await WaitingAt(clusterId)).Single().Id;

        // Act
        BareMetalOutcome forgotten = await Enrolment().ForgetAsync(Guid.NewGuid(), clusterId, waitingId);

        // Assert
        forgotten.Succeeded.Should().BeFalse();
        (await WaitingAt(clusterId)).Should().ContainSingle();
    }

    // ──────── Afterwards ────────

    [Fact]
    public async Task AfterTheHandOut_TheMachineIsAMember_OnceItAnswersAsOneOfTheClusters()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));
        machines.Running("10.0.0.41");

        // Act
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(3));

        // Assert
        (await StoredMachine(clusterId, "10.0.0.41")).State.Should().Be(BareMetalMachineState.Member);
        (await WaitingAt(clusterId)).Should().BeEmpty("it no longer waits for anything");
    }

    [Fact]
    public async Task WhenTheMachineHasJoined_ThatIsSaidOnce_SoThatWhatWaitedForAWorkerCanBeInstalled()
    {
        // Arrange: the load balancer and the volumes chosen with a cluster wait for the first
        // machine that can run them. A worker that came in this way counts like any other.
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Act: once while it installs, once when it is up, once afterwards.
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(2));
        joinedWasTold.Should().BeEmpty("it has not joined yet");
        machines.Running("10.0.0.41");
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(3));
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(4));

        // Assert
        joinedWasTold.Should().Equal(clusterId);
    }

    [Fact]
    public async Task WhenWhatFollowsAJoinFails_TheMachineHasJoinedAllTheSame()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));
        machines.Running("10.0.0.41");
        beingToldFails = new InvalidOperationException("the catalog is not reachable");

        // Act
        Func<Task> followUp = () => Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(3));

        // Assert
        await followUp.Should().NotThrowAsync();
        (await StoredMachine(clusterId, "10.0.0.41")).State.Should().Be(BareMetalMachineState.Member);
        (await WaitingAt(clusterId)).Should().BeEmpty();
    }

    [Fact]
    public async Task AfterTheHandOut_AMachineThatIsStillInstalling_StaysJoining()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Act
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(1).Add(EnrolmentRules.ComesUpWithin));

        // Assert
        (await StoredMachine(clusterId, "10.0.0.41")).State.Should().Be(BareMetalMachineState.Joining);
        (await WaitingAt(clusterId)).Should().ContainSingle();
    }

    [Fact]
    public async Task AfterTheHandOut_AMachineThatAnswersButIsStillStarting_StaysJoining()
    {
        // Arrange: it has installed and restarted, and answers with the cluster's credentials,
        // but not everything on it runs yet.
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));
        machines.StillStarting("10.0.0.41");

        // Act
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(3));

        // Assert
        (await StoredMachine(clusterId, "10.0.0.41")).State.Should().Be(BareMetalMachineState.Joining);
        joinedWasTold.Should().BeEmpty();
    }

    [Fact]
    public async Task AfterTheHandOut_AMachineThatNeverComesUp_IsMarkedFailed_WithWhereToLook()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        // Act
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(1).Add(EnrolmentRules.ComesUpWithin).AddSeconds(1));

        // Assert
        BareMetalMachine machine = await StoredMachine(clusterId, "10.0.0.41");
        machine.State.Should().Be(BareMetalMachineState.Failed);
        machine.LastError.Should().Contain("took its configuration").And.Contain("console");
        (await WaitingAt(clusterId)).Should().BeEmpty();
        joinedWasTold.Should().BeEmpty("a machine that failed has not joined");
    }

    [Fact]
    public async Task AfterTheHandOut_AMachineThatWasRemovedAgain_IsTakenOffTheList_AndNotAskedAnything()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            await db.BareMetalMachines.Where(m => m.Address == "10.0.0.41").ExecuteDeleteAsync();
        }

        machines.Asked.Clear();

        // Act
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddMinutes(2));

        // Assert
        (await WaitingAt(clusterId)).Should().BeEmpty();
        machines.Asked.Should().BeEmpty();
        joinedWasTold.Should().BeEmpty();
    }

    [Fact]
    public async Task AMachineThatStoppedAskingADayAgo_IsTakenOffTheList()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay);
        await Enrolment().AnswerAsync(key, NewMachine with { Uuid = "11111111-2222-3333-4444-555555550032" }, "10.0.0.42", EnrolDay.AddHours(23));

        // Act
        await Enrolment().FollowUpAsync(tenantId, clusterId, EnrolDay.AddDays(1).AddMinutes(1));

        // Assert
        (await WaitingAt(clusterId)).Should().ContainSingle().Which.Address.Should().Be("10.0.0.42");
    }

    [Fact]
    public async Task TheFollowUp_GoesThroughEveryTenantsTalosClusters_AndAsksNothingWhereNothingWasHandedOut()
    {
        // Arrange
        (Guid clusterId, string key) = await AnAcceptedMachine();
        Guid quiet = await ASecondTalosCluster();
        await Enrolment().AnswerAsync(key, NewMachine, "10.0.0.41", EnrolDay.AddMinutes(1));
        machines.Running("10.0.0.41");
        machines.Asked.Clear();

        // Act
        await Pass().RunOnceAsync(EnrolDay.AddMinutes(3));

        // Assert
        (await StoredMachine(clusterId, "10.0.0.41")).State.Should().Be(BareMetalMachineState.Member);
        machines.Asked.Where(a => a.Contains("gen")).Should().ContainSingle("only the cluster with a machine on its way is looked at");
        (await Stored(quiet)).Machines.Should().ContainSingle();
    }

    // ──────── The address the machines ask ────────

    private static DefaultHttpContext ARequestFrom(string? address)
    {
        DefaultHttpContext http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };

        http.Connection.RemoteIpAddress = address is null ? null : IPAddress.Parse(address);
        http.Response.Body = new MemoryStream();
        return http;
    }

    private async Task<(int Status, string Body, DefaultHttpContext Http)> Ask(string key, string? from)
    {
        DefaultHttpContext http = ARequestFrom(from);
        IResult result = await EnrolmentEndpoint.AnswerAsync(key, NewMachine.Uuid, NewMachine.Serial, NewMachine.Mac, http, Enrolment());
        await result.ExecuteAsync(http);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(http.Response.Body).ReadToEndAsync(), http);
    }

    [Fact]
    public async Task TheAddress_AnswersNotFound_ToAKeyNobodyGaveOut()
    {
        // Arrange
        Guid clusterId = await ACluster();
        await AnOpenDoor(clusterId);

        // Act
        (int status, string body, _) = await Ask(EnrolmentRules.NewKey(), "10.0.0.41");

        // Assert
        status.Should().Be(404);
        body.Should().BeEmpty();
    }

    [Fact]
    public async Task TheAddress_AnswersNoContent_ToAMachineThatWaits_AndWritesDownWhereItAskedFrom()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        // Act: as it arrives when EntKube listens on both kinds of address.
        (int status, string body, _) = await Ask(key, "::ffff:10.0.0.41");

        // Assert
        status.Should().Be(204);
        body.Should().BeEmpty();
        (await WaitingAt(clusterId)).Single().Address.Should().Be("10.0.0.41");
    }

    [Fact]
    public async Task TheAddress_HandsAnAcceptedMachineItsConfiguration_AndAsksThatNobodyKeepsACopy()
    {
        // Arrange: accepted a minute ago by the real clock, because the address asks with the real
        // clock and an acceptance lasts fifteen minutes. Accepted on the fixed EnrolDay instead, this
        // passed only until that day's acceptance ran out — 2026-12-31 00:15 UTC — and then the
        // machine was told to wait (204) for good.
        (_, string key) = await AnAcceptedMachine(askedAt: DateTime.UtcNow.AddMinutes(-1));

        // Act
        (int status, string body, DefaultHttpContext http) = await Ask(key, "10.0.0.41");

        // Assert
        status.Should().Be(200);
        body.Should().Be(PretendMachines.WorkerConfig);
        http.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task TheAddress_AnswersNotFound_WhenItCannotTellWhereTheQuestionCameFrom()
    {
        // Arrange
        Guid clusterId = await ACluster();
        string key = await AnOpenDoor(clusterId);

        // Act
        (int status, _, _) = await Ask(key, from: null);

        // Assert
        status.Should().Be(404);
        (await WaitingAt(clusterId)).Should().BeEmpty();
    }

    private async Task<Guid> ASecondTalosCluster()
    {
        machines.Waiting("10.0.1.21");
        BareMetalOutcome second = await Build().CreateAsync(tenantId, Request(address: "10.0.1.21") with { Name = "rack-two", Endpoint = "https://10.0.1.10:6443" });
        second.Succeeded.Should().BeTrue(second.Message);
        return second.ClusterId!.Value;
    }
}
