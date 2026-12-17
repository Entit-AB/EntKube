using EntKube.Web.Services;
using FluentAssertions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// What a custom Kyverno policy may be.
///
/// <para>The story: a custom policy is YAML someone with Governance: Manage types in, and applying
/// the environment's policies puts it, as written, into every app namespace on every cluster of the
/// environment. Nothing looked at what it was. A "policy" holding a ClusterRoleBinding to
/// cluster-admin was applied like any other — and a Kyverno policy that generates or mutates
/// resources acts with Kyverno's own service account, which can write well beyond the namespace.</para>
///
/// <para>So a custom policy is a <em>validating</em> policy and nothing else: one that admits or
/// refuses what is created, the job the page's custom-policy box describes. Everything else is
/// refused with the reason, before it is stored.</para>
/// </summary>
public class KyvernoCustomPolicyRulesTests
{
    private const string Validating = """
        apiVersion: policies.kyverno.io/v1
        kind: NamespacedValidatingPolicy
        metadata:
          name: require-team-label
        spec:
          validations:
            - expression: "has(object.metadata.labels.team)"
        """;

    private const string LegacyValidate = """
        apiVersion: kyverno.io/v1
        kind: Policy
        metadata:
          name: require-team-label
        spec:
          rules:
            - name: team
              match:
                any:
                  - resources:
                      kinds: [Pod]
              validate:
                message: "a team label is required"
                pattern:
                  metadata:
                    labels:
                      team: "?*"
        """;

    [Fact]
    public void WhyNotACustomPolicy_AcceptsAValidatingPolicy()
    {
        KyvernoPolicyService.WhyNotACustomPolicy(Validating).Should().BeNull();
        KyvernoPolicyService.WhyNotACustomPolicy(LegacyValidate).Should().BeNull();
    }

    [Fact]
    public void WhyNotACustomPolicy_AcceptsAnImageValidatingPolicy()
    {
        string images = """
            apiVersion: policies.kyverno.io/v1
            kind: NamespacedImageValidatingPolicy
            metadata:
              name: signed-images
            spec:
              matchImageReferences:
                - glob: "registry.example.test/*"
            """;

        KyvernoPolicyService.WhyNotACustomPolicy(images).Should().BeNull();
    }

    [Fact]
    public void WhyNotACustomPolicy_RefusesSomethingThatIsNotAPolicyAtAll()
    {
        string binding = """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRoleBinding
            metadata:
              name: everyone-is-admin
            roleRef:
              apiGroup: rbac.authorization.k8s.io
              kind: ClusterRole
              name: cluster-admin
            subjects:
              - kind: Group
                name: system:authenticated
            """;

        KyvernoPolicyService.WhyNotACustomPolicy(binding).Should().Contain("ClusterRoleBinding");
    }

    /// <summary>A policy beside something else is refused for the something else: every document counts.</summary>
    [Fact]
    public void WhyNotACustomPolicy_RefusesAPolicyCarryingAnotherDocument()
    {
        string smuggled = Validating + "\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: x\n";

        KyvernoPolicyService.WhyNotACustomPolicy(smuggled).Should().Contain("Secret");
    }

    [Theory]
    [InlineData("NamespacedMutatingPolicy")]
    [InlineData("NamespacedGeneratingPolicy")]
    [InlineData("NamespacedDeletingPolicy")]
    [InlineData("ValidatingPolicy")]
    public void WhyNotACustomPolicy_RefusesAKyvernoKindThatDoesMoreThanValidateOrIsClusterWide(string kind)
    {
        string yaml = $"apiVersion: policies.kyverno.io/v1\nkind: {kind}\nmetadata:\n  name: p\nspec: {{}}\n";

        KyvernoPolicyService.WhyNotACustomPolicy(yaml).Should().Contain(kind);
    }

    [Theory]
    [InlineData("mutate")]
    [InlineData("generate")]
    public void WhyNotACustomPolicy_RefusesALegacyPolicyRuleThatChangesResources(string action)
    {
        string yaml = $"""
            apiVersion: kyverno.io/v1
            kind: Policy
            metadata:
              name: p
            spec:
              rules:
                - name: r
                  {action}:
                    patchStrategicMerge: {"{}"}
            """;

        KyvernoPolicyService.WhyNotACustomPolicy(yaml).Should().Contain(action);
    }

    [Fact]
    public void WhyNotACustomPolicy_RefusesALegacyClusterPolicyAndPolicyExceptions()
    {
        KyvernoPolicyService.WhyNotACustomPolicy("apiVersion: kyverno.io/v1\nkind: ClusterPolicy\nmetadata:\n  name: p\n")
            .Should().Contain("ClusterPolicy");
        KyvernoPolicyService.WhyNotACustomPolicy("apiVersion: kyverno.io/v2\nkind: PolicyException\nmetadata:\n  name: p\n")
            .Should().Contain("PolicyException");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("kind: [unclosed")]
    [InlineData("just a sentence")]
    public void WhyNotACustomPolicy_RefusesYamlThatIsNotAResource(string yaml)
    {
        KyvernoPolicyService.WhyNotACustomPolicy(yaml).Should().NotBeNullOrWhiteSpace();
    }
    /// <summary>
    /// Detecting policies adopts a live policy it does not recognise as a custom one, and applying
    /// then puts that into every app namespace of the environment. So a live policy that changes
    /// resources is reported, not adopted — or detecting would be the way round the rule above.
    /// </summary>
    [Fact]
    public void ParseDiscoveredPolicies_ReportsALivePolicyThatMutatesInsteadOfAdoptingIt()
    {
        string json = """
            {"items":[
              {"apiVersion":"kyverno.io/v1","kind":"Policy","metadata":{"name":"add-sidecar"},
               "spec":{"rules":[{"name":"r","mutate":{"patchStrategicMerge":{}}}]}},
              {"apiVersion":"kyverno.io/v1","kind":"Policy","metadata":{"name":"team-label"},
               "spec":{"rules":[{"name":"r","validate":{"message":"m","pattern":{}}}]}}
            ]}
            """;
        List<EntKube.Web.Data.KyvernoPolicy> adopted = [];
        KyvernoDiscoveryResult result = new();

        KyvernoPolicyService.ParseDiscoveredPolicies(
            json, Guid.NewGuid(), Guid.NewGuid(), [], new HashSet<string>(), adopted, result);

        adopted.Select(p => p.Name).Should().Equal("team-label");
        result.Errors.Should().ContainSingle().Which.Should().Contain("add-sidecar").And.Contain("mutate");
    }
}
