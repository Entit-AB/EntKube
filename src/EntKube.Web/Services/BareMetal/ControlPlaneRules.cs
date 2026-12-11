namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// One machine's seat in a cluster's etcd, as EntKube last saw it.
/// A learner is a machine that has joined but does not vote yet.
/// A member is healthy when its own machine answered and reported no error.
/// </summary>
public sealed record EtcdMember(string Id, string Hostname, string Address, bool IsLearner, bool IsHealthy);

/// <summary>
/// EntKube's answer to "may I change the control plane now?". A refusal always says why,
/// in words an operator can act on. An allowed change may still carry a caution: something
/// the operator should read before confirming.
/// </summary>
public sealed record ControlPlaneDecision(bool Allowed, string Reason, string? Caution = null)
{
    public static ControlPlaneDecision Yes(string? caution = null) => new ControlPlaneDecision(true, "", caution);

    public static ControlPlaneDecision No(string reason) => new ControlPlaneDecision(false, reason);
}

/// <summary>
/// The rules that keep a cluster's etcd recoverable.
///
/// Clusters are rarely lost to corruption. They are lost when somebody adds or removes a
/// control plane at the wrong moment. etcd refuses some of those requests itself, but late,
/// and sometimes by hanging. So EntKube decides first, from what it can see, and explains.
/// The rules are written down in docs/bare-metal-clusters.md; this class is where they live.
/// </summary>
public static class ControlPlaneRules
{
    /// <summary>
    /// How many members must be alive for etcd to agree on anything: more than half.
    /// </summary>
    public static int Majority(int members) => (members / 2) + 1;

    /// <summary>
    /// A control plane is one, three or five machines. Even numbers add a machine that can
    /// fail without adding a failure the cluster can survive, and more than five slows every write.
    /// </summary>
    public static bool IsSupportedSize(int size) => size is 1 or 3 or 5;

    /// <summary>
    /// An operator wants to add a control plane. We allow it only when nothing else is
    /// changing, every current member is well, and the cluster is still short of its intended size.
    /// </summary>
    public static ControlPlaneDecision MayAdd(IReadOnlyList<EtcdMember> members, int intendedSize, bool anotherChangeIsRunning)
    {
        // Two changes at once is how a control plane ends up in a state nobody intended.

        if (anotherChangeIsRunning)
        {
            return ControlPlaneDecision.No(OneAtATime);
        }

        // A dead member has to leave before a new one comes. etcd refuses the other order
        // ("unhealthy cluster") and would leave the new machine waiting indefinitely.

        EtcdMember? dead = members.FirstOrDefault(m => !m.IsHealthy);

        if (dead is not null)
        {
            return ControlPlaneDecision.No(
                $"Control plane {dead.Hostname} is not answering. Remove it first; a new control plane cannot join while a dead one is still listed.");
        }

        // A machine that joined a moment ago is still copying the data. Until it votes,
        // the cluster is in the middle of the previous change.

        EtcdMember? learner = members.FirstOrDefault(m => m.IsLearner);

        if (learner is not null)
        {
            return ControlPlaneDecision.No(
                $"Control plane {learner.Hostname} is still joining. Wait until it has caught up before adding another.");
        }

        if (members.Count >= intendedSize)
        {
            return ControlPlaneDecision.No(
                $"This cluster already has {members.Count} control planes, which is its intended size. Raise the intended size to 3 or 5 first.");
        }

        return ControlPlaneDecision.Yes();
    }

