using EntKube.Web.Data;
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

    // ──────── What a new cluster is given without being asked twice ────────

    [Theory]
    [InlineData(1, BareMetalStorage.LocalVolumes)]
    [InlineData(3, BareMetalStorage.Replicated)]
    [InlineData(5, BareMetalStorage.Replicated)]
    public void Volumes_are_suggested_from_how_many_control_planes_the_cluster_is_meant_to_have(int controlPlanes, BareMetalStorage expected)
    {
        // One control plane is a small cluster: a volume copied to machines it does not have is
        // weight for nothing. Three is a cluster meant to lose a machine and carry on, and its
        // volumes should too.
        BareMetalPlan.SuggestedVolumes(controlPlanes).Should().Be(expected);
    }

    [Fact]
    public void The_Talos_image_for_replicated_volumes_is_the_factory_image_of_the_Talos_version_EntKube_drives()
    {
        // The schematic is the image factory's name for "stock Talos plus iscsi-tools and
        // util-linux-tools". It was asked of the factory, which answers the same for the same
        // list every time.
        BareMetalPlan.TalosImageForReplicatedVolumes.Should().Be(
            "factory.talos.dev/metal-installer/613e1592b2da41ae5e265e8789429f22e121aab91cb4deb6bc3c0b6262961245:" + BareMetalPlan.TalosVersion);
    }

    [Fact]
    public void The_Talos_version_is_the_one_the_image_carries_talosctl_for()
    {
        // The machines are installed from an image of this version and driven by the talosctl
        // in EntKube's own image. Two different versions would be a cluster nobody tested.
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Dockerfile")))
        {
            directory = directory.Parent;
        }

        string dockerfile = File.ReadAllText(Path.Combine(directory!.FullName, "Dockerfile"));

        dockerfile.Should().Contain($"ARG TALOSCTL_VERSION={BareMetalPlan.TalosVersion}");
    }

    [Fact]
    public void A_plan_with_nothing_in_it_has_no_problems()
    {
        BareMetalPlan.Problems(null, BareMetalStorage.None, ["10.0.0.21"]).Should().BeEmpty();
    }

    [Fact]
    public void A_plan_whose_addresses_include_the_first_machine_is_refused_before_anything_is_built()
    {
        IReadOnlyList<string> problems = BareMetalPlan.Problems("10.0.0.20-10.0.0.30", BareMetalStorage.LocalVolumes, ["10.0.0.21", "10.0.0.10"]);

        problems.Should().ContainSingle().Which.Should().Contain("10.0.0.21");
    }

    [Fact]
    public void A_plan_with_volumes_and_no_addresses_is_sound()
    {
        BareMetalPlan.Problems(" ", BareMetalStorage.Replicated, []).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Sqlite")]
    [InlineData("Postgres")]
    [InlineData("SqlServer")]
    public void Clusters_that_existed_before_volumes_could_be_chosen_have_none_planned(string provider)
    {
        // The column is new and not nullable, so every existing row is given a value by the
        // migration. That value is read back as a choice of volumes: anything but the name of
        // one, such as the empty string EF proposes, and the row cannot be loaded at all.
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Dockerfile")))
        {
            directory = directory.Parent;
        }

        string folder = Path.Combine(directory!.FullName, "src", "EntKube.Web", "Data", "Migrations", provider);
        string migration = File.ReadAllText(
            Directory.GetFiles(folder, "*_BareMetalClusterEssentials.cs").Should().ContainSingle().Subject);

        int column = migration.IndexOf("name: \"Volumes\"", StringComparison.Ordinal);
        column.Should().BeGreaterThan(0);
        migration[column..migration.IndexOf(");", column, StringComparison.Ordinal)]
            .Should().Contain($"defaultValue: \"{nameof(BareMetalStorage.None)}\"");
    }

    // ──────── The shared API address ────────

    [Fact]
    public void SharedApiAddress_IsSuggested_ForAnAddressSetAsideForTheCluster()
    {
        // A plain address that is not the first machine's: somebody has to answer on it.
        BareMetalPlan.SuggestsSharedApiAddress("https://10.0.0.10:6443", "10.0.0.21").Should().BeTrue();
    }

    [Theory]
    [InlineData("https://10.0.0.21:6443", "10.0.0.21", "first machine's own")]
    [InlineData("https://api.rack.example:6443", "10.0.0.21", "IPv4 address")]
    [InlineData("https://[fd00::10]:6443", "10.0.0.21", "IPv4 address")]
    [InlineData("https://10.0.0.10:8443", "10.0.0.21", "port 6443")]
    [InlineData("not an address", "10.0.0.21", "IPv4 address")]
    public void SharedApiAddress_IsNotSuggested_AndSaysWhy_WhenTheControlPlanesCouldNotShareIt(string endpoint, string firstMachine, string because)
    {
        // Act
        string? why = BareMetalPlan.WhyNotShareable(endpoint, firstMachine);

        // Assert
        why.Should().Contain(because);
        BareMetalPlan.SuggestsSharedApiAddress(endpoint, firstMachine).Should().BeFalse();
    }

    [Fact]
    public void KubeVip_IsNamedByVersion_SoEveryControlPlaneRunsTheOneThatWasTried()
    {
        BareMetalPlan.KubeVipImage.Should().MatchRegex(@"^ghcr\.io/kube-vip/kube-vip:v\d+\.\d+\.\d+$");
    }
}
