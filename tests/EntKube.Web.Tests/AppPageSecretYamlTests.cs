using EntKube.Web.Components.Pages.Shared;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The resource tree on the app page shows a Secret's YAML with its values blanked. A Secret that
/// <c>kubectl apply</c> wrote — which is how EntKube applies manifests — also carries the whole
/// Secret, values and all, in its <c>last-applied-configuration</c> annotation. Blanking the data
/// and leaving that annotation showed every value anyway.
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
}
