namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// The answer to "may this cluster go from the Kubernetes release it runs to that one".
/// <c>NothingToDo</c> is set when it already runs it. Otherwise <c>Reason</c> says why not,
/// in words for the operator.
/// </summary>
public sealed record KubernetesUpgradeDecision(bool Allowed, bool NothingToDo, string Reason);

/// <summary>
/// What one step of a Kubernetes upgrade came to: the outcome for the operator, and whether
/// the upgrade as a whole is over with it.
/// </summary>
public sealed record KubernetesStep(BareMetalOutcome Outcome, bool Finished)
{
    public static KubernetesStep NotDone(BareMetalOutcome outcome) => new KubernetesStep(outcome, Finished: false);
}

/// <summary>
/// Which Kubernetes release may follow which, on a cluster EntKube built.
///
/// Kubernetes itself sets two limits, and both kinds of cluster have them. It only goes
/// forward: the data in etcd is rewritten by the newer release and the older one may not
/// read it. And it goes one minor release at a time: 1.35 to 1.37 has to pass through 1.36,
/// because each release only knows how to take over from the one before it.
///
/// These rules look only at the two release numbers. Whether the release exists, and
/// whether the tools at hand can install it, is found out by the tools themselves.
/// </summary>
public static class KubernetesUpgradeRules
{
    public static KubernetesUpgradeDecision MayUpgrade(string runs, string to)
    {
        // The release is typed by a person and ends up in a command on a machine, so it is
        // read strictly: three numbers with dots between them, and nothing else.

        if (!KubeadmScripts.IsVersion(to) || !Version.TryParse(to, out Version? target))
        {
            return new KubernetesUpgradeDecision(false, false, $"\"{to}\" is not a Kubernetes release. Write it like 1.37.3.");
        }

        if (!KubeadmScripts.IsVersion(runs) || !Version.TryParse(runs, out Version? from))
        {
            return new KubernetesUpgradeDecision(false, false,
                $"EntKube has this cluster down as running Kubernetes \"{runs}\" and cannot tell which release that is, so it does not upgrade it.");
        }

        if (target == from)
        {
            return new KubernetesUpgradeDecision(false, true, $"This cluster already runs Kubernetes {to}.");
        }

        if (target < from)
        {
            return new KubernetesUpgradeDecision(false, false,
                $"Kubernetes {to} is older than {runs}, which this cluster runs. Kubernetes is not taken back to an older release: the newer one has already rewritten what the cluster keeps.");
        }

        if (target.Major != from.Major || target.Minor - from.Minor > 1)
        {
            string first = target.Major == from.Major ? $"{from.Major}.{from.Minor + 1}" : $"{from.Major}.{from.Minor + 1}, if there is one";

            return new KubernetesUpgradeDecision(false, false,
                $"This cluster runs Kubernetes {runs}. Kubernetes is upgraded one minor release at a time, and {to} is further ahead than that. Upgrade to the latest {first} release first.");
        }

        return new KubernetesUpgradeDecision(true, false, "");
    }
}
