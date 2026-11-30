using EntKube.Web.Components.Pages.Shared;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The resource tree on the app page shows a Secret's YAML with its values blanked. A Secret that
/// <c>kubectl apply</c> wrote — which is how EntKube applies manifests — also carries the whole
/// Secret, values and all, in its <c>last-applied-configuration</c> annotation. Blanking the data
/// and leaving that annotation showed every value anyway.
///
/// <para>The Manifests tab shows the manifests EntKube stores for a deployment, and a stored
/// Secret manifest holds its values in the clear. On the tenant page somebody who may open
/// deployments, but may not see secret values, is shown it blanked the same way.</para>
/// </summary>
public class AppPageSecretYamlTests
{
    // What `kubectl get secret -o yaml` returns for a Secret that client-side apply wrote: the
    // data, and the same data again inside the annotation, as JSON in a block scalar.
    private const string AppliedSecret = """
        apiVersion: v1
        data:
          password: c3VwZXItc2VjcmV0
          username: YWRtaW4=
        kind: Secret
        metadata:
          annotations:
            kubectl.kubernetes.io/last-applied-configuration: |
              {"apiVersion":"v1","data":{"password":"c3VwZXItc2VjcmV0","username":"YWRtaW4="},"kind":"Secret","metadata":{"annotations":{},"name":"db-creds","namespace":"billing"},"type":"Opaque"}
            team: billing
          creationTimestamp: "2026-11-01T10:00:00Z"
          name: db-creds
          namespace: billing
        type: Opaque
        """;

    [Fact]
    public void Redact_blanks_every_value_in_the_data()
    {
        string shown = SecretYaml.Redact(AppliedSecret);

        shown.Should().Contain("password: [REDACTED]").And.Contain("username: [REDACTED]");
    }

    [Fact]
    public void Redact_blanks_the_copy_of_the_secret_that_kubectl_apply_keeps_in_an_annotation()
    {
        string shown = SecretYaml.Redact(AppliedSecret);

        shown.Should().NotContain("c3VwZXItc2VjcmV0", "the password must not survive in the last-applied annotation");
        shown.Should().NotContain("YWRtaW4=");
        shown.Should().Contain("kubectl.kubernetes.io/last-applied-configuration: [REDACTED]");
    }

    [Fact]
    public void Redact_keeps_everything_after_the_annotation_that_is_not_a_secret()
    {
        // Blanking the annotation's block must stop where the block stops: the next annotation and
        // the rest of the metadata are not part of it.
        string shown = SecretYaml.Redact(AppliedSecret);

        shown.Should().Contain("    team: billing")
            .And.Contain("  name: db-creds")
            .And.Contain("  namespace: billing")
            .And.Contain("type: Opaque");
    }

    [Fact]
    public void Redact_blanks_an_annotation_written_on_one_line()
    {
        string yaml = """
            apiVersion: v1
            kind: Secret
            metadata:
              annotations:
                kubectl.kubernetes.io/last-applied-configuration: '{"data":{"token":"dG9rZW4tdmFsdWU="}}'
              name: api-token
            stringData:
              token: token-value
            """;

        string shown = SecretYaml.Redact(yaml);

        shown.Should().NotContain("dG9rZW4tdmFsdWU=").And.NotContain("token-value");
        shown.Should().Contain("  name: api-token");
    }

    // ───────────────────────────── Stored manifests ─────────────────────────────

    // A Secret as a person pastes it into the Manifests tab: the values in the clear.
    private const string StoredSecret = """
        apiVersion: v1
        kind: Secret
        metadata:
          name: db-creds
          namespace: billing
        type: Opaque
        stringData:
          password: super-secret
        data:
          username: YWRtaW4=
        """;

    private const string StoredDeployment = """
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: billing
        spec:
          replicas: 2
        """;

    [Fact]
    public void A_secret_manifest_is_shown_blanked_to_somebody_who_may_not_see_secret_values()
    {
        string shown = SecretYaml.ManifestAsShown("Secret", StoredSecret, maySeeSecretValues: false);

        shown.Should().NotContain("super-secret").And.NotContain("YWRtaW4=");
        shown.Should().Contain("password: [REDACTED]").And.Contain("username: [REDACTED]");
        shown.Should().Contain("  name: db-creds", "the keys and the metadata are still shown");
    }

    [Fact]
    public void A_secret_manifest_is_shown_as_stored_to_somebody_who_may_see_secret_values()
    {
        SecretYaml.ManifestAsShown("Secret", StoredSecret, maySeeSecretValues: true).Should().Be(StoredSecret);
    }

    [Fact]
    public void A_manifest_that_is_not_a_secret_is_shown_as_stored()
    {
        SecretYaml.ManifestAsShown("Deployment", StoredDeployment, maySeeSecretValues: false).Should().Be(StoredDeployment);
    }

    [Fact]
    public void A_manifest_recorded_under_another_kind_is_a_secret_when_its_yaml_says_so()
    {
        // The recorded kind is typed by whoever added the manifest; the YAML is what is applied.
        SecretYaml.IsSecretManifest("Opaque", StoredSecret).Should().BeTrue();
        SecretYaml.IsSecretManifest("secret", StoredDeployment).Should().BeTrue();
        SecretYaml.IsSecretManifest("Deployment", StoredDeployment).Should().BeFalse();

        SecretYaml.ManifestAsShown("Opaque", StoredSecret, maySeeSecretValues: false).Should().NotContain("super-secret");
    }
}
