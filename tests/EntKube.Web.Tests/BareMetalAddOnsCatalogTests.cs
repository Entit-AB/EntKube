using System.Diagnostics;
using EntKube.Web.Services;
using FluentAssertions;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Tests;

/// <summary>
/// What a cluster on its own machines lacks that a cloud hands out: addresses for LoadBalancer
/// Services (MetalLB and its address pool) and somewhere to put volumes (local-path-provisioner,
/// Longhorn).
/// </summary>
public class BareMetalAddOnsCatalogTests
{
    [Fact]
    public void MetalLB_is_pinned_and_announces_on_layer_two_only()
    {
        // The chart's default also deploys a routing daemon (frr-k8s) on every node. Announcing
        // addresses on the local network needs none of it, and a routing daemon nobody configured
        // is one more privileged thing running on every machine.
        CatalogEntry entry = ComponentCatalog.GetByKey("metallb")!;

        entry.ComponentType.Should().Be("HelmChart");
        entry.HelmRepoUrl.Should().Be("https://metallb.github.io/metallb");
        entry.HelmChartVersion.Should().Be("0.16.2");
        YamlFormMerger.ExtractValue(entry.DefaultValues!, "frrk8s.enabled").Should().Be("false");
        YamlFormMerger.ExtractValue(entry.DefaultValues!, "speaker.frr.enabled").Should().Be("false");
    }

    [Theory]
    [InlineData("metallb")]
    [InlineData("longhorn")]
    public void A_component_that_needs_the_host_asks_for_a_namespace_that_admits_it(string key)
    {
        // Talos and hardened kubeadm clusters enforce the "baseline" pod security level on every
        // namespace but kube-system. A speaker on the host network, or a storage engine that
        // mounts host paths, is refused there: the install "succeeds" and no pod ever starts.
        ComponentCatalog.GetByKey(key)!.PodSecurity.Should().Be("privileged");
    }

    [Fact]
    public void Most_components_ask_for_nothing_special_of_their_namespace()
    {
        ComponentCatalog.GetByKey("cert-manager")!.PodSecurity.Should().BeNull();
    }

    [Fact]
    public void The_namespace_manifest_for_a_privileged_component_carries_the_enforce_label()
    {
        string manifest = ComponentLifecycleService.NamespaceAdmitting("metallb-system", "privileged");

        YamlMappingNode root = (YamlMappingNode)LoadYaml(manifest);
        root["kind"].ToString().Should().Be("Namespace");
        Map(root, "metadata")["name"].ToString().Should().Be("metallb-system");
        Map(Map(root, "metadata"), "labels")["pod-security.kubernetes.io/enforce"].ToString()
            .Should().Be("privileged");
    }

    [Fact]
    public void The_address_pool_is_one_manifest_holding_the_pool_and_its_announcement()
    {
        // A pool that nothing announces assigns addresses nobody can reach. Keeping the two objects
        // in one component means there is no state in which only one of them was applied.
        CatalogEntry entry = ComponentCatalog.GetByKey("metallb-address-pool")!;

        entry.ComponentType.Should().Be("Manifest");
        entry.Dependencies.Should().Equal("metallb");

        YamlMappingNode list = (YamlMappingNode)LoadYaml(entry.DefaultValues!);
        list["kind"].ToString().Should().Be("List");

        List<string> kinds = ((YamlSequenceNode)list["items"]).Children
            .Select(item => ((YamlMappingNode)item)["kind"].ToString())
            .ToList();
        kinds.Should().Equal("IPAddressPool", "L2Advertisement");
    }

    [Fact]
    public void The_address_pool_is_detected_by_a_pool_that_exists_not_by_the_crd()
    {
        // The CRD arrives with MetalLB itself; its presence says nothing about a pool.
        CatalogEntry entry = ComponentCatalog.GetByKey("metallb-address-pool")!;

        entry.DetectionCrds.Should().BeEmpty();
        entry.DetectionResource.Should().NotBeNull();
        entry.DetectionResource!.Plural.Should().Be("ipaddresspools");
    }

    [Fact]
    public void An_address_pool_nobody_filled_in_hands_out_no_addresses()
    {
        // There is no safe default range: any address we invented could belong to a machine on
        // the operator's network.
        CatalogEntry entry = ComponentCatalog.GetByKey("metallb-address-pool")!;
        ComponentFormField field = entry.FormFields.Single(f => f.Key == "addresses");

        field.DefaultValue.Should().BeNull();
        YamlFormMerger.ExtractValue(entry.DefaultValues!, field.YamlPath).Should().BeNull();
    }

    [Fact]
    public void The_address_range_the_operator_types_lands_in_the_pool_and_reads_back()
    {
        CatalogEntry entry = ComponentCatalog.GetByKey("metallb-address-pool")!;
        ComponentFormField field = entry.FormFields.Single(f => f.Key == "addresses");

        string merged = CatalogComponentRegistrar.MergeFormValues(
            entry, new Dictionary<string, string> { ["addresses"] = "192.168.10.240-192.168.10.250" }, []);

        YamlMappingNode pool = (YamlMappingNode)((YamlSequenceNode)((YamlMappingNode)LoadYaml(merged))["items"]).Children[0];
        ((YamlSequenceNode)Map(pool, "spec")["addresses"]).Children.Select(a => a.ToString())
            .Should().Equal("192.168.10.240-192.168.10.250");
        YamlFormMerger.ExtractValue(merged, field.YamlPath).Should().Be("192.168.10.240-192.168.10.250");
    }