    /// <summary>
    /// An operator wants to take a control plane out. Removing a dead one is how a cluster
    /// regains its health, so that is allowed whenever etcd can still agree. Removing a healthy
    /// one is allowed only when every other member is well, and never for the last one.
    /// </summary>
    public static ControlPlaneDecision MayRemove(IReadOnlyList<EtcdMember> members, string memberId, bool anotherChangeIsRunning)
    {
        if (anotherChangeIsRunning)
        {
            return ControlPlaneDecision.No(OneAtATime);
        }

        EtcdMember? target = members.FirstOrDefault(m => m.Id == memberId);

        if (target is null)
        {
            return ControlPlaneDecision.No("That machine is not a member of this cluster's control plane.");
        }

        // Only voting members count towards a majority.

        List<EtcdMember> voters = members.Where(m => !m.IsLearner).ToList();
        int alive = voters.Count(m => m.IsHealthy);

        if (voters.Count == 1 && voters[0].Id == target.Id)
        {
            return ControlPlaneDecision.No(
                "This is the last control plane. Removing it would delete the cluster's state. Delete the cluster instead, or add a control plane first.");
        }

        // A removal is itself something etcd has to agree on. Without a majority alive it
        // cannot, and no command will change that. The way out is a restore.

        if (alive < Majority(voters.Count))
        {
            return ControlPlaneDecision.No(
                $"Only {alive} of {voters.Count} control planes are answering, so etcd cannot agree on any change, including this one. The cluster has to be restored from a snapshot.");
        }

        // The machine is already gone. Taking its seat away is the repair.

        if (!target.IsHealthy)
        {
            return ControlPlaneDecision.Yes();
        }

        // The machine is healthy. If another member is dead, taking this one away as well
        // is how a cluster that was limping stops answering.

        EtcdMember? deadOther = voters.FirstOrDefault(m => !m.IsHealthy);

        if (deadOther is not null)
        {
            return ControlPlaneDecision.No(
                $"Removing {target.Hostname} would leave {alive - 1} of {voters.Count - 1} control planes alive, because {deadOther.Hostname} is not answering. Remove {deadOther.Hostname} first.");
        }

        // Everyone is well, so the removal is safe in itself. What the operator should know
        // is what the smaller control plane can survive afterwards.

        int remaining = voters.Count - 1;
        string? caution = IsSupportedSize(remaining) && remaining > 1
            ? null
            : $"This leaves {remaining} control plane{(remaining == 1 ? "" : "s")}, which cannot lose a single machine without stopping. Add a replacement soon.";

        return ControlPlaneDecision.Yes(caution);
    }

    /// <summary>
    /// An operator wants to restart a control plane. Its seat in etcd is kept, but for a few
    /// minutes it does not vote. So the question is the same as for a removal, asked about
    /// those few minutes: can the others still agree while this one is away?
    /// </summary>
    public static ControlPlaneDecision MayRestart(IReadOnlyList<EtcdMember> members, string memberId, bool anotherChangeIsRunning)
    {
        if (anotherChangeIsRunning)
        {
            return ControlPlaneDecision.No(OneAtATime);
        }

        EtcdMember? target = members.FirstOrDefault(m => m.Id == memberId);

        if (target is null)
        {
            return ControlPlaneDecision.No("That machine is not a member of this cluster's control plane.");
        }

        // A machine whose etcd is not answering takes nothing away by restarting, and the
        // restart may be what brings it back.

        if (!target.IsHealthy)
        {
            return ControlPlaneDecision.Yes();
        }

        // A machine that joined a moment ago is still copying the data from the others.
        // Taking one of them away now is a second change on top of an unfinished one.

        EtcdMember? learner = members.FirstOrDefault(m => m.IsLearner && m.Id != target.Id);

        if (learner is not null)
        {
            return ControlPlaneDecision.No(
                $"Control plane {learner.Hostname} is still joining. Wait until it has caught up before restarting another.");
        }

        List<EtcdMember> voters = members.Where(m => !m.IsLearner).ToList();
        int aliveMeanwhile = voters.Count(m => m.IsHealthy && m.Id != target.Id);

        if (aliveMeanwhile >= Majority(voters.Count))
        {
            return ControlPlaneDecision.Yes();
        }

        // The others cannot agree without this one. If that is because one of them is
        // already down, the restart would stop a cluster that is still answering: refuse,
        // and name the machine to deal with first.

        EtcdMember? deadOther = voters.FirstOrDefault(m => !m.IsHealthy);

        if (deadOther is not null)
        {
            return ControlPlaneDecision.No(
                $"Restarting {target.Hostname} would leave {aliveMeanwhile} of {voters.Count} control planes answering, because {deadOther.Hostname} is not answering. Bring {deadOther.Hostname} back or remove it first.");
        }

        // Everyone is well; the control plane is simply too small to spare a machine. There
        // is no other way to restart it, so it is allowed, and the operator is told the price.

        return ControlPlaneDecision.Yes(
            $"This cluster has {voters.Count} control plane{(voters.Count == 1 ? "" : "s")}, which cannot spare one. While {target.Hostname} restarts the cluster's API does not answer, and nothing can be deployed or changed until it is back. What already runs keeps running.");
    }

    private const string OneAtATime =
        "Another change to this cluster's control plane is still running. Control-plane changes run one at a time.";
}
