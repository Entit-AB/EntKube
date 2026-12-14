using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>What a machine says about itself when it asks for its configuration. None of it is proof.</summary>
public sealed record MachineAnnouncement(string? Uuid, string? Serial, string? Mac);

public enum EnrolmentAnswerKind
{
    /// <summary>The key is nobody's, or the machine cannot say who it is. Answered like an address that does not exist.</summary>
    Unknown,

    /// <summary>Nothing for this machine yet. It asks again by itself, about once a minute.</summary>
    Wait,

    /// <summary>The machine was accepted and this is its configuration. Given once.</summary>
    Configuration,
}

/// <summary>What EntKube answers a machine that asks for its configuration.</summary>
public sealed record EnrolmentAnswer(EnrolmentAnswerKind Kind, string? Configuration = null)
{
    public static EnrolmentAnswer Unknown { get; } = new EnrolmentAnswer(EnrolmentAnswerKind.Unknown);

    public static EnrolmentAnswer Wait { get; } = new EnrolmentAnswer(EnrolmentAnswerKind.Wait);
}

/// <summary>
/// What is done when a machine that announced itself has become a member. EntKube uses it to
/// install the load balancer and the volumes that were chosen with the cluster, which wait
/// for the first machine that can run them.
/// </summary>
public delegate Task MachineJoined(Guid tenantId, Guid clusterId, CancellationToken ct);

/// <summary>How opening a cluster for enrolment ended, and the key when it was opened. The key is not shown again.</summary>
public sealed record EnrolmentOpened(BareMetalOutcome Outcome, string? Key);

/// <summary>
/// The rules of enrolment at boot that can be told without a cluster: who a machine is, how
/// long things last, and what goes into the image the machines start from.
/// </summary>
public static partial class EnrolmentRules
{
    /// <summary>
    /// A machine that waits asks every second or two when it has just started, and about once
    /// a minute after it has waited a while. One that has been silent this long is off, or has
    /// another address by now.
    /// </summary>
    public static readonly TimeSpan StillThereWithin = TimeSpan.FromMinutes(5);

    /// <summary>How long an acceptance stands. A machine that does not fetch its configuration in that time is not handed one later without a person looking again.</summary>
    public static readonly TimeSpan AcceptanceLasts = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long after the hand-out a machine that asks again, from the same address, is
    /// handed its configuration once more. A machine that has just started asks several
    /// times in its first seconds and throws away the answers to all but the last, so a
    /// configuration handed out in that moment never arrives (seen: handed out, and asked
    /// for again 1.5 seconds later). A machine that has its configuration stops asking.
    /// </summary>
    public static readonly TimeSpan LostCopyMadeGoodWithin = TimeSpan.FromMinutes(2);

    /// <summary>How long a machine is given to install, restart and answer as one of the cluster's.</summary>
    public static readonly TimeSpan ComesUpWithin = TimeSpan.FromMinutes(20);

    /// <summary>A machine that has not asked for this long is taken off the list.</summary>
    public static readonly TimeSpan ForgottenAfter = TimeSpan.FromDays(1);

    /// <summary>The most machines that wait at one cluster. Whoever holds the key could otherwise fill the table.</summary>
    public const int MostWaiting = 100;

    /// <summary>The longest word kept of what a machine says about itself.</summary>
    public const int LongestWord = 64;

