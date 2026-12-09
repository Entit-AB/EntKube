using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The essentials a cluster on its own machines is given after it exists: load-balancer addresses,
/// volumes, and the usual ingress and monitoring on top of them.
/// </summary>
public class BareMetalBaselineTests
{
    private static readonly BareMetalEssentials Everything = new(
        AddressRange: "192.168.10.240-192.168.10.250",
        Storage: BareMetalStorage.LocalVolumes,
        IngressAndTls: true,
        Observability: true,
        SelfHealing: true);

    [Fact]
    public void Every_step_names_a_component_the_catalog_has()
    {
        foreach (BareMetalStorage storage in Enum.GetValues<BareMetalStorage>())
        {
            foreach (BaselineStep step in BareMetalBaseline.BuildSteps(Everything with { Storage = storage }))
            {
                ComponentCatalog.GetByKey(step.CatalogKey).Should().NotBeNull($"'{step.CatalogKey}' is installed by the baseline");
            }
        }
    }

    [Fact]
    public void The_load_balancer_and_volumes_come_before_what_needs_them()
    {
        // Traefik's Service waits for an address; Prometheus waits for a volume. Installed first,
        // each would sit out its whole timeout and fail the run.
        List<string> keys = BareMetalBaseline.BuildSteps(Everything).Select(s => s.CatalogKey).ToList();

        keys.Should().Equal(
            "metallb", "metallb-address-pool", "local-path-provisioner",
            "cert-manager", "traefik", "kube-prometheus-stack", "entkube-selfheal");
    }

    [Fact]
    public void The_address_range_reaches_the_pool_step()
    {
        BaselineStep pool = BareMetalBaseline.BuildSteps(Everything).Single(s => s.CatalogKey == "metallb-address-pool");

        pool.Parameters.Should().Contain("addresses", "192.168.10.240-192.168.10.250");
    }

    [Fact]
    public void Without_an_address_range_no_load_balancer_is_installed()
    {
        BareMetalEssentials choice = Everything with { AddressRange = " ", IngressAndTls = false };

        BareMetalBaseline.BuildSteps(choice).Select(s => s.CatalogKey)
            .Should().NotContain(["metallb", "metallb-address-pool"]);
    }

    [Fact]
    public void Replicated_volumes_install_longhorn_with_the_chosen_number_of_copies()
    {
        BareMetalEssentials choice = Everything with { Storage = BareMetalStorage.Replicated, VolumeCopies = 2 };

        List<BaselineStep> steps = BareMetalBaseline.BuildSteps(choice).ToList();

        steps.Select(s => s.CatalogKey).Should().Contain("longhorn").And.NotContain("local-path-provisioner");
        steps.Single(s => s.CatalogKey == "longhorn").Parameters.Should().Contain("replica-count", "2");
    }

    [Fact]
    public void A_cluster_with_no_worker_machines_announces_from_its_control_planes()
    {
        // Control planes are normally kept out of load balancing. With nothing else in the
        // cluster, that leaves no machine to answer for an address.
        BareMetalEssentials choice = Everything with { AnnounceFromControlPlanes = true };

        BareMetalBaseline.BuildSteps(choice).Single(s => s.CatalogKey == "metallb")
            .Parameters.Should().Contain("announce-from-control-planes", "true");
    }

    [Fact]
    public void A_sound_choice_has_no_problems()
    {
        BareMetalBaseline.Problems(Everything, ["192.168.10.11", "192.168.10.12", "k8s.example.com"]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("192.168.10.240")]                 // one address is not a range
    [InlineData("192.168.10.250-192.168.10.240")]  // backwards
    [InlineData("192.168.10.240-banana")]
    [InlineData("192.168.10.0/33")]
    [InlineData("fd00::10-fd00::20")]              // the pool is announced by ARP: IPv4 only
    public void A_range_that_cannot_be_read_is_refused(string range)
    {
        BareMetalBaseline.Problems(Everything with { AddressRange = range }, [])
            .Should().ContainSingle().Which.Should().Contain("address range");
    }

    [Theory]
    [InlineData("192.168.10.240-192.168.10.250", "192.168.10.245")]
    [InlineData("192.168.10.240/28", "192.168.10.255")]
    [InlineData("192.168.10.240-192.168.10.250", "192.168.10.240")]
    public void A_range_that_includes_a_machine_or_the_api_address_is_refused(string range, string inUse)
    {
        // MetalLB would answer for that address too, and whichever answered first would win.
        BareMetalBaseline.Problems(Everything with { AddressRange = range }, ["192.168.10.11", inUse])
            .Should().ContainSingle().Which.Should().Contain(inUse);
    }

    [Fact]
    public void Ingress_without_a_load_balancer_is_refused()
    {
        BareMetalEssentials choice = Everything with { AddressRange = null };

        BareMetalBaseline.Problems(choice, []).Should().ContainSingle().Which.Should().Contain("ingress");
    }

    [Fact]
    public void Monitoring_without_volumes_is_refused()
    {
        BareMetalEssentials choice = Everything with { Storage = BareMetalStorage.None };

        BareMetalBaseline.Problems(choice, []).Should().ContainSingle().Which.Should().Contain("volume");
    }

    [Fact]
    public void Choosing_nothing_is_refused()
    {
        BareMetalEssentials nothing = new(null, BareMetalStorage.None, false, false, false);

        BareMetalBaseline.Problems(nothing, []).Should().ContainSingle().Which.Should().Contain("Nothing");
    }

    [Theory]
    [InlineData("10.0.0.8-10.0.0.9", "10.0.0.8", "10.0.0.9")]
    [InlineData("10.0.0.16/30", "10.0.0.16", "10.0.0.19")]
    [InlineData(" 10.0.0.8 - 10.0.0.9 ", "10.0.0.8", "10.0.0.9")]
    public void A_range_is_read_as_its_first_and_last_address(string range, string first, string last)
    {
        BareMetalBaseline.TryReadRange(range, out System.Net.IPAddress? from, out System.Net.IPAddress? to).Should().BeTrue();

        from!.ToString().Should().Be(first);
        to!.ToString().Should().Be(last);
    }
}
