using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;
using k8s.Models;

namespace EntKube.Web.Tests;

/// <summary>
/// The parts of "move the work off a machine before it restarts" that can be decided without
/// a cluster: which node belongs to a machine, and what a person is told when the node could
/// not be emptied. The rest is a call to <c>kubectl drain</c> and is looked at on real
/// machines in <see cref="TalosRestartDrainLiveTests"/>.
/// </summary>
public class NodeWorkBeforeARestartTests
{
    private static V1Node Node(string name, params string[] addresses) => new V1Node
    {
        Metadata = new V1ObjectMeta { Name = name },
        Status = new V1NodeStatus
        {
            Addresses = addresses.Select(a => new V1NodeAddress { Address = a, Type = "InternalIP" }).ToList()
        }
    };

    [Fact]
    public void NodeAt_FindsTheNodeThatCarriesTheMachinesAddress()
    {
        // Arrange — Talos names its nodes after nothing a person typed, so the address is the link.
        List<V1Node> nodes = [Node("talos-abc-123", "10.0.0.21"), Node("talos-def-456", "10.0.0.31", "talos-def-456")];

        // Act
        V1Node? found = NodeManagementService.NodeAt(nodes, "10.0.0.31");

        // Assert
        found!.Metadata.Name.Should().Be("talos-def-456");
    }

    [Fact]
    public void NodeAt_AnAddressNoNodeCarries_FindsNothing()
    {
        // Arrange — including a node that has not reported any address yet.
        List<V1Node> nodes = [Node("talos-abc-123", "10.0.0.21"), new V1Node { Metadata = new V1ObjectMeta { Name = "new" } }];

        // Act & Assert — and an address that only begins the same is another machine.
        NodeManagementService.NodeAt(nodes, "10.0.0.2").Should().BeNull();
    }

    [Fact]
    public void WhyNotEmptied_SaysWhatStoppedIt_NotEveryPodThatWasMovedFirst()
    {
        // Arrange — what kubectl prints when one pod may not be interrupted.
        string output = """
            node/talos-def-456 cordoned
            Warning: ignoring DaemonSet-managed Pods: kube-system/kube-flannel-x7x2p, kube-system/kube-proxy-9hbqd
            evicting pod shop/cart-7d9c5b6f4-abcde
            evicting pod shop/web-5f6d8c7b9-fghij
            pod/web-5f6d8c7b9-fghij evicted
            error when evicting pods/"cart-7d9c5b6f4-abcde" -n "shop" (will retry after 5s): Cannot evict pod as it would violate the pod's disruption budget.
            error when evicting pods/"cart-7d9c5b6f4-abcde" -n "shop" (will retry after 5s): Cannot evict pod as it would violate the pod's disruption budget.
            error when evicting pods/"cart-7d9c5b6f4-abcde" -n "shop" (will retry after 5s): Cannot evict pod as it would violate the pod's disruption budget.
            error when evicting pods/"cart-7d9c5b6f4-abcde" -n "shop" (will retry after 5s): Cannot evict pod as it would violate the pod's disruption budget.
            error: unable to drain node "talos-def-456" due to error: error when evicting pods/"cart-7d9c5b6f4-abcde" -n "shop": global timeout reached: 5m0s, continuing command...
            There are pending nodes to be drained:
            talos-def-456
            error when evicting pods/"cart-7d9c5b6f4-abcde" -n "shop": global timeout reached: 5m0s
            """;

        // Act
        string why = NodeManagementService.WhyNotEmptied(output);

        // Assert
        // kubectl tries again every five seconds for five minutes and ends on the timeout;
        // the reason is the line it kept repeating, and it is told once.
        why.Should().Contain("cart-7d9c5b6f4-abcde").And.Contain("disruption budget").And.Contain("timeout reached: 5m0s");
        System.Text.RegularExpressions.Regex.Matches(why, "disruption budget").Count.Should().Be(1);
        why.Should().StartWith("error when evicting pods/\"cart-7d9c5b6f4-abcde\" -n \"shop\" (will retry after 5s): Cannot evict pod", "what stopped it comes first");
        why.Should().NotContain("web-5f6d8c7b9-fghij").And.NotContain("kube-flannel").And.NotContain("cordoned").And.NotContain("pending nodes");
    }