    /// <summary>A new key: 32 random bytes, written so that they fit in an address.</summary>
    public static string NewKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>What is kept of a key: enough to recognise it, not enough to use it.</summary>
    public static string FingerprintOf(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>
    /// The line that goes into the image, or onto the kernel's command line, of every machine
    /// that is to announce itself to this cluster. Talos fills in the three names in braces
    /// itself. The hostname is left out on purpose: a new machine has none, and Talos waits
    /// minutes for one before it asks with the placeholder still in the address.
    /// </summary>
    public static string KernelArgument(string entKubeAddress, string key) =>
        $"talos.config={entKubeAddress.TrimEnd('/')}/enrol/{key}?uuid=${{uuid}}&serial=${{serial}}&mac=${{mac}}";

    /// <summary>
    /// What tells one machine from another: its UUID, or its network card's address when the
    /// UUID says nothing. There are boards that report a UUID of all zeros or all f, and a
    /// hundred of those must not be taken for one machine. Null when neither can be used.
    /// </summary>
    public static string? IdentityOf(MachineAnnouncement machine)
    {
        string? uuid = Tidy(machine.Uuid)?.ToLowerInvariant();

        if (uuid is not null && Guid.TryParseExact(uuid, "D", out Guid parsed) && parsed != Guid.Empty && uuid.Any(c => c != 'f' && c != '-'))
        {
            return uuid;
        }

        string? mac = Tidy(machine.Mac)?.ToLowerInvariant();

        return mac is not null && NetworkCard().IsMatch(mac) ? mac : null;
    }

    /// <summary>
    /// One word of what a machine said, made safe to keep and to show: without control
    /// characters, cut to size, and nothing at all when it is empty or still holds a
    /// placeholder that Talos did not fill in.
    /// </summary>
    public static string? Tidy(string? word)
    {
        if (string.IsNullOrWhiteSpace(word) || word.Contains("${", StringComparison.Ordinal))
        {
            return null;
        }

        string clean = new string([.. word.Where(c => !char.IsControl(c))]).Trim();

        if (clean.Length > LongestWord)
        {
            clean = clean[..LongestWord];
        }

        return clean.Length == 0 ? null : clean;
    }

    [GeneratedRegex("^([0-9a-f]{2}:){5}[0-9a-f]{2}$")]
    private static partial Regex NetworkCard();
}

/// <summary>
/// Enrolment at boot, for Talos workers.
///
/// A machine that starts from an image with EntKube's address in it asks that address for its
/// configuration, and says its UUID, serial number and network card. It cannot be handed a
/// configuration the way a machine added by address is: a machine started like this takes one
/// only from the address it asks, and refuses everything else until then. So EntKube answers
/// "nothing yet" and writes the machine down as waiting. A person looks at the list, compares
/// with the label on the machine, and accepts it. The next time the machine asks, from the
/// address it was seen at, it is handed the worker configuration, once, and from then on it
/// is followed like any machine that is joining.
///
/// Control planes are not enrolled this way. A control plane takes a seat in etcd, which has
/// rules and a snapshot of its own, and is added by its address as before.
/// </summary>
public class TalosEnrolment(
    IDbContextFactory<FleetDbContext> dbFactory,
    TalosClusterService talos,
    MachineJoined whenAMachineHasJoined,
    ILogger<TalosEnrolment> logger)
{
    private readonly BareMetalRecords records = new BareMetalRecords(dbFactory);

    // ──────── Opening and closing ────────

    /// <summary>
    /// A person wants machines to be able to announce themselves to this cluster. We make a
    /// key, keep its fingerprint, and give the key back once. Opening again makes a new key,
    /// and every image that carries the old one stops working.
    /// </summary>
    public async Task<EnrolmentOpened> OpenAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return new EnrolmentOpened(BareMetalOutcome.Refused("Bare-metal cluster not found."), null);
        }

        if (cluster.Base != BareMetalBase.Talos)
        {
            // A general-purpose Linux does not ask anybody for a configuration when it starts.

            return new EnrolmentOpened(
                BareMetalOutcome.Refused("Machines announce themselves at boot only when they run Talos. Add the machines of this cluster by their address.", clusterId),
                null);
        }

