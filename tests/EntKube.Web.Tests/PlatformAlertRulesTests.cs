using EntKube.Web.Services;
using FluentAssertions;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Tests;

/// <summary>
/// The alert rules EntKube ships with every kube-prometheus-stack, and how they reach an
/// install that was made before they existed.
///
/// <para>The expressions are pinned word for word. A rule that still parses but no longer
/// says what the incident review asked for is the failure worth catching here — on
/// 2026-11-30 an alert existed for a stuck rollout and simply did not fire.</para>
/// </summary>
public class PlatformAlertRulesTests
{
    private static string CatalogDefaults => ComponentCatalog.GetByKey("kube-prometheus-stack")!.DefaultValues!;

    private static YamlMappingNode Root(string yaml)
    {
        YamlStream stream = new YamlStream();
        stream.Load(new StringReader(yaml));

        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static YamlNode At(YamlNode node, params string[] path)
    {
        foreach (string step in path)
        {
            node = ((YamlMappingNode)node).Children[new YamlScalarNode(step)];
        }

        return node;
    }

    private static string? Text(YamlNode node, params string[] path)
    {
        YamlNode current = node;

        foreach (string step in path)
        {
            if (!((YamlMappingNode)current).Children.TryGetValue(new YamlScalarNode(step), out YamlNode? next))
            {
                return null;
            }

            current = next;
        }

        return ((YamlScalarNode)current).Value;
    }

    /// <summary>Every rule in EntKube's entry of a values document, by alert name.</summary>
    private static Dictionary<string, YamlNode> Rules(string valuesYaml)
    {
        YamlNode groups = At(Root(valuesYaml), "additionalPrometheusRulesMap", PlatformAlertRules.MapKey, "groups");

        return ((YamlSequenceNode)groups).Children
            .SelectMany(group => ((YamlSequenceNode)At(group, "rules")).Children)
            .ToDictionary(rule => Text(rule, "alert")!, rule => rule);
    }

    private static string OneLine(string? expr) =>
        string.Join(" ", (expr ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void ANewPrometheusStack_ShipsTheFivePlatformAlerts()
    {
        Rules(CatalogDefaults).Keys.Should().BeEquivalentTo(
            "DeploymentGenerationMismatch",
            "DeploymentReplicasUnavailable",
            "SelfHealRestart",
            "ControllerManagerLeaderFlapping",
            "RabbitMQQueueNoConsumers");
    }

    [Theory]
    [InlineData("DeploymentGenerationMismatch", "5m", "critical",
        "kube_deployment_metadata_generation != kube_deployment_status_observed_generation")]
    [InlineData("DeploymentReplicasUnavailable", "5m", "critical",
        "kube_deployment_spec_replicas > 0 and kube_deployment_status_replicas_available == 0")]
    [InlineData("SelfHealRestart", null, "warning",
        "increase(entkube_selfheal_restarts_total[10m]) > 0")]
    [InlineData("ControllerManagerLeaderFlapping", null, "warning",
        "(max_over_time(entkube_selfheal_controller_manager_leader_transitions[15m]) - min_over_time(entkube_selfheal_controller_manager_leader_transitions[15m])) > 3")]
    [InlineData("RabbitMQQueueNoConsumers", "5m", "critical",
        "max by (namespace, vhost, queue) (rabbitmq_detailed_queue_messages_ready{vhost=\"/flow\", queue=~\"activity\\\\..*\"}) > 0 "
        + "and "
        + "max by (namespace, vhost, queue) (rabbitmq_detailed_queue_consumers{vhost=\"/flow\", queue=~\"activity\\\\..*\"}) == 0")]
    public void EachAlert_SaysExactlyWhatWasAskedFor(string alert, string? wait, string severity, string expr)
    {
        YamlNode rule = Rules(CatalogDefaults)[alert];

        OneLine(Text(rule, "expr")).Should().Be(expr);
        Text(rule, "for").Should().Be(wait);
        Text(rule, "labels", "severity").Should().Be(severity);
    }

    [Theory]
    [InlineData("DeploymentGenerationMismatch")]
    [InlineData("DeploymentReplicasUnavailable")]
    public void TheDeploymentAlerts_CarryTheManualFix(string alert)
    {
        // Whoever is woken by this should not have to find the runbook to know the first move.
        Text(Rules(CatalogDefaults)[alert], "annotations", "description").Should().Contain(
            "kubectl rollout restart deployment/{{ $labels.deployment }} -n {{ $labels.namespace }}");
    }

    // ── Reaching installs that already exist ────────────────────────────────────────

    private const string OlderInstall = """
        grafana:
          enabled: true
        prometheus:
          prometheusSpec:
            retention: 30d
        """;

    [Fact]
    public void AnOlderInstall_IsGivenTheAlerts()
    {
        string repaired = YamlFormMerger.EnsurePlatformAlertRules(OlderInstall, CatalogDefaults);

        Rules(repaired).Should().HaveCount(5);
        Text(Root(repaired), "prometheus", "prometheusSpec", "retention").Should().Be("30d");
    }

    [Fact]
    public void AnInstallCarryingAnEarlierCopy_IsGivenTheCurrentOne()
    {
        // The entry is EntKube's. A stored copy must not freeze the rules at the version
        // that happened to be current on the day of the first apply.
        const string stale = """
            additionalPrometheusRulesMap:
              entkube-platform:
                groups:
                  - name: entkube-deployments
                    rules:
                      - alert: DeploymentGenerationMismatch
                        expr: vector(0)
            """;

        string repaired = YamlFormMerger.EnsurePlatformAlertRules(stale, CatalogDefaults);

        Rules(repaired).Should().HaveCount(5);
        Text(Rules(repaired)["DeploymentGenerationMismatch"], "expr").Should().NotBe("vector(0)");
    }

    [Fact]
    public void AnOperatorsOwnRules_AreLeftExactlyAsTheyAre()
    {
        const string withTheirOwn = """
            additionalPrometheusRulesMap:
              our-team:
                groups:
                  - name: ours
                    rules:
                      - alert: OursAlone
                        expr: up == 0
            """;

        YamlMappingNode map = (YamlMappingNode)At(
            Root(YamlFormMerger.EnsurePlatformAlertRules(withTheirOwn, CatalogDefaults)),
            "additionalPrometheusRulesMap");

        map.Children.Keys.Select(k => ((YamlScalarNode)k).Value).Should().BeEquivalentTo("our-team", "entkube-platform");
        Text(((YamlSequenceNode)At(((YamlSequenceNode)At(map, "our-team", "groups")).Children[0], "rules")).Children[0], "expr")
            .Should().Be("up == 0");
    }

    [Fact]
    public void AnInstallAlreadyCurrent_IsNotRewritten()
    {
        // No change, no diff: an apply that only re-serialises the values would show up as
        // drift on every component page.
        string once = YamlFormMerger.EnsurePlatformAlertRules(OlderInstall, CatalogDefaults);

        YamlFormMerger.EnsurePlatformAlertRules(once, CatalogDefaults).Should().BeSameAs(once);
    }
}
