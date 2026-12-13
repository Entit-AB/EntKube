using System.Text.RegularExpressions;

namespace EntKube.Web.Services.BareMetal;

/// <summary>What the rules say about taking a machine from one Talos release to another.</summary>
/// <param name="Allowed">True when the upgrade may be given to the machine.</param>
/// <param name="NothingToDo">True when the machine already runs the release asked for.</param>
/// <param name="Reason">Why not, in words for the operator. Empty when it is allowed.</param>
public record TalosUpgradeDecision(bool Allowed, bool NothingToDo, string Reason);

/// <summary>The image a machine is upgraded from, or why EntKube cannot name one.</summary>
public record TalosUpgradeImage(string? Image, string? Problem);

/// <summary>
/// The rules for taking a Talos machine to another Talos release. They are kept apart from
/// the service that talks to the machines, so that every case can be read and tested without
/// a machine: which release may follow which, and which image holds the new one.
///
/// EntKube takes machines to one release only: the one its own <c>talosctl</c> is
/// (<see cref="BareMetalPlan.TalosVersion"/>). That is the release whose machine
/// configuration EntKube writes, so it is the one release it can vouch for.
/// </summary>
public static partial class TalosUpgradeRules
{
    /// <summary>
    /// May a machine that runs one release be taken to another?
    ///
    /// Talos tests upgrades between a release and the next minor release, not further. And
    /// asked to "upgrade" to the release a machine already runs, Talos installs it again and
    /// restarts the machine; that is a restart nobody asked for, so it is said here instead.
    /// </summary>
    public static TalosUpgradeDecision MayUpgrade(string runs, string to)
    {
        (int Major, int Minor, int Patch, bool Early)? from = Read(runs);
        (int Major, int Minor, int Patch, bool Early)? target = Read(to);

        if (from is null || target is null)
        {
            // Without two releases to compare there is nothing to decide by, and an upgrade
            // is not something to try on a guess.

            return new TalosUpgradeDecision(false, false,
                $"The machine says it runs Talos \"{runs}\", and EntKube cannot tell which release that is, so it does not upgrade it.");
        }

        (int Major, int Minor, int Patch, bool Early) a = from.Value;
        (int Major, int Minor, int Patch, bool Early) b = target.Value;

        if (a == b)
        {
            return new TalosUpgradeDecision(false, true, $"The machine already runs Talos {to}.");
        }

        // A release candidate of a release comes before the release itself.

        bool behind = (a.Major, a.Minor, a.Patch) != (b.Major, b.Minor, b.Patch)
            ? (a.Major, a.Minor, a.Patch).CompareTo((b.Major, b.Minor, b.Patch)) < 0
            : a.Early && !b.Early;

        if (!behind)
        {
            return new TalosUpgradeDecision(false, false,
                $"The machine runs Talos {runs}, which is newer than {to}, the release this EntKube works with. EntKube does not take a machine back to an older Talos. Upgrade EntKube instead.");
        }

        if (a.Major != b.Major || b.Minor - a.Minor > 1)
        {
            string first = a.Major == b.Major ? $"v{a.Major}.{a.Minor + 1}" : $"v{a.Major}";

            return new TalosUpgradeDecision(false, false,
                $"The machine runs Talos {runs}. Talos is upgraded one minor release at a time, and {to} is further ahead than that. Take the machine to the latest {first} release with talosctl first.");
        }

        return new TalosUpgradeDecision(true, false, "");
    }

    /// <summary>
    /// Which image holds a release for the machines of a cluster.
    ///
    /// A cluster on stock Talos is upgraded from the image factory's image with nothing
    /// added. A cluster that was installed from an image of its own (with iSCSI in it, say,
    /// or from the site's own registry) must be upgraded from that same image at the new
    /// release, or what was added is gone after the upgrade. EntKube can name that image only
    /// when the old one's name ends in the release it holds; otherwise it says so and guesses
    /// nothing.
    /// </summary>
    public static TalosUpgradeImage ImageFor(string? installedFrom, string version)
    {
        if (string.IsNullOrWhiteSpace(installedFrom))
        {
            return new TalosUpgradeImage($"factory.talos.dev/metal-installer/{BareMetalPlan.StockTalosSchematic}:{version}", null);
        }

        string image = installedFrom.Trim();
        int tagAt = image.LastIndexOf(':');
        bool hasTag = tagAt > image.LastIndexOf('/');

        // An image named by its digest ends in a long row of letters and digits after the
        // last colon. That is not a release either, so it is turned away here like the rest.

        if (!hasTag || Read(image[(tagAt + 1)..]) is null)
        {
            return new TalosUpgradeImage(null,
                $"This cluster's machines are installed from {image}. That name does not end in a Talos release, so EntKube cannot tell which image holds {version} with the same additions. Upgrade these machines with talosctl, naming the image yourself.");
        }

        return new TalosUpgradeImage($"{image[..tagAt]}:{version}", null);
    }

    /// <summary>Read "v1.14.7", "1.14.7" or "v1.14.7-rc.1". Null for anything else.</summary>
    private static (int Major, int Minor, int Patch, bool Early)? Read(string release)
    {
        Match match = Release().Match(release.Trim());

        if (!match.Success)
        {
            return null;
        }

        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value), match.Groups[4].Success);
    }

    [GeneratedRegex(@"^v?(\d{1,4})\.(\d{1,4})\.(\d{1,4})(-[0-9A-Za-z.]+)?$")]
    private static partial Regex Release();
}