        string key = EnrolmentRules.NewKey();
        string fingerprint = EnrolmentRules.FingerprintOf(key);

        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalClusters
            .Where(b => b.Id == cluster.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.EnrolmentKeyFingerprint, fingerprint), ct);

        return new EnrolmentOpened(
            BareMetalOutcome.Done("Machines that start with the line below can now announce themselves. The line is shown this once; it holds the key.", clusterId),
            key);
    }

    /// <summary>
    /// A person no longer wants machines to announce themselves. The key stops working and
    /// the machines that waited are forgotten. A machine that was already handed its
    /// configuration is on its way in and is followed to the end.
    /// </summary>
    public async Task<BareMetalOutcome> CloseAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalClusters
            .Where(b => b.Id == cluster.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.EnrolmentKeyFingerprint, (string?)null), ct);

        await db.BareMetalWaitingMachines
            .Where(w => w.BareMetalClusterId == cluster.Id && w.HandedOutAt == null)
            .ExecuteDeleteAsync(ct);

        return BareMetalOutcome.Done("Machines can no longer announce themselves to this cluster. Images that carry the old key get no answer.", clusterId);
    }

    /// <summary>The machines that have announced themselves to this cluster, the one that asked most recently first.</summary>
    public async Task<IReadOnlyList<BareMetalWaitingMachine>> ListAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return [];
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        return await db.BareMetalWaitingMachines
            .AsNoTracking()
            .Where(w => w.BareMetalClusterId == cluster.Id)
            .OrderByDescending(w => w.LastAskedAt)
            .ToListAsync(ct);
    }

    // ──────── A machine asks ────────

    /// <summary>
    /// A machine asks for its configuration. Whoever asks is not signed in: all they have is
    /// the key in the address, and what they say about themselves. So the key decides which
    /// cluster this is about, and nothing is given out that a person has not released.
    /// </summary>
    /// <param name="fromAddress">The address the question came from, as EntKube saw it.</param>
    public async Task<EnrolmentAnswer> AnswerAsync(
        string key, MachineAnnouncement machine, string fromAddress, DateTime now, CancellationToken ct = default)
    {
        // Which cluster gave this key out? A cluster that never opened has no fingerprint,
        // and an empty key must not be read as "the same as nothing".

        if (string.IsNullOrWhiteSpace(key))
        {
            return EnrolmentAnswer.Unknown;
        }

        string fingerprint = EnrolmentRules.FingerprintOf(key);
        string? identity = EnrolmentRules.IdentityOf(machine);
        string? address = EnrolmentRules.Tidy(fromAddress);

        BareMetalCluster? cluster;
        BareMetalWaitingMachine? waiting;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            cluster = await db.BareMetalClusters
                .Include(b => b.Machines)
                .FirstOrDefaultAsync(b => b.EnrolmentKeyFingerprint == fingerprint && b.Base == BareMetalBase.Talos, ct);

            if (cluster is null || identity is null || address is null)
            {
                return EnrolmentAnswer.Unknown;
            }

            // Is this a machine we have seen? If not, it is written down, unless the list is full.

            waiting = await db.BareMetalWaitingMachines
                .FirstOrDefaultAsync(w => w.BareMetalClusterId == cluster.Id && w.Identity == identity, ct);

            if (waiting is null)
            {
                int alreadyWaiting = await db.BareMetalWaitingMachines.CountAsync(w => w.BareMetalClusterId == cluster.Id, ct);

                if (alreadyWaiting >= EnrolmentRules.MostWaiting)
                {
                    return EnrolmentAnswer.Wait;
                }

                waiting = new BareMetalWaitingMachine
                {
                    Id = Guid.NewGuid(),
                    BareMetalClusterId = cluster.Id,
                    Identity = identity,
                    Address = address,
                    FirstAskedAt = now,
                };

                db.BareMetalWaitingMachines.Add(waiting);
            }

            waiting.LastAskedAt = now;
            waiting.Uuid = EnrolmentRules.Tidy(machine.Uuid);
            waiting.Serial = EnrolmentRules.Tidy(machine.Serial);
            waiting.Mac = EnrolmentRules.Tidy(machine.Mac);

            if (waiting.HandedOutAt is not null)
            {
                await db.SaveChangesAsync(ct);

                // It has had its configuration, and still it asks. In the first minutes, from
                // the address it was accepted at, that means the copy did not arrive, and it
                // is handed another.

                bool theCopyMayBeLost =
                    waiting.AcceptedFromAddress == address
                    && now - waiting.HandedOutAt.Value <= EnrolmentRules.LostCopyMadeGoodWithin;

                if (theCopyMayBeLost)
                {
                    return await HandOutAgainAsync(cluster, waiting, address, ct);
                }

                // Later than that, or from elsewhere: the machine after an install that
                // failed, or somebody who learned its name. Neither gets another copy.

                return EnrolmentAnswer.Wait;
            }

            waiting.Address = address;

            // An acceptance does not stand for ever: a machine that was switched off and comes
            // back tomorrow is looked at by a person again.

            if (waiting.AcceptedAt is not null && now - waiting.AcceptedAt.Value > EnrolmentRules.AcceptanceLasts)
            {
                waiting.AcceptedAt = null;
                waiting.AcceptedFromAddress = null;
            }

            await db.SaveChangesAsync(ct);
        }

        // Nobody has accepted it, or the question comes from another address than the one
        // the person saw when they accepted it: nothing yet.

        if (waiting.AcceptedAt is null || waiting.AcceptedFromAddress != address)
        {
            return EnrolmentAnswer.Wait;
        }

        return await HandOutAsync(cluster, waiting, address, now, ct);
    }

    /// <summary>
    /// Hand an accepted machine its configuration. It is handed out once, so the hand-out is
    /// claimed first, in one statement: of two questions that arrive together only one goes
    /// on. If the configuration then cannot be produced, the claim is given back and the
    /// machine gets it the next time it asks.
    /// </summary>
    private async Task<EnrolmentAnswer> HandOutAsync(
        BareMetalCluster cluster, BareMetalWaitingMachine waiting, string address, DateTime now, CancellationToken ct)
    {
        if (cluster.Machines.Any(m => m.Address == address))
        {
            // Between the acceptance and now, a machine was added at this address by hand.

            return EnrolmentAnswer.Wait;
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        int claimed = await db.BareMetalWaitingMachines
            .Where(w => w.Id == waiting.Id && w.HandedOutAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(w => w.HandedOutAt, now), ct);

        if (claimed == 0)
        {
            return EnrolmentAnswer.Wait;
        }

        try
        {
            // The cluster was found by the key, and it is its own tenant's secrets that the
            // configuration is made from: the Talos service looks the cluster up again under
            // that tenant before it reads anything from the vault.

            // The machine's node is to carry a name the cluster's autoscaler can tell it by,
            // whether or not the cluster scales by itself today: a node's name of that kind
            // is written once, when the node registers.

            string providerId = AutoscalingRules.ProviderIdOf(waiting.Id);
            string configuration = await talos.WorkerConfigurationAsync(cluster.TenantId, cluster.ClusterId, providerId, ct);
            Guid machineId = await records.RememberMachineAsync(cluster.Id, address, BareMetalMachineRole.Worker, fingerprint: null, ct, providerId);

            await db.BareMetalWaitingMachines
                .Where(w => w.Id == waiting.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.MachineId, machineId), ct);

            logger.LogInformation(
                "Handed the worker configuration of bare-metal cluster {ClusterId} to the machine at {Address} that announced itself as {Identity}",
                cluster.ClusterId, address, waiting.Identity);

            return new EnrolmentAnswer(EnrolmentAnswerKind.Configuration, configuration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The configuration for the machine at {Address} could not be produced for bare-metal cluster {ClusterId}", address, cluster.ClusterId);

            await db.BareMetalWaitingMachines
                .Where(w => w.Id == waiting.Id && w.MachineId == null)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.HandedOutAt, (DateTime?)null), ct);

            return EnrolmentAnswer.Wait;
        }
    }

    /// <summary>
    /// The machine asked again right after it was handed its configuration. It gets the same
    /// configuration once more, as long as it is still on its way into the cluster: a person
    /// who removed it meanwhile has taken the acceptance back with it.
    /// </summary>
    private async Task<EnrolmentAnswer> HandOutAgainAsync(
        BareMetalCluster cluster, BareMetalWaitingMachine waiting, string address, CancellationToken ct)
    {
        bool stillOnItsWayIn = cluster.Machines.Any(m => m.Id == waiting.MachineId && m.State == BareMetalMachineState.Joining);

        if (!stillOnItsWayIn)
        {
            return EnrolmentAnswer.Wait;
        }

        try
        {
            // The same name for the node as in the first copy, so that the autoscaler
            // recognises the machine whichever copy it installed.

            string configuration = await talos.WorkerConfigurationAsync(cluster.TenantId, cluster.ClusterId, AutoscalingRules.ProviderIdOf(waiting.Id), ct);

            logger.LogInformation(
                "Handed the worker configuration of bare-metal cluster {ClusterId} to the machine at {Address} once more: it asked again right after the first copy",
                cluster.ClusterId, address);

            return new EnrolmentAnswer(EnrolmentAnswerKind.Configuration, configuration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The configuration for the machine at {Address} could not be produced again for bare-metal cluster {ClusterId}", address, cluster.ClusterId);

            return EnrolmentAnswer.Wait;
        }
    }

    // ──────── A person decides ────────

    /// <summary>
    /// A person has compared the machine on the list with the one in the rack and accepts it
    /// as a worker. Nothing is sent to the machine: it is handed its configuration the next
    /// time it asks, from the address it was seen at when it was accepted.
    /// </summary>
    public async Task<BareMetalOutcome> AcceptAsync(Guid tenantId, Guid clusterId, Guid waitingMachineId, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        BareMetalWaitingMachine? waiting = await db.BareMetalWaitingMachines
            .FirstOrDefaultAsync(w => w.Id == waitingMachineId && w.BareMetalClusterId == cluster.Id && w.HandedOutAt == null, ct);

        if (waiting is null)
        {
            return BareMetalOutcome.Refused("That machine is no longer waiting at this cluster.", clusterId);
        }

        // Is it still there? It asks about once a minute while it waits.

        TimeSpan silentFor = now - waiting.LastAskedAt;

        if (silentFor > EnrolmentRules.StillThereWithin)
        {
            return BareMetalOutcome.Refused(
                $"The machine at {waiting.Address} has not asked for {(int)silentFor.TotalMinutes} minutes. A machine that waits asks about once a minute, so this one is switched off or has another address by now. Accept it when it is on the list again.",
                clusterId);
        }

        if (cluster.Machines.Any(m => m.Address == waiting.Address))
        {
            return BareMetalOutcome.Refused($"{waiting.Address} is already part of this cluster.", clusterId);
        }

        // The shared API address belongs to whichever control plane holds it at the moment.

        bool isTheSharedAddress = cluster.SharedApiAddress
            && Uri.TryCreate(cluster.Endpoint, UriKind.Absolute, out Uri? api)
            && api.Host == waiting.Address;

        if (isTheSharedAddress)
        {
            return BareMetalOutcome.Refused($"{waiting.Address} is the address the control planes share for the cluster's API. A machine needs an address of its own.", clusterId);
        }

        waiting.AcceptedAt = now;
        waiting.AcceptedFromAddress = waiting.Address;
        await db.SaveChangesAsync(ct);

        return BareMetalOutcome.Done(
            $"The machine at {waiting.Address} is accepted as a worker. It is handed its configuration the next time it asks, which is within seconds for a machine that has just started and within a minute or so for one that has waited a while; then it installs, restarts and joins.",
            clusterId);
    }

    /// <summary>
    /// A person does not want this machine on the list: it is not theirs, or it was accepted
    /// by mistake. The row goes, and an acceptance with it. A machine that is still on asks
    /// again within a minute or so and is then on the list anew, unaccepted.
    /// </summary>
    public async Task<BareMetalOutcome> ForgetAsync(Guid tenantId, Guid clusterId, Guid waitingMachineId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        using FleetDbContext db = dbFactory.CreateDbContext();

        int gone = await db.BareMetalWaitingMachines
            .Where(w => w.Id == waitingMachineId && w.BareMetalClusterId == cluster.Id && w.HandedOutAt == null)
            .ExecuteDeleteAsync(ct);

        return gone == 0
            ? BareMetalOutcome.Refused("That machine is no longer waiting at this cluster.", clusterId)
            : BareMetalOutcome.Done("The machine is off the list. If it is still switched on it will announce itself again.", clusterId);
    }

    // ──────── Afterwards ────────

    /// <summary>
    /// Look after one cluster's list. A machine that was handed its configuration is asked
    /// whether it has come up: when it answers as one of the cluster's it is a member, and
    /// when it has not after twenty minutes it is marked as failed with where to look. A
    /// machine that stopped asking a day ago is taken off the list.
    /// </summary>
    public async Task FollowUpAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await records.LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return;
        }

        List<BareMetalWaitingMachine> list;

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            list = await db.BareMetalWaitingMachines.AsNoTracking().Where(w => w.BareMetalClusterId == cluster.Id).ToListAsync(ct);
        }

        foreach (BareMetalWaitingMachine waiting in list)
        {
            if (waiting.HandedOutAt is null)
            {
                if (now - waiting.LastAskedAt > EnrolmentRules.ForgottenAfter)
                {
                    await TakeOffTheListAsync(waiting.Id, ct);
                }

                continue;
            }

            bool tookTooLong = now - waiting.HandedOutAt.Value > EnrolmentRules.ComesUpWithin;
            BareMetalMachine? machine = cluster.Machines.FirstOrDefault(m => m.Id == waiting.MachineId);

            if (machine is null || machine.State != BareMetalMachineState.Joining)
            {
                // It was removed again, or somebody else settled what became of it. A row whose
                // hand-out was claimed a moment ago and has no machine yet is left for now.

                if (waiting.MachineId is not null || tookTooLong)
                {
                    await TakeOffTheListAsync(waiting.Id, ct);
                }

                continue;
            }

            if (await talos.HasComeUpAsync(tenantId, clusterId, machine.Address, ct))
            {
                await records.SetMachineAsync(machine.Id, BareMetalMachineState.Member, error: null, ct);
                await TakeOffTheListAsync(waiting.Id, ct);
                await TellThatItJoinedAsync(tenantId, clusterId, machine.Address, ct);
                continue;
            }

            if (tookTooLong)
            {
                await records.SetMachineAsync(
                    machine.Id, BareMetalMachineState.Failed,
                    $"{machine.Address} took its configuration but did not come up within {(int)EnrolmentRules.ComesUpWithin.TotalMinutes} minutes. Look at the machine's console for the reason.",
                    ct);

                await TakeOffTheListAsync(waiting.Id, ct);
            }
        }
    }

    /// <summary>
    /// The machine is in. What follows from that (the load balancer and the volumes that
    /// waited for a first worker) is somebody else's work, and its failure is theirs: the
    /// machine has joined whatever happens here.
    /// </summary>
    private async Task TellThatItJoinedAsync(Guid tenantId, Guid clusterId, string address, CancellationToken ct)
    {
        try
        {
            await whenAMachineHasJoined(tenantId, clusterId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "What follows a machine joining could not be done after {Address} joined bare-metal cluster {ClusterId}", address, clusterId);
        }
    }

    private async Task TakeOffTheListAsync(Guid waitingMachineId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalWaitingMachines.Where(w => w.Id == waitingMachineId).ExecuteDeleteAsync(ct);
    }
}
