using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// Which pod EntKube sends a MongoDB admin script to.
///
/// <para>Every script went to pod 0 of the replica set, on the assumption that it is the primary.
/// It is only the primary until the first election that goes the other way: a restart, an upgrade,
/// a node drained. After that every write (creating a database's owner, rotating its password,
/// dropping it) came back "not primary". That was reproduced live on kind (see
/// <c>MongoLiveTests</c>).</para>
///
/// <para>Now EntKube first asks the replica set which member is the primary (<c>db.hello()</c>,
/// which any member answers without a login) and sends the script to that member's pod. These
/// tests cover how the answer becomes a pod name. When the answer can't be used, the script goes
/// to pod 0, as before.</para>
/// </summary>
public class MongoPrimaryPodTests
{
    [Theory]
    [InlineData("app-mongo-1.app-mongo-svc.databases.svc.cluster.local:27017", "app-mongo-1")]
    [InlineData("app-mongo-2.app-mongo-svc.databases.svc.cluster.local:27017\n", "app-mongo-2")]
    [InlineData("app-mongo-0.app-mongo-svc.databases.svc.cluster.local:27017", "app-mongo-0")]
    [InlineData("app-mongo-12:27017", "app-mongo-12")]
    public void The_script_goes_to_the_pod_of_the_member_the_replica_set_calls_primary(string answer, string pod)
    {
        KubernetesClientFactory.MongoPodForPrimary("app-mongo", answer).Should().Be(pod);
    }

    /// <summary>
    /// mongosh's own prompt or warnings may come before the answer, so the answer is the last line
    /// it printed.
    /// </summary>
    [Fact]
    public void The_answer_is_the_last_line_mongosh_printed()
    {
        string printed = "Current Mongosh Log ID: 6764f0\napp-mongo-1.app-mongo-svc.databases.svc.cluster.local:27017\n";

        KubernetesClientFactory.MongoPodForPrimary("app-mongo", printed).Should().Be("app-mongo-1");
    }

    /// <summary>
    /// The pod name goes onto kubectl's command line. So EntKube only accepts an answer that names
    /// one of this replica set's own pods. Anything else (no primary during an election, a member
    /// of some other set, an empty answer) sends the script to pod 0, as before.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("undefined")]
    [InlineData("other-mongo-1.other-mongo-svc.databases.svc.cluster.local:27017")]
    [InlineData("app-mongo-arbiter-0.app-mongo-svc.databases.svc.cluster.local:27017")]
    [InlineData("app-mongo-.app-mongo-svc.databases.svc.cluster.local:27017")]
    [InlineData("app-mongo-1 --kubeconfig=/etc/x.app-mongo-svc:27017")]
    [InlineData("10.0.0.7:27017")]
    public void An_answer_that_names_none_of_the_replica_sets_pods_falls_back_to_pod_zero(string? answer)
    {
        KubernetesClientFactory.MongoPodForPrimary("app-mongo", answer).Should().Be("app-mongo-0");
    }

    /// <summary>
    /// The replica set's name is matched as written, not as a pattern. Otherwise a set called
    /// "app.mongo" would accept another set's member, "appXmongo-1".
    /// </summary>
    [Fact]
    public void The_replica_sets_name_is_matched_as_written()
    {
        KubernetesClientFactory.MongoPodForPrimary("app.mongo", "appXmongo-1.svc:27017").Should().Be("app.mongo-0");
    }
}
