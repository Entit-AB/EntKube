using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Services;

/// <summary>
/// Where Istio publishes its charts and images today — and the places it used to, which no longer answer.
///
/// <para><b>The move.</b> On 2026-12-16 at 15:00 UTC Istio permanently shut the Google-hosted places it
/// published from (https://istio.io/latest/blog/2026/retirement-of-gcp/, istio/istio#61467): the chart
/// repository at istio-release.storage.googleapis.com, and the image registries registry.istio.io/release
/// and gcr.io/istio-release. All of them now answer 403. Charts are at blob.istio.io (which redirects to
/// istio-release.r2.istio.io, so anything that allowlists hosts needs both); images are on Docker Hub
/// only, as docker.io/istio.</para>
///
/// <para><b>Why this is more than a catalog edit.</b> A component remembers the chart repository it was
/// registered with, so every cluster installed before the move still says the old bucket — production's
/// rows do. And istiod, given no hub, falls back to its chart's default, which is the retired registry:
/// the next time production's pods moved to fresh nodes, istiod and both ingress gateways sat in
/// ImagePullBackOff for nine hours. So every helm run of a component passes through
/// <see cref="MoveOffRetiredLocations"/> on its way to the cluster, and a retired location gives way to
/// its replacement there — whatever row, blueprint or import the command was built from.</para>
/// </summary>
public static class IstioReleaseLocations
{
    /// <summary>Istio's chart repository since the move (a classic Helm repository with an index.yaml).</summary>
    public const string ChartRepositoryUrl = "https://blob.istio.io/istio-release/charts";

    /// <summary>The one registry Istio publishes its images to since the move.</summary>
    public const string ImageHub = "docker.io/istio";

    private const string RetiredChartHost = "istio-release.storage.googleapis.com";

    private static readonly string[] RetiredImageHubs = ["registry.istio.io/release", "gcr.io/istio-release"];

    /// <summary>
    /// The repository a chart should be fetched from: Istio's new home when <paramref name="repoUrl"/> is the
    /// retired bucket, and otherwise exactly what was given — another chart repository, a private mirror or
    /// an OCI registry is somebody's choice and is not second-guessed.
    /// </summary>
    public static string? ChartRepository(string? repoUrl)
    {
        // Only a web address on the retired bucket counts, written however it was stored — with a trailing
        // slash, in capitals, or over plain http.
        if (!Uri.TryCreate(repoUrl?.Trim(), UriKind.Absolute, out Uri? address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            return repoUrl;
        }

        bool retired = address.Host.Equals(RetiredChartHost, StringComparison.OrdinalIgnoreCase)
            && address.AbsolutePath.TrimEnd('/').Equals("/charts", StringComparison.OrdinalIgnoreCase);

        return retired ? ChartRepositoryUrl : repoUrl;
    }

    /// <summary>
    /// Takes a helm run that is about to be sent to a cluster off every location Istio has retired. Changes
    /// the command in place, because it is the command that is run.
    /// </summary>
    public static void MoveOffRetiredLocations(HelmCommand command)
    {
        // The chart is fetched from Istio's new home. The repository and the chart reference built from it
        // both carry the address, so both move.
        command.RepoUrl = ChartRepository(command.RepoUrl);
        command.ChartReference = ChartReferenceAtCurrentRepository(command.ChartReference);

        // Only an install or an upgrade hands values to helm — an uninstall takes none and would refuse
        // the flag — and only istiod decides where Istio's images come from.
        bool installs = command.Operation.StartsWith("upgrade", StringComparison.Ordinal)
            || command.Operation.StartsWith("install", StringComparison.Ordinal);

        if (!installs || !ChartName(command.ChartReference).Equals("istiod", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // istiod pulls from Docker Hub unless an operator pointed it somewhere that still works.
        string? values = WithCurrentImageHub(command.ValuesYaml);

        if (!ReferenceEquals(values, command.ValuesYaml))
        {
            command.ValuesYaml = values;
            command.HasValues = true;
        }
    }

    /// <summary>
    /// A chart reference of the form <c>{repository}/{chart}</c>, with the repository moved when it is the
    /// retired one. A bare chart name or a local path has no repository in it and is returned as it is.
    /// </summary>
    private static string? ChartReferenceAtCurrentRepository(string? chartReference)
    {
        int lastSlash = chartReference?.LastIndexOf('/') ?? -1;

        if (lastSlash <= 0)
        {
            return chartReference;
        }

        string repository = chartReference![..lastSlash];
        string chart = chartReference[(lastSlash + 1)..];
        string? current = ChartRepository(repository);

        return current == repository ? chartReference : $"{current}/{chart}";
    }

    private static string ChartName(string? chartReference) =>
        chartReference?[(chartReference.LastIndexOf('/') + 1)..] ?? "";

    /// <summary>
    /// istiod's values with <c>global.hub</c> set to Docker Hub — when they name no hub (the chart's default
    /// is the retired registry) or name a retired one. A hub anybody set to anything else, a private mirror
    /// most of all, is left alone, and so are values that cannot be read: rewriting those would replace the
    /// whole document, and helm will refuse them with its own, better error.
    /// </summary>
    private static string? WithCurrentImageHub(string? values)
    {
        if (!CanBeRead(values))
        {
            return values;
        }

        string? hub = YamlFormMerger.ExtractValue(values ?? "", "global.hub");

        if (!string.IsNullOrWhiteSpace(hub) && !IsRetiredHub(hub))
        {
            return values;
        }

        return YamlFormMerger.MergeFormValues(values ?? "", new Dictionary<string, string> { ["global.hub"] = ImageHub });
    }

    private static bool IsRetiredHub(string hub) =>
        RetiredImageHubs.Any(retired => hub.Trim().TrimEnd('/').Equals(retired, StringComparison.OrdinalIgnoreCase));

    private static bool CanBeRead(string? values)
    {
        if (string.IsNullOrWhiteSpace(values))
        {
            return true;
        }

        try
        {
            YamlStream stream = new();
            stream.Load(new StringReader(values));

            return stream.Documents.Count == 0 || stream.Documents[0].RootNode is YamlMappingNode;
        }
        catch (YamlException)
        {
            return false;
        }
    }
}
