using System.Text.RegularExpressions;

namespace EntKube.Web.Services;

/// <summary>
/// What kind of workload a pod belongs to, as far as its name can tell.
///
/// A DaemonSet's pods and a Job's pods are named the same way — the owner's name and five generated
/// characters — so the name alone cannot tell them apart, and this says so rather than guessing.
/// </summary>
public enum LogWorkloadKind
{
    Deployment,
    StatefulSet,
    DaemonSetOrJob,
    CronJob,
    Pod,
}

/// <summary>One workload and the pods of it that were seen writing logs.</summary>
public sealed record LogWorkloadGroup(LogWorkload Workload, IReadOnlyList<string> Pods);

/// <summary>
/// The workload behind a set of pods: the Deployment, StatefulSet, DaemonSet, Job or CronJob an
/// operator thinks in when they say "show me the logs of the payments API".
///
/// A log line records the pod that wrote it and nothing about what owns that pod. But Kubernetes
/// names a pod after its owner in a fixed way for each kind, so the owner can be read back out of
/// the pod's name. That is what this type does, in both directions: from a pod name to its workload,
/// and from a workload to the question "which pods are yours?".
///
/// Reading the name, rather than recording the owner when the line arrives, means this works for
/// every line already stored, for clusters that ship to Loki, and for workloads that have since
/// been deleted — none of which a lookup against the live cluster could promise.
/// </summary>
public sealed partial record LogWorkload
{
    // Kubernetes draws its generated suffixes from an alphabet with no vowels, so that a generated
    // name can never spell a word. Matching any lowercase run instead would read "object-store" as a
    // pod of a workload called "object".
    private const string Generated = "[bcdfghjklmnpqrstvwxz2456789]";

    // What follows the owner's name in a pod's name, for each kind.
    private const string DeploymentTail = "-" + Generated + "{6,10}-" + Generated + "{5}";
    private const string CronJobTail = "-[0-9]{8}-" + Generated + "{5}";
    private const string StatefulSetTail = "-[0-9]+";
    private const string DaemonSetOrJobTail = "-" + Generated + "{5}";

    private LogWorkload(LogWorkloadKind? kind, string name)
    {
        Kind = kind;
        Name = name;
    }

    /// <summary>The kind, or null when whoever asked gave only a name and any kind will do.</summary>
    public LogWorkloadKind? Kind { get; }

    /// <summary>The workload's own name, as in its manifest.</summary>
    public string Name { get; }

    /// <summary>
    /// Makes a workload from a kind and a name someone chose. Null when the name could not be a
    /// Kubernetes name: it ends up inside a pattern sent to a log store, so anything that is not
    /// plainly a name is refused here, once, instead of being escaped at every place it is used.
    /// </summary>
    public static LogWorkload? TryCreate(LogWorkloadKind? kind, string? name)
    {
        if (string.IsNullOrEmpty(name) || !KubernetesName().IsMatch(name))
        {
            return null;
        }

        return new LogWorkload(kind, name);
    }

    /// <summary>
    /// Reads a pod's name back into the workload that owns it. Null when the text is not a pod name
    /// at all — a line shipped from outside Kubernetes belongs to no workload.
    /// </summary>
    public static LogWorkload? FromPod(string? pod)
    {
        if (string.IsNullOrEmpty(pod) || !KubernetesName().IsMatch(pod))
        {
            return null;
        }

        // The order matters, because the shapes overlap. A CronJob's pod carries its run time as
        // eight digits where a Deployment's carries a ReplicaSet hash, and digits are in the hash
        // alphabet too — so the more specific reading is tried first.
        Match cronJob = CronJobPod().Match(pod);

        if (cronJob.Success)
        {
            return new LogWorkload(LogWorkloadKind.CronJob, cronJob.Groups[1].Value);
        }

        Match deployment = DeploymentPod().Match(pod);

        if (deployment.Success)
        {
            return new LogWorkload(LogWorkloadKind.Deployment, deployment.Groups[1].Value);
        }

        Match statefulSet = StatefulSetPod().Match(pod);

        if (statefulSet.Success)
        {
            return new LogWorkload(LogWorkloadKind.StatefulSet, statefulSet.Groups[1].Value);
        }

        Match daemonSetOrJob = DaemonSetOrJobPod().Match(pod);

        if (daemonSetOrJob.Success)
        {
            return new LogWorkload(LogWorkloadKind.DaemonSetOrJob, daemonSetOrJob.Groups[1].Value);
        }

        // Nothing generated on the end: a pod somebody created by hand, which is its own workload.
        return new LogWorkload(LogWorkloadKind.Pod, pod);
    }

