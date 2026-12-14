using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services.BareMetal;

/// <summary>What a person gives to let EntKube switch a machine on and off.</summary>
/// <param name="Name">What the machine is called, such as the label on it.</param>
/// <param name="Endpoint">Where its management controller answers, such as <c>https://10.0.9.41</c>.</param>
/// <param name="SystemPath">Which of the controller's systems the machine is. Left empty for a controller that has one.</param>
public sealed record NewPowerSwitch(string Name, string Endpoint, string? SystemPath, string User, string Password);

/// <summary>The numbers and names power control is run by.</summary>
public static class PowerRules
{
    /// <summary>No cluster has more controllers than this on its list.</summary>
    public const int MostSwitches = 100;

    /// <summary>
    /// How long a machine that was switched on is given to start and announce itself. A
    /// server spends minutes on its own checks before it starts anything.
    /// </summary>
    public static readonly TimeSpan ComesOnWithin = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a machine that was taken out of the cluster is given to be wiped and start
    /// anew. When it has announced itself again it is switched off at once; when it has not
    /// by then, it is switched off all the same.
    /// </summary>
    public static readonly TimeSpan WipedWithin = TimeSpan.FromMinutes(10);

    /// <summary>For how long EntKube goes on trying to switch off a machine whose controller does not answer.</summary>
    public static readonly TimeSpan GivesUpSwitchingOffAfter = TimeSpan.FromHours(1);

    /// <summary>How old what a controller said may be before it is asked again, for a cluster that scales by itself.</summary>
    public static readonly TimeSpan StateIsFreshFor = TimeSpan.FromMinutes(5);

    /// <summary>How many controllers of one cluster are asked how they are in one pass. They are slow.</summary>
    public const int AskedPerPass = 5;

    /// <summary>
    /// The name a machine goes by towards the autoscaler between the moment it is switched
    /// on and the moment it announces itself. After that it has the name every machine that
    /// announced itself has.
    /// </summary>
    public static string ProviderIdOf(BareMetalPowerSwitch powerSwitch) => $"entkube://switch-{powerSwitch.Id:D}";

    /// <summary>The name its secret has in the vault.</summary>
    public static string SecretNameOf(Guid powerSwitchId) => $"power-switch-{powerSwitchId:N}";

    /// <summary>
    /// The machines of a cluster that are switched off and can be switched on when one more
    /// worker is needed: the controller said "off" and nothing went wrong the last time, the
    /// controller said which machine it is (or the machine could not be recognised when it
    /// announces itself), EntKube is not already in the middle of switching it, it was not
    /// set aside after it failed to come, and it is not a machine of the cluster.
    /// </summary>
    public static IReadOnlyList<BareMetalPowerSwitch> CanBeSwitchedOn(BareMetalCluster cluster) =>
        [.. cluster.PowerSwitches
            .Where(p => p.State == BareMetalPowerState.Off
                && p.LastError is null
                && p.SetAsideAt is null
                && p.MachineUuid is not null
                && p.SwitchedOnForGrowthAt is null
                && p.SwitchOffSince is null
                && cluster.Machines.All(m => m.Id != p.MachineId))
            .OrderBy(p => p.AddedAt)
            .ThenBy(p => p.Id)];

    /// <summary>The machines EntKube switched on for the autoscaler that have not announced themselves yet.</summary>
    public static IReadOnlyList<BareMetalPowerSwitch> ComingOn(BareMetalCluster cluster) =>
        [.. cluster.PowerSwitches.Where(p => p.SwitchedOnForGrowthAt is not null).OrderBy(p => p.SwitchedOnForGrowthAt)];

    /// <summary>Is this machine on the list of those that wait one that EntKube is switching on or off just now?</summary>
    public static bool IsBeingSwitched(BareMetalCluster cluster, BareMetalWaitingMachine waiting) =>
        cluster.PowerSwitches.Any(p =>
            (p.SwitchedOnForGrowthAt is not null || p.SwitchOffSince is not null)
            && RedfishRules.IsTheSameMachine(p.MachineUuid, waiting.Uuid));
}

