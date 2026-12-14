using EntKube.Web.Data;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// The few rules about the operating system of a kubeadm cluster's machines, in one place:
/// when a machine is asked what waits, what the answer is called on the panel, and when a
/// person is told.
///
/// A kubeadm cluster runs on ordinary Linux machines. Their packages are the owner's to
/// look after: EntKube installs Kubernetes on them and leaves the rest alone. So a machine
/// can sit with security patches nobody installed, or with a new kernel that is installed
/// and not in use because nobody restarted it. EntKube asks each machine once a day and
/// reports. It installs nothing and restarts nothing by itself.
///
/// Talos machines are not part of this. A Talos machine has no packages: its operating
/// system is one image, and it is patched by upgrading Talos.
/// </summary>
public static class OsPatchWatch
{
    /// <summary>How long a look at a machine stays good while it needs nobody.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromDays(1);

    /// <summary>
    /// How old a machine's package lists may be before the panel says so. A machine that
    /// has not asked for new lists in a week says "nothing waits" about a week-old world.
    /// </summary>
    public static readonly TimeSpan ListsAreOldAfter = TimeSpan.FromDays(7);

    /// <summary>
    /// Should a person be told about this machine? Yes when security patches wait on it,
    /// or when it waits for a restart. Ordinary updates that wait are shown on the panel
    /// and nobody is told: that is how a machine looks between two maintenance windows.
    /// A machine nobody has managed to ask has nothing to go by, and a machine that is not
    /// a member of the cluster is not EntKube's to report on.
    /// </summary>
    public static bool NeedsAPerson(BareMetalMachine machine) =>
        machine.State == BareMetalMachineState.Member
        && machine.OsPatchesCheckedAt is not null
        && (machine.OsSecurityPatchesWaiting > 0 || machine.OsRestartNeeded == true);

    /// <summary>The machines of a kubeadm cluster a person should look after, in the order of their addresses.</summary>
    public static IReadOnlyList<BareMetalMachine> MachinesThatNeedAPerson(BareMetalCluster cluster) =>
        cluster.Base != BareMetalBase.Kubeadm
            ? []
            : cluster.Machines.Where(NeedsAPerson).OrderBy(m => m.Address, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Is it time to ask a machine again? Once a day, and every time for a machine a person
    /// has been told about: they patch it and restart it, and the advisor should stop
    /// saying so within the hour, not the next day.
    /// </summary>
    public static bool LookIsDue(BareMetalMachine machine, DateTime now) =>
        machine.OsPatchesCheckedAt is null
        || now - machine.OsPatchesCheckedAt.Value >= LookEvery
        || NeedsAPerson(machine);

    /// <summary>Has the machine itself not asked for new package lists in a long time, or could it not say when it did?</summary>
    public static bool ListsAreOld(BareMetalMachine machine, DateTime now) =>
        machine.OsPackageListsFrom is null || now - machine.OsPackageListsFrom.Value > ListsAreOldAfter;

    /// <summary>
    /// How far what is shown for a machine can be trusted, as a few words to put under it,
    /// or null when there is nothing to add. A machine that has not answered for two days
    /// comes first: then everything shown is old. After that, package lists the machine
    /// itself has not refreshed in a week.
    /// </summary>
    public static string? Caveat(BareMetalMachine machine, DateTime now)
    {
        if (machine.OsPatchesCheckedAt is not { } seen)
        {
            return null;
        }

        if (now - seen >= 2 * LookEvery)
        {
            return $"no answer since {seen:yyyy-MM-dd}";
        }

        if (machine.OsPackageListsFrom is not { } lists)
        {
            return "the machine could not say when it last asked for new package lists";
        }

        return ListsAreOld(machine, now)
            ? $"the machine last asked for new package lists {(int)(now - lists).TotalDays} days ago"
            : null;
    }

    /// <summary>What a machine last said, as a few words for the panel and the advisor. Null for a machine nobody has managed to ask.</summary>
    public static string? InWords(BareMetalMachine machine)
    {
        if (machine.OsPatchesCheckedAt is null)
        {
            return null;
        }

        int waiting = machine.OsPatchesWaiting ?? 0;
        int security = machine.OsSecurityPatchesWaiting ?? 0;

        string updates = waiting switch
        {
            0 => "up to date",
            1 => "1 update waits",
            _ => $"{waiting} updates wait",
        };

        string ofThem = security switch
        {
            0 => "",
            1 => ", 1 of them a security patch",
            _ => $", {security} of them security patches",
        };

        return updates + ofThem + (machine.OsRestartNeeded == true ? ", waits for a restart" : "");
    }
}