    /// <summary>
    /// Whether a pod belongs to this workload. This is the exact answer: the pod is read back into
    /// its workload and compared, so "api" never claims a pod of "api-gateway".
    /// </summary>
    public bool Owns(string? pod)
    {
        LogWorkload? owner = FromPod(pod);

        if (owner is null || owner.Name != Name)
        {
            return false;
        }

        return Kind is null || owner.Kind == Kind;
    }

    /// <summary>
    /// The pattern a pod's whole name must match to belong here — what a log store is asked, so it
    /// reads only this workload's lines instead of the whole namespace.
    ///
    /// It is written in the small part of regular-expression syntax that Lucene, Loki and .NET all
    /// read the same way, and without a single backslash, because Loki's query text treats one as
    /// the start of an escape. It may let through a rare pod <see cref="Owns"/> would not (a Job
    /// whose five generated characters all happen to be digits looks like a StatefulSet replica),
    /// so what comes back is still passed through <see cref="StreamsOf"/>.
    /// </summary>
    public string PodPattern
    {
        get
        {
            // A dot is the only character a Kubernetes name may hold that a pattern reads specially.
            string name = Name.Replace(".", "[.]");

            return Kind switch
            {
                LogWorkloadKind.Deployment => name + DeploymentTail,
                LogWorkloadKind.CronJob => name + CronJobTail,
                LogWorkloadKind.StatefulSet => name + StatefulSetTail,
                LogWorkloadKind.DaemonSetOrJob => name + DaemonSetOrJobTail,
                LogWorkloadKind.Pod => name,
                _ => $"{name}({DeploymentTail}|{CronJobTail}|{StatefulSetTail}|{DaemonSetOrJobTail})?",
            };
        }
    }

    /// <summary>
    /// Keeps only the streams whose pod belongs to this workload. The stores are asked for the
    /// workload already; this is what makes the answer exact whichever store gave it — including an
    /// in-cluster node old enough to ignore the question and answer with the whole namespace.
    /// </summary>
    public List<LokiLogStream> StreamsOf(IEnumerable<LokiLogStream> streams)
    {
        return [.. streams.Where(stream => Owns(stream.Labels.GetValueOrDefault("pod")))];
    }

    /// <summary>
    /// Sorts a list of pods into the workloads they belong to, for a picker: kinds in the order an
    /// operator expects, names alphabetically, each with its pods. Pods that belong to no workload
    /// are left out.
    /// </summary>
    public static IReadOnlyList<LogWorkloadGroup> Group(IEnumerable<string> pods)
    {
        return
        [
            .. pods
                .Select(pod => (Pod: pod, Workload: FromPod(pod)))
                .Where(pair => pair.Workload is not null)
                .GroupBy(pair => pair.Workload!)
                .OrderBy(group => group.Key.Kind)
                .ThenBy(group => group.Key.Name, StringComparer.Ordinal)
                .Select(group => new LogWorkloadGroup(
                    group.Key,
                    [.. group.Select(pair => pair.Pod).Distinct().OrderBy(pod => pod, StringComparer.Ordinal)])),
        ];
    }

    /// <summary>How a kind is named on screen.</summary>
    public static string KindLabel(LogWorkloadKind? kind) => kind switch
    {
        LogWorkloadKind.Deployment => "Deployment",
        LogWorkloadKind.StatefulSet => "StatefulSet",
        LogWorkloadKind.DaemonSetOrJob => "DaemonSet / Job",
        LogWorkloadKind.CronJob => "CronJob",
        LogWorkloadKind.Pod => "Pod",
        _ => "Workload",
    };

    // A DNS subdomain name, which is what Kubernetes requires of a pod and of everything that owns one.
    [GeneratedRegex("^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$")]
    private static partial Regex KubernetesName();

    [GeneratedRegex("^(.+)" + CronJobTail + "$")]
    private static partial Regex CronJobPod();

    [GeneratedRegex("^(.+)" + DeploymentTail + "$")]
    private static partial Regex DeploymentPod();

    [GeneratedRegex("^(.+)" + StatefulSetTail + "$")]
    private static partial Regex StatefulSetPod();

    [GeneratedRegex("^(.+)" + DaemonSetOrJobTail + "$")]
    private static partial Regex DaemonSetOrJobPod();
}