/// <summary>
/// Switches a cluster's machines on and off through their management controllers.
///
/// A person adds a controller: its address, a user name and a password. EntKube asks it
/// which machine it belongs to and whether that machine is on, writes down the certificate
/// it showed, and keeps the password in the vault. From then on a person can switch the
/// machine on and off from the Machines panel.
///
/// For a cluster that scales by itself it does more. A machine that is switched off counts
/// as one the cluster can grow by. When the autoscaler asks for one more and nothing waits,
/// the machine is switched on; when it has started and announced itself, it is accepted
/// without a person. And a machine the autoscaler had taken out is switched off once it has
/// been wiped and has started anew.
/// </summary>
public class BareMetalPower(
    IDbContextFactory<FleetDbContext> dbFactory,
    VaultService vault,
    TalosEnrolment enrolment,
    RedfishTransport send,
    ILogger<BareMetalPower> logger)
{
    private readonly BareMetalRecords records = new BareMetalRecords(dbFactory);
    private readonly RedfishClient redfish = new RedfishClient(send);

    // ──────── A person adds, looks, switches and forgets ────────

    /// <summary>The controllers on a cluster's list, by name. Empty for a cluster that is not this tenant's.</summary>
    public async Task<IReadOnlyList<BareMetalPowerSwitch>> ListAsync(Guid tenantId, Guid clusterId, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        return cluster is null ? [] : [.. cluster.PowerSwitches.OrderBy(p => p.Name).ThenBy(p => p.Id)];
    }

    /// <summary>
    /// A person gives a controller's address, user name and password. Before anything is
    /// kept, the controller is asked about its machine: an address that does not answer, or
    /// a password it does not take, is refused here and nothing is stored.
    /// </summary>
    public async Task<BareMetalOutcome> AddAsync(Guid tenantId, Guid clusterId, NewPowerSwitch request, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return BareMetalOutcome.Refused("Bare-metal cluster not found.");
        }

        string name = (request.Name ?? "").Trim();

        if (name.Length is 0 or > 100)
        {
            return BareMetalOutcome.Refused("Give the machine a name of at most a hundred characters, such as the label on it.", clusterId);
        }

        string? wrongAddress = RedfishRules.WhyNotAnEndpoint(request.Endpoint);

        if (wrongAddress is not null)
        {
            return BareMetalOutcome.Refused(wrongAddress, clusterId);
        }

        string? systemPath = string.IsNullOrWhiteSpace(request.SystemPath) ? null : request.SystemPath.Trim();

        if (systemPath is not null && !RedfishRules.IsAPathOnTheController(systemPath))
        {
            return BareMetalOutcome.Refused("Which of the controller's machines this is must be a path on the controller, such as /redfish/v1/Systems/1.", clusterId);
        }

        if (string.IsNullOrWhiteSpace(request.User) || string.IsNullOrEmpty(request.Password))
        {
            return BareMetalOutcome.Refused("Give the user name and the password the controller takes.", clusterId);
        }

        if (cluster.PowerSwitches.Count >= PowerRules.MostSwitches)
        {
            return BareMetalOutcome.Refused($"This cluster has {PowerRules.MostSwitches} controllers on its list, and that is as many as it can have.", clusterId);
        }

        // Ask it. This is the one time whatever certificate it shows is taken; it is
        // written down, and nothing else is spoken to afterwards.

        string endpoint = RedfishRules.Tidy(request.Endpoint);
        PowerSwitchAddress address = new PowerSwitchAddress(endpoint, systemPath, request.User.Trim(), request.Password, PinnedFingerprint: null);
        PowerAnswer answer = await redfish.ReadAsync(address, ct);

        if (answer.Reading is null)
        {
            return BareMetalOutcome.Refused($"{Sentence(answer.Problem!)} Nothing was kept.", clusterId);
        }

        PowerReading reading = answer.Reading;

        if (cluster.PowerSwitches.Any(p => p.Endpoint == endpoint && p.SystemPath == reading.SystemPath))
        {
            return BareMetalOutcome.Refused("That controller and machine are on this cluster's list already.", clusterId);
        }

        // The password goes to the vault first: a row without it could never be used.

        Guid id = Guid.NewGuid();
        string secret = JsonSerializer.Serialize(new Dictionary<string, string> { ["user"] = address.User, ["password"] = address.Password });
        VaultSecret stored = await vault.SetClusterSecretAsync(tenantId, cluster.ClusterId, PowerRules.SecretNameOf(id), secret, ct);

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            db.BareMetalPowerSwitches.Add(new BareMetalPowerSwitch
            {
                Id = id,
                BareMetalClusterId = cluster.Id,
                Name = name,
                Endpoint = endpoint,
                SystemPath = reading.SystemPath,
                CertificateFingerprint = reading.CertificateFingerprint,
                CredentialSecretId = stored.Id,
                MachineUuid = reading.Uuid,
                MachineSerial = reading.Serial,
                State = reading.State,
                StateSeenAt = now,
                AddedAt = now,
            });

            await db.SaveChangesAsync(ct);
        }

        logger.LogInformation("The management controller at {Endpoint} was added to bare-metal cluster {ClusterId} as {Name}", endpoint, clusterId, name);

        string which = reading.Uuid is null
            ? "It did not say which machine it belongs to, so the machine cannot be recognised when it announces itself: it can be switched by hand, and the cluster will not grow by it by itself."
            : $"It says its machine has the UUID {reading.Uuid}.";

        return BareMetalOutcome.Done(
            $"{name} is {Words(reading.State)}. {which} The controller's certificate has the fingerprint {reading.CertificateFingerprint}; compare it with what the controller's own page shows. From now on EntKube speaks to that certificate only.",
            clusterId);
    }

    /// <summary>Ask a controller again how its machine is, and write the answer down.</summary>
    public async Task<BareMetalOutcome> CheckAsync(Guid tenantId, Guid clusterId, Guid powerSwitchId, DateTime now, CancellationToken ct = default)
    {
        (BareMetalCluster? cluster, BareMetalPowerSwitch? powerSwitch) = await FindAsync(tenantId, clusterId, powerSwitchId, ct);

        if (cluster is null || powerSwitch is null)
        {
            return BareMetalOutcome.Refused("That controller is not on this cluster's list.");
        }

        PowerAnswer answer = await ReadAndRememberAsync(tenantId, cluster, powerSwitch, now, ct);

        if (answer.Reading is null)
        {
            return BareMetalOutcome.Refused(answer.Problem!, clusterId);
        }

        await APersonHasLookedAsync(powerSwitch.Id, ct);

        return BareMetalOutcome.Done($"{powerSwitch.Name} is {Words(answer.Reading.State)}.", clusterId);
    }

    /// <summary>
    /// A person checked or switched a machine and the controller answered. Whatever EntKube
    /// was in the middle of with it for the autoscaler is over, and a machine that was set
    /// aside is one the cluster may grow by again.
    /// </summary>
    private async Task APersonHasLookedAsync(Guid powerSwitchId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalPowerSwitches
            .Where(p => p.Id == powerSwitchId && p.SetAsideAt != null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.SetAsideAt, (DateTime?)null)
                .SetProperty(p => p.LastError, (string?)null), ct);
    }

    /// <summary>
    /// A person switches a machine on, or off. Off is at once and asks the machine nothing,
    /// so it is refused for a machine EntKube knows to be part of the cluster: that one is
    /// removed first, which moves its work and wipes it.
    /// </summary>
    public async Task<BareMetalOutcome> SwitchAsync(Guid tenantId, Guid clusterId, Guid powerSwitchId, bool on, DateTime now, CancellationToken ct = default)
    {
        (BareMetalCluster? cluster, BareMetalPowerSwitch? powerSwitch) = await FindAsync(tenantId, clusterId, powerSwitchId, ct);

        if (cluster is null || powerSwitch is null)
        {
            return BareMetalOutcome.Refused("That controller is not on this cluster's list.");
        }

        BareMetalMachine? member = cluster.Machines.FirstOrDefault(m => m.Id == powerSwitch.MachineId);

        if (!on && member is not null)
        {
            return BareMetalOutcome.Refused(
                $"{powerSwitch.Name} is the machine at {member.Address}, which is part of the cluster. Switching it off here would cut it off in the middle of its work. Remove it from the cluster first.",
                clusterId);
        }

        string? problem = await OrderAsync(tenantId, cluster, powerSwitch, on, now, ct);

        if (problem is not null)
        {
            return BareMetalOutcome.Refused(problem, clusterId);
        }

        // A person has decided. Whatever EntKube was in the middle of with this machine for
        // the autoscaler is over.

        await APersonHasLookedAsync(powerSwitch.Id, ct);

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            await db.BareMetalPowerSwitches
                .Where(p => p.Id == powerSwitch.Id)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(p => p.SwitchedOnForGrowthAt, (DateTime?)null)
                    .SetProperty(p => p.SwitchOffSince, (DateTime?)null), ct);
        }

        return BareMetalOutcome.Done(
            on
                ? $"{powerSwitch.Name} was told to switch on. When it starts from an image with this cluster's line it announces itself in a few minutes."
                : $"{powerSwitch.Name} was switched off.",
            clusterId);
    }

    /// <summary>Take a controller off the list and its password out of the vault. The machine is left as it is.</summary>
    public async Task<BareMetalOutcome> ForgetAsync(Guid tenantId, Guid clusterId, Guid powerSwitchId, CancellationToken ct = default)
    {
        (BareMetalCluster? cluster, BareMetalPowerSwitch? powerSwitch) = await FindAsync(tenantId, clusterId, powerSwitchId, ct);

        if (cluster is null || powerSwitch is null)
        {
            return BareMetalOutcome.Refused("That controller is not on this cluster's list.");
        }

        using (FleetDbContext db = dbFactory.CreateDbContext())
        {
            await db.BareMetalPowerSwitches.Where(p => p.Id == powerSwitch.Id).ExecuteDeleteAsync(ct);
        }

        await vault.DeleteSecretAsync(tenantId, powerSwitch.CredentialSecretId, ct);

        return BareMetalOutcome.Done($"{powerSwitch.Name}'s controller is off the list and its password is out of the vault. The machine was left as it is.", clusterId);
    }

    // ──────── The autoscaler's wishes ────────

    /// <summary>
    /// The cluster's autoscaler asked for more machines than wait. Switch on this many of
    /// the ones that are off, the ones that were added first to begin with. A machine whose
    /// controller does not do as told is passed over for the next one. Returns how many
    /// were switched on.
    /// </summary>
    public async Task<int> SwitchOnForGrowthAsync(Guid tenantId, Guid clusterId, int howMany, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null || howMany < 1)
        {
            return 0;
        }

        int switchedOn = 0;

        foreach (BareMetalPowerSwitch powerSwitch in PowerRules.CanBeSwitchedOn(cluster))
        {
            if (switchedOn == howMany)
            {
                break;
            }

            string? problem = await OrderAsync(tenantId, cluster, powerSwitch, on: true, now, ct);

            if (problem is not null)
            {
                logger.LogWarning(
                    "The autoscaler of bare-metal cluster {ClusterId} asked for a machine, and {Name} could not be switched on: {Problem}",
                    clusterId, powerSwitch.Name, problem);
                continue;
            }

            using FleetDbContext db = dbFactory.CreateDbContext();

            await db.BareMetalPowerSwitches
                .Where(p => p.Id == powerSwitch.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.SwitchedOnForGrowthAt, now), ct);

            switchedOn++;

            logger.LogInformation(
                "Switched {Name} on because the autoscaler of bare-metal cluster {ClusterId} asked for one more machine",
                powerSwitch.Name, clusterId);
        }

        return switchedOn;
    }

    /// <summary>
    /// The autoscaler no longer wants machines that were switched on for it and have not
    /// announced themselves. They are switched off again. Returns how many it was.
    /// </summary>
    public async Task<int> GiveUpOnAsync(Guid tenantId, Guid clusterId, IReadOnlyCollection<Guid> powerSwitchIds, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return 0;
        }

        int givenUp = 0;

        foreach (BareMetalPowerSwitch powerSwitch in cluster.PowerSwitches.Where(p => p.SwitchedOnForGrowthAt is not null && powerSwitchIds.Contains(p.Id)))
        {
            await SwitchOffAndForgetItWaitedAsync(tenantId, cluster, powerSwitch, why: null, now, ct);
            givenUp++;
        }

        return givenUp;
    }

    /// <summary>
    /// The autoscaler had a machine taken out of the cluster, and it is being wiped. When
    /// it has a controller, remember to switch it off once it has started anew.
    /// </summary>
    public async Task MachineWasTakenOutAsync(Guid bareMetalClusterId, Guid machineId, DateTime now, CancellationToken ct = default)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalPowerSwitches
            .Where(p => p.BareMetalClusterId == bareMetalClusterId && p.MachineId == machineId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.SwitchOffSince, now)
                .SetProperty(p => p.SwitchedOnForGrowthAt, (DateTime?)null), ct);
    }

    // ──────── Afterwards ────────

    /// <summary>
    /// Look after one cluster's controllers. The background task comes by every fifteen
    /// seconds. For each controller, in this order: find out which machine of the cluster
    /// it has become; accept the machine that was switched on and has announced itself, or
    /// give up on one that did not; switch off the machine that was taken out and has been
    /// wiped; and, for a cluster that scales by itself, ask again how a machine is when the
    /// last answer is old.
    /// </summary>
    public async Task PassAsync(Guid tenantId, Guid clusterId, DateTime now, CancellationToken ct = default)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        if (cluster is null)
        {
            return;
        }

        int asked = 0;

        foreach (BareMetalPowerSwitch powerSwitch in cluster.PowerSwitches.OrderBy(p => p.StateSeenAt ?? DateTime.MinValue))
        {
            await RememberWhichMachineItIsAsync(cluster, powerSwitch, ct);

            if (powerSwitch.SwitchedOnForGrowthAt is not null)
            {
                await FollowTheOneComingOnAsync(tenantId, cluster, powerSwitch, now, ct);
            }
            else if (powerSwitch.SwitchOffSince is not null)
            {
                await SwitchOffTheOneTakenOutAsync(tenantId, cluster, powerSwitch, now, ct);
            }
            else if (cluster.AutoscalerCertificateFingerprint is not null
                && asked < PowerRules.AskedPerPass
                && (powerSwitch.StateSeenAt is null || now - powerSwitch.StateSeenAt.Value > PowerRules.StateIsFreshFor))
            {
                asked++;
                await ReadAndRememberAsync(tenantId, cluster, powerSwitch, now, ct);
            }
        }
    }

    /// <summary>
    /// Which machine of the cluster is this controller's? The one that announced itself with
    /// the UUID the controller named, once it has been handed its configuration. And when
    /// that machine is no longer part of the cluster and nothing is under way, nobody's.
    /// </summary>
    private async Task RememberWhichMachineItIsAsync(BareMetalCluster cluster, BareMetalPowerSwitch powerSwitch, CancellationToken ct)
    {
        Guid? itIs = powerSwitch.MachineId;

        BareMetalWaitingMachine? cameIn = cluster.WaitingMachines
            .FirstOrDefault(w => w.MachineId is not null && RedfishRules.IsTheSameMachine(powerSwitch.MachineUuid, w.Uuid));

        if (cameIn is not null)
        {
            itIs = cameIn.MachineId;
        }
        else if (itIs is not null && powerSwitch.SwitchOffSince is null && cluster.Machines.All(m => m.Id != itIs))
        {
            itIs = null;
        }

        if (itIs == powerSwitch.MachineId)
        {
            return;
        }

        powerSwitch.MachineId = itIs;

        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalPowerSwitches
            .Where(p => p.Id == powerSwitch.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.MachineId, itIs), ct);
    }

    /// <summary>
    /// A machine was switched on for the autoscaler. Has it announced itself? Then it is
    /// accepted, as a person would accept it, and from there it is a machine on its way in
    /// like any other. Has it not, and the time is up? Then it is switched off again, with
    /// the reason left on its row. And when the cluster stopped scaling by itself meanwhile,
    /// nobody wants it any more.
    /// </summary>
    private async Task FollowTheOneComingOnAsync(Guid tenantId, BareMetalCluster cluster, BareMetalPowerSwitch powerSwitch, DateTime now, CancellationToken ct)
    {
        if (cluster.AutoscalerCertificateFingerprint is null)
        {
            await SwitchOffAndForgetItWaitedAsync(tenantId, cluster, powerSwitch, why: null, now, ct);
            return;
        }

        BareMetalWaitingMachine? announced = cluster.WaitingMachines
            .FirstOrDefault(w => w.HandedOutAt is null && RedfishRules.IsTheSameMachine(powerSwitch.MachineUuid, w.Uuid));

        if (announced is not null)
        {
            BareMetalOutcome accepted = announced.AcceptedAt is null
                ? await enrolment.AcceptAsync(tenantId, cluster.ClusterId, announced.Id, now, ct)
                : BareMetalOutcome.Done("Accepted already.");

            if (accepted.Succeeded)
            {
                using FleetDbContext db = dbFactory.CreateDbContext();

                await db.BareMetalPowerSwitches
                    .Where(p => p.Id == powerSwitch.Id)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(p => p.SwitchedOnForGrowthAt, (DateTime?)null)
                        .SetProperty(p => p.State, BareMetalPowerState.On)
                        .SetProperty(p => p.StateSeenAt, now)
                        .SetProperty(p => p.LastError, (string?)null), ct);

                logger.LogInformation(
                    "{Name} was switched on for bare-metal cluster {ClusterId}, announced itself from {Address} and was accepted",
                    powerSwitch.Name, cluster.ClusterId, announced.Address);
                return;
            }

            logger.LogWarning(
                "{Name} was switched on for bare-metal cluster {ClusterId} and announced itself, and could not be accepted: {Reason}",
                powerSwitch.Name, cluster.ClusterId, accepted.Message);
        }

        if (now - powerSwitch.SwitchedOnForGrowthAt!.Value > PowerRules.ComesOnWithin)
        {
            await SwitchOffAndForgetItWaitedAsync(
                tenantId, cluster, powerSwitch,
                why: announced is null
                    ? "It was switched on because the cluster needed one more machine, and did not announce itself within ten minutes, so it was switched off again. Does it start from an image with this cluster's line in it?"
                    : "It was switched on because the cluster needed one more machine and announced itself, and could not be accepted, so it was switched off again. The log says why.",
                now, ct);
        }
    }

    /// <summary>
    /// A machine the autoscaler had taken out. Once it has announced itself again it has
    /// been wiped and has started anew, and it is switched off. It is switched off too when
    /// it has not announced itself in the time a wipe takes. But when somebody took it back
    /// into the cluster meanwhile, it stays on.
    /// </summary>
    private async Task SwitchOffTheOneTakenOutAsync(Guid tenantId, BareMetalCluster cluster, BareMetalPowerSwitch powerSwitch, DateTime now, CancellationToken ct)
    {
        DateTime since = powerSwitch.SwitchOffSince!.Value;

        List<BareMetalWaitingMachine> itsRows = [.. cluster.WaitingMachines.Where(w => RedfishRules.IsTheSameMachine(powerSwitch.MachineUuid, w.Uuid))];
        bool takenBackIn = itsRows.Any(w => w.AcceptedAt is not null && w.AcceptedAt.Value > since);
        bool stillLeaving = cluster.Machines.Any(m => m.Id == powerSwitch.MachineId);

        using FleetDbContext db = dbFactory.CreateDbContext();

        if (takenBackIn)
        {
            await db.BareMetalPowerSwitches
                .Where(p => p.Id == powerSwitch.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.SwitchOffSince, (DateTime?)null), ct);
            return;
        }

        bool startedAnew = itsRows.Any(w => w.HandedOutAt is null && w.LastAskedAt > since);
        bool timeIsUp = now - since > PowerRules.WipedWithin;

        if (stillLeaving || (!startedAnew && !timeIsUp))
        {
            return;
        }

        string? problem = await OrderAsync(tenantId, cluster, powerSwitch, on: false, now, ct);

        if (problem is not null && now - since <= PowerRules.GivesUpSwitchingOffAfter)
        {
            // The controller did not do as told. The reason is on its row; try again next time.
            return;
        }

        await db.BareMetalPowerSwitches
            .Where(p => p.Id == powerSwitch.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.SwitchOffSince, (DateTime?)null)
                .SetProperty(p => p.MachineId, (Guid?)null), ct);

        if (problem is null)
        {
            // It is off. Its place on the list of machines that wait goes with it, or the
            // cluster would count on a machine that cannot answer.

            await ForgetItWaitedAsync(db, itsRows, ct);

            logger.LogInformation(
                "Switched {Name} off after the autoscaler of bare-metal cluster {ClusterId} had it taken out",
                powerSwitch.Name, cluster.ClusterId);
        }
    }

    /// <summary>
    /// Switch a machine off that was switched on for the autoscaler, and take it off the
    /// list of machines that wait. When this is a failure and not a change of mind,
    /// <paramref name="why"/> is left on its row for a person to read, and the machine is
    /// set aside: a machine that did not come once is not switched on and off again and
    /// again until somebody has looked at it.
    /// </summary>
    private async Task SwitchOffAndForgetItWaitedAsync(
        Guid tenantId, BareMetalCluster cluster, BareMetalPowerSwitch powerSwitch, string? why, DateTime now, CancellationToken ct)
    {
        string? problem = await OrderAsync(tenantId, cluster, powerSwitch, on: false, now, ct);

        using FleetDbContext db = dbFactory.CreateDbContext();

        await db.BareMetalPowerSwitches
            .Where(p => p.Id == powerSwitch.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.SwitchedOnForGrowthAt, (DateTime?)null)
                .SetProperty(p => p.SetAsideAt, why is null ? (DateTime?)null : now)
                .SetProperty(p => p.LastError, why ?? problem), ct);

        if (problem is null)
        {
            await ForgetItWaitedAsync(
                db, [.. cluster.WaitingMachines.Where(w => RedfishRules.IsTheSameMachine(powerSwitch.MachineUuid, w.Uuid))], ct);
        }
    }

    /// <summary>Take a machine that is now off from the list of those that wait, unless it has its configuration.</summary>
    private static async Task ForgetItWaitedAsync(FleetDbContext db, IReadOnlyList<BareMetalWaitingMachine> rows, CancellationToken ct)
    {
        List<Guid> ids = [.. rows.Select(w => w.Id)];

        if (ids.Count == 0)
        {
            return;
        }

        await db.BareMetalWaitingMachines
            .Where(w => ids.Contains(w.Id) && w.HandedOutAt == null)
            .ExecuteDeleteAsync(ct);
    }

    // ──────── Talking to a controller ────────

    /// <summary>
    /// Tell a controller to switch its machine on or off, and write down how that went. It
    /// is asked how the machine is first: a machine that is already as wanted is not sent
    /// an order, because some controllers answer that with an error. Returns nothing when
    /// the machine is, or will be, as wanted.
    /// </summary>
    private async Task<string?> OrderAsync(Guid tenantId, BareMetalCluster cluster, BareMetalPowerSwitch powerSwitch, bool on, DateTime now, CancellationToken ct)
    {
        PowerAnswer answer = await ReadAndRememberAsync(tenantId, cluster, powerSwitch, now, ct);

        if (answer.Reading is null)
        {
            return answer.Problem;
        }

        BareMetalPowerState wanted = on ? BareMetalPowerState.On : BareMetalPowerState.Off;

        if (answer.Reading.State == wanted)
        {
            return null;
        }

        PowerSwitchAddress? address = await AddressOfAsync(tenantId, cluster, powerSwitch, ct);
        string? problem = address is null
            ? NoPassword(powerSwitch)
            : await redfish.SwitchAsync(address, answer.Reading, on, ct);

        using FleetDbContext db = dbFactory.CreateDbContext();

        if (problem is not null)
        {
            string kept = problem.Length > 2000 ? problem[..2000] : problem;

            await db.BareMetalPowerSwitches
                .Where(p => p.Id == powerSwitch.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.LastError, kept), ct);

            return problem;
        }

        // The controller took the order. A machine takes a moment to follow it, so what is
        // written down is what it was told, as of now.

        await db.BareMetalPowerSwitches
            .Where(p => p.Id == powerSwitch.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.State, wanted)
                .SetProperty(p => p.StateSeenAt, now), ct);

        return null;
    }

    /// <summary>Ask a controller how its machine is and write down the answer, or why there was none.</summary>
    private async Task<PowerAnswer> ReadAndRememberAsync(Guid tenantId, BareMetalCluster cluster, BareMetalPowerSwitch powerSwitch, DateTime now, CancellationToken ct)
    {
        PowerSwitchAddress? address = await AddressOfAsync(tenantId, cluster, powerSwitch, ct);
        PowerAnswer answer = address is null
            ? PowerAnswer.Failed(NoPassword(powerSwitch))
            : await redfish.ReadAsync(address, ct);

        using FleetDbContext db = dbFactory.CreateDbContext();

        if (answer.Reading is null)
        {
            string kept = answer.Problem!.Length > 2000 ? answer.Problem[..2000] : answer.Problem;

            await db.BareMetalPowerSwitches
                .Where(p => p.Id == powerSwitch.Id)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(p => p.LastError, kept)
                    .SetProperty(p => p.State, BareMetalPowerState.Unknown), ct);

            return answer;
        }

        PowerReading reading = answer.Reading;

        // Which machine it belongs to is taken from the first answer that says so and kept:
        // a controller that names another machine tomorrow is not believed without a person.

        string? uuid = powerSwitch.MachineUuid ?? reading.Uuid;
        string? serial = powerSwitch.MachineSerial ?? reading.Serial;

        await db.BareMetalPowerSwitches
            .Where(p => p.Id == powerSwitch.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.State, reading.State)
                .SetProperty(p => p.StateSeenAt, now)
                .SetProperty(p => p.MachineUuid, uuid)
                .SetProperty(p => p.MachineSerial, serial), ct);

        // The controller answered, so what went wrong the last time is over. Not so for a
        // machine that was set aside: why it was stays until a person has looked.

        await db.BareMetalPowerSwitches
            .Where(p => p.Id == powerSwitch.Id && p.SetAsideAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.LastError, (string?)null), ct);

        return answer;
    }

    /// <summary>Where the controller is, with its user name and password out of the vault. Nothing when they are not there.</summary>
    private async Task<PowerSwitchAddress?> AddressOfAsync(Guid tenantId, BareMetalCluster cluster, BareMetalPowerSwitch powerSwitch, CancellationToken ct)
    {
        string? secret = await vault.GetClusterSecretValueAsync(tenantId, cluster.ClusterId, PowerRules.SecretNameOf(powerSwitch.Id), ct);

        if (secret is null)
        {
            return null;
        }

        Dictionary<string, string>? parts = JsonSerializer.Deserialize<Dictionary<string, string>>(secret);

        if (parts is null || !parts.TryGetValue("user", out string? user) || !parts.TryGetValue("password", out string? password))
        {
            return null;
        }

        return new PowerSwitchAddress(powerSwitch.Endpoint, powerSwitch.SystemPath, user, password, powerSwitch.CertificateFingerprint);
    }

    private static string NoPassword(BareMetalPowerSwitch powerSwitch) =>
        $"The user name and password for {powerSwitch.Name}'s controller are not in the vault. Forget the controller here and add it again.";

    /// <summary>What went wrong, ending the way a sentence does, so that another can follow it.</summary>
    private static string Sentence(string problem)
    {
        string trimmed = problem.TrimEnd();

        return trimmed.EndsWith('.') || trimmed.EndsWith('?') || trimmed.EndsWith('!') ? trimmed : trimmed + ".";
    }

    private static string Words(BareMetalPowerState state) => state switch
    {
        BareMetalPowerState.On => "switched on",
        BareMetalPowerState.Off => "switched off",
        BareMetalPowerState.Changing => "on its way between on and off",
        _ => "in a state the controller has a word for that EntKube does not know",
    };

    // ──────── Finding things ────────

    /// <summary>One cluster of this tenant's with its machines, the machines that wait, and its controllers.</summary>
    private async Task<BareMetalCluster?> LoadAsync(Guid tenantId, Guid clusterId, CancellationToken ct)
    {
        using FleetDbContext db = dbFactory.CreateDbContext();

        return await db.BareMetalClusters
            .AsNoTracking()
            .Include(b => b.Machines)
            .Include(b => b.WaitingMachines)
            .Include(b => b.PowerSwitches)
            .FirstOrDefaultAsync(b => b.TenantId == tenantId && b.ClusterId == clusterId, ct);
    }

    private async Task<(BareMetalCluster? Cluster, BareMetalPowerSwitch? PowerSwitch)> FindAsync(Guid tenantId, Guid clusterId, Guid powerSwitchId, CancellationToken ct)
    {
        BareMetalCluster? cluster = await LoadAsync(tenantId, clusterId, ct);

        return (cluster, cluster?.PowerSwitches.FirstOrDefault(p => p.Id == powerSwitchId));
    }
}
