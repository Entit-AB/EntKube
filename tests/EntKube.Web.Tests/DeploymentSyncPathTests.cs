using EntKube.Contracts.Delivery;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// Which way <c>SyncDeployment</c> applies a deployment, decided by what the deployment is.
///
/// <para><b>What was wrong.</b> The route applied stored manifests for every deployment. A Helm
/// deployment has none — its release is installed by Helm — so syncing one answered "No manifests
/// defined for this deployment" and an agent that had just changed a chart version had no way to
/// roll it out. The deployment page calls Helm for those; the API now does the same.</para>
///
/// <para>⚠️ Tested as a decision, with the two ways of applying handed in, because both of them
/// need a real cluster to get past their first line. What this does NOT cover is that the route
/// hands in the right two service calls — that wiring is one line each in the route.</para>
/// </summary>
public class DeploymentSyncPathTests
{
    private static async Task<string> PathTakenAsync(DeploymentType type)
    {
        List<string> taken = [];

        KubernetesOperationResult<string> result = await PublicApiEndpoints.SyncByTypeAsync(
            type,
            applyManifests: () =>
            {
                taken.Add("manifests");
                return Task.FromResult(KubernetesOperationResult<string>.Success("applied"));
            },
            upgradeRelease: () =>
            {
                taken.Add("helm");
                return Task.FromResult(KubernetesOperationResult<string>.Success("upgraded"));
            });

        return taken.Count == 0 ? $"none: {result.Error}" : string.Join(",", taken);
    }

    [Theory]
    [InlineData(DeploymentType.HelmChart)]
    [InlineData(DeploymentType.GitHelm)]
    public async Task A_chart_is_released_with_helm(DeploymentType type)
    {
        (await PathTakenAsync(type)).Should().Be("helm");
    }

    [Theory]
    [InlineData(DeploymentType.Yaml)]
    [InlineData(DeploymentType.Manual)]
    [InlineData(DeploymentType.GitYaml)]
    public async Task Yaml_is_applied_from_its_stored_manifests(DeploymentType type)
    {
        (await PathTakenAsync(type)).Should().Be("manifests");
    }

    /// <summary>
    /// An app-of-apps is a list of other deployments, with nothing of its own to apply. Saying so
    /// beats the "no manifests" error it used to produce, which sent the reader looking for
    /// manifests that were never meant to exist.
    /// </summary>
    [Fact]
    public async Task An_app_of_apps_is_not_applied_itself_and_says_why()
    {
        string taken = await PathTakenAsync(DeploymentType.GitAppOfApps);

        taken.Should().StartWith("none:");
        taken.Should().Contain("child deployments");
    }

    [Fact]
    public void Every_kind_of_deployment_has_a_way_to_be_synced()
    {
        // A new kind of deployment must be given a path deliberately, not fall into one.
        Enum.GetValues<DeploymentType>().Should().BeEquivalentTo(
        [
            DeploymentType.Manual, DeploymentType.Yaml, DeploymentType.HelmChart,
            DeploymentType.GitYaml, DeploymentType.GitHelm, DeploymentType.GitAppOfApps,
        ]);
    }
}