    [Fact]
    public void The_local_volume_provisioner_is_pinned_to_a_release_tag()
    {
        CatalogEntry entry = ComponentCatalog.GetByKey("local-path-provisioner")!;

        entry.ComponentType.Should().Be("ManifestUrl");
        entry.HelmRepoUrl.Should().Be(
            "https://raw.githubusercontent.com/rancher/local-path-provisioner/v0.0.38/deploy/local-path-storage.yaml");
        entry.DetectionResource.Should().NotBeNull();
        entry.DetectionResource!.Plural.Should().Be("storageclasses");
        entry.DetectionResource.Matches.Should().Be("rancher.io/local-path");
    }

    /// <summary>
    /// The three corrections to the released manifest, run through the real kustomize in kubectl
    /// against the shape of that release, so a patch that no longer applies fails here.
    /// </summary>
    [Fact]
    public async Task The_local_volume_provisioner_keeps_volumes_under_var_as_the_default_class_in_a_namespace_that_admits_it()
    {
        CatalogEntry entry = ComponentCatalog.GetByKey("local-path-provisioner")!;
        DirectoryInfo dir = Directory.CreateTempSubdirectory("local-path-kustomize-");

        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "release.yaml"), ReleasedLocalPath);
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "kustomization.yaml"),
                KubernetesClientFactory.BuildKustomization("release.yaml", entry.ManifestPatches));

            List<YamlMappingNode> objects = LoadAll(await KustomizeAsync(dir.FullName));

            // /opt is read-only on Talos; /var is the one place every supported base lets us write.
            YamlMappingNode config = objects.Single(o => o["kind"].ToString() == "ConfigMap");
            string configJson = Map(config, "data")["config.json"].ToString();
            configJson.Should().Contain("/var/local-path-provisioner").And.NotContain("/opt/");
            // The scripts that create and remove a volume's directory are not ours to rewrite.
            Map(config, "data")["setup"].ToString().Should().Contain("mkdir");

            // The helper pod that creates each directory mounts a host path.
            YamlMappingNode ns = objects.Single(o => o["kind"].ToString() == "Namespace");
            Map(Map(ns, "metadata"), "labels")["pod-security.kubernetes.io/enforce"].ToString()
                .Should().Be("privileged");

            // Without a default class, a claim that names none stays Pending for ever.
            YamlMappingNode storageClass = objects.Single(o => o["kind"].ToString() == "StorageClass");
            Map(Map(storageClass, "metadata"), "annotations")["storageclass.kubernetes.io/is-default-class"].ToString()
                .Should().Be("true");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Longhorn_is_pinned_to_a_stable_release_and_offers_the_replica_count()
    {
        CatalogEntry entry = ComponentCatalog.GetByKey("longhorn")!;

        entry.HelmRepoUrl.Should().Be("https://charts.longhorn.io");
        entry.HelmChartVersion.Should().Be("1.12.2");
        entry.DetectionCrds.Should().Contain("volumes.longhorn.io");

        ComponentFormField replicas = entry.FormFields.Single(f => f.Key == "replica-count");
        replicas.YamlPath.Should().Be("persistence.defaultClassReplicaCount");
        YamlFormMerger.ExtractValue(entry.DefaultValues!, replicas.YamlPath).Should().Be(replicas.DefaultValue);
    }

    [Fact]
    public void Longhorn_says_what_the_machines_must_have_before_it_is_installed()
    {
        // Its engine talks iSCSI through the host. On a machine without it every volume fails to
        // attach, long after the install reported success.
        ComponentCatalog.GetByKey("longhorn")!.Description.Should().Contain("iSCSI");
    }

    [Fact]
    public void The_new_components_are_found_by_their_release_names()
    {
        ComponentCatalog.FindByRelease("longhorn", null)!.Key.Should().Be("longhorn");
        ComponentCatalog.FindByRelease("metallb", null)!.Key.Should().Be("metallb");
    }

    // The objects of v0.0.38's deploy/local-path-storage.yaml that the patches touch, as released.
    private const string ReleasedLocalPath = """
        apiVersion: v1
        kind: Namespace
        metadata:
          name: local-path-storage
        ---
        apiVersion: storage.k8s.io/v1
        kind: StorageClass
        metadata:
          name: local-path
        provisioner: rancher.io/local-path
        volumeBindingMode: WaitForFirstConsumer
        reclaimPolicy: Delete
        ---
        kind: ConfigMap
        apiVersion: v1
        metadata:
          name: local-path-config
          namespace: local-path-storage
        data:
          config.json: |-
            {
                    "nodePathMap":[
                    {
                            "node":"DEFAULT_PATH_FOR_NON_LISTED_NODES",
                            "paths":["/opt/local-path-provisioner"]
                    }
                    ]
            }
          setup: |-
            #!/bin/sh
            set -eu
            mkdir -m 0777 -p "$VOL_DIR"
          teardown: |-
            #!/bin/sh
            set -eu
            rm -rf "$VOL_DIR"
        """;

    private static async Task<string> KustomizeAsync(string directory)
    {
        ProcessStartInfo start = new("kubectl", ["kustomize", directory])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, await stderr);
        return await stdout;
    }

    private static List<YamlMappingNode> LoadAll(string yaml)
    {
        YamlStream stream = [];
        stream.Load(new StringReader(yaml));
        return stream.Documents.Select(d => (YamlMappingNode)d.RootNode).ToList();
    }

    private static YamlNode LoadYaml(string yaml)
    {
        YamlStream stream = [];
        stream.Load(new StringReader(yaml));
        return stream.Documents[0].RootNode;
    }

    private static YamlMappingNode Map(YamlMappingNode node, string key) => (YamlMappingNode)node[key];
}