    [Fact]
    public void DrainOutput_OfADrainThatFailed_KeepsTheReasonKubectlPrintedAsAnError()
    {
        // Arrange — as seen on a real cluster: the pods on one stream, the reason on the other.
        string stdout = "node/talos-def-456 cordoned\nevicting pod shop/web-5f6d8c7b9-fghij\n";
        string stderr = "error when evicting pods/\"web-5f6d8c7b9-fghij\" -n \"shop\": Cannot evict pod as it would violate the pod's disruption budget.\n";

        // Act
        string output = KubernetesClientFactory.DrainOutput(1, stdout, stderr);

        // Assert — and the reason comes last, where a reader of the end finds it.
        output.Should().StartWith("node/talos-def-456 cordoned").And.EndWith("disruption budget.");
        NodeManagementService.WhyNotEmptied(output).Should().Contain("disruption budget");
    }

    [Fact]
    public void DrainOutput_OfADrainThatWorked_IsWhatWasMoved_WithoutTheWarnings()
    {
        // Arrange — kubectl warns about DaemonSet pods on every drain.
        string output = KubernetesClientFactory.DrainOutput(0, "node/n1 drained\n", "Warning: ignoring DaemonSet-managed Pods: kube-system/kube-proxy-9hbqd\n");

        // Assert
        output.Should().Be("node/n1 drained");
    }

    [Fact]
    public void DrainOutput_OfADrainThatSaidNothingOrdinary_IsTheError()
    {
        KubernetesClientFactory.DrainOutput(1, "", "error: the server doesn't have a resource type \"nodes\"\n")
            .Should().Be("error: the server doesn't have a resource type \"nodes\"");
    }

    [Fact]
    public void WhyNotEmptied_WhenTwoPodsStoppedIt_NamesBoth_HoweverOftenTheFirstWasRepeated()
    {
        // Arrange — kubectl repeats its complaint about each pod every five seconds.
        string cart = "error when evicting pods/\"cart-1\" -n \"shop\" (will retry after 5s): Cannot evict pod as it would violate the pod's disruption budget.";
        string db = "error when evicting pods/\"db-0\" -n \"shop\" (will retry after 5s): Cannot evict pod as it would violate the pod's disruption budget.";
        string output = string.Join("\n", [cart, cart, cart, cart, db, cart, db, "error when evicting pods/\"db-0\" -n \"shop\": global timeout reached: 5m0s"]);

        // Act
        string why = NodeManagementService.WhyNotEmptied(output);

        // Assert
        why.Should().Contain("cart-1").And.Contain("db-0\" -n \"shop\" (will retry").And.Contain("global timeout");
    }

    [Fact]
    public void WhyNotEmptied_WhenNothingIsMarkedAsAnError_GivesTheLastThingsSaid()
    {
        // Arrange — something other than kubectl's usual complaint.
        string output = "node/n1 cordoned\nUnable to connect to the server: dial tcp 10.0.0.10:6443: i/o timeout\n";

        // Act & Assert
        NodeManagementService.WhyNotEmptied(output).Should().Be("Unable to connect to the server: dial tcp 10.0.0.10:6443: i/o timeout");
    }

    [Fact]
    public void WhyNotEmptied_WhenKubectlSaidNothingOfUse_SaysThat()
    {
        NodeManagementService.WhyNotEmptied("node/talos-def-456 cordoned\n").Should().Be("kubectl did not say why.");
    }

    [Fact]
    public void WhyNotEmptied_IsKeptShortEnoughToRead()
    {
        // Arrange — a node with hundreds of pods that all refuse.
        string output = string.Join("\n", Enumerable.Range(0, 3).Select(i => $"error when evicting pods/\"p{i}\": {new string('x', 400)}"));

        // Act & Assert
        NodeManagementService.WhyNotEmptied(output).Length.Should().BeLessThanOrEqualTo(501);
    }
}

/// <summary>
/// For the tests that build a <see cref="TalosClusterService"/> and never restart a machine:
/// a cluster where nothing can be moved and nothing needs opening.
/// </summary>
internal static class NodeWork
{
    public static Task<NodeEmptied> StaysWhereItIs(Guid tenantId, Guid clusterId, string address, CancellationToken ct) =>
        Task.FromResult(new NodeEmptied(WasAlreadyClosed: false, Problem: "this test has no cluster to move work in"));

    public static Task<string?> NothingToReopen(Guid tenantId, Guid clusterId, string address, CancellationToken ct) =>
        Task.FromResult<string?>(null);
}
