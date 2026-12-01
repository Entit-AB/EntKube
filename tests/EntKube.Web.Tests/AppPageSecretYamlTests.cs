using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Data;
using EntKube.Web.Services;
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
        SecretYaml.IsSecretManifest("Deployment", StoredDeployment).Should().BeFalse();

        SecretYaml.ManifestAsShown("Opaque", StoredSecret, maySeeSecretValues: false).Should().NotContain("super-secret");
    }

    [Fact]
    public void A_manifest_recorded_as_a_secret_in_any_case_is_a_secret()
    {
        // Whoever added it may have typed the kind in lower case; it is a Secret all the same,
        // whatever its YAML says.
        SecretYaml.IsSecretManifest("secret", StoredDeployment).Should().BeTrue();
        SecretYaml.IsSecretManifest(" SECRET ", StoredDeployment).Should().BeTrue();
    }

    // ───────────────────── Pasted Secrets in shapes the blanking cannot read ─────────────────────
    //
    // The blanking reads a Secret line by line and knows one shape: a data, stringData or
    // binaryData key in the first column with its values on the indented lines below. A person
    // pastes whatever kubectl, an editor or a colleague gave them, and every other shape used to
    // come through untouched. Whatever the shape, the values must not be shown: either they are
    // blanked, or the manifest is not shown at all.

    private static string Hidden(string kind, string yaml) =>
        SecretYaml.ManifestAsShown(kind, yaml, maySeeSecretValues: false);

    [Fact]
    public void A_secret_whose_values_are_written_inline_is_not_shown()
    {
        string yaml = """
            apiVersion: v1
            kind: Secret
            metadata:
              name: db-creds
            stringData: {password: flow-secret}
            """;

        string shown = Hidden("Secret", yaml);

        shown.Should().NotContain("flow-secret");
        shown.Should().Be(SecretYaml.HiddenSecretManifest);
    }

    [Fact]
    public void A_secret_whose_data_key_carries_a_comment_has_its_values_blanked()
    {
        string yaml = """
            apiVersion: v1
            kind: Secret
            metadata:
              name: db-creds
            stringData:  # the database login
              password: comment-secret
            """;

        string shown = Hidden("Secret", yaml);

        shown.Should().NotContain("comment-secret");
        shown.Should().Contain("password: [REDACTED]");
    }

    [Fact]
    public void A_secret_with_a_comment_between_its_values_has_every_value_blanked()
    {
        // A comment in the first column does not end the data in YAML; the values below it are
        // still the Secret's.
        string yaml = """
            apiVersion: v1
            kind: Secret
            stringData:
              username: admin-user
            # the password is rotated monthly
              password: after-comment-secret
            """;

        string shown = Hidden("Secret", yaml);

        shown.Should().NotContain("after-comment-secret").And.NotContain("admin-user");
    }

    [Fact]
    public void A_secret_value_written_over_several_lines_is_blanked_whole()
    {
        // A key or a certificate is pasted as a block: the key's line says "|", and the value is
        // the lines below it.
        string yaml = """
            apiVersion: v1
            kind: Secret
            type: kubernetes.io/tls
            stringData:
              tls.key: |
                -----BEGIN PRIVATE KEY-----
                block-secret-line
                -----END PRIVATE KEY-----
              tls.crt: plain
            """;

        string shown = Hidden("Secret", yaml);

        shown.Should().NotContain("block-secret-line").And.NotContain("BEGIN PRIVATE KEY");
        shown.Should().Contain("tls.key: [REDACTED]").And.Contain("tls.crt: [REDACTED]");
    }

    [Fact]
    public void A_secret_written_as_json_is_not_shown()
    {
        string yaml = """{"apiVersion":"v1","kind":"Secret","metadata":{"name":"db-creds"},"stringData":{"password":"json-secret"}}""";

        Hidden("Secret", yaml).Should().Be(SecretYaml.HiddenSecretManifest);
    }

    [Fact]
    public void A_secret_written_as_json_is_not_shown_whatever_kind_it_was_recorded_under()
    {
        string yaml = """
            {
              "apiVersion": "v1",
              "kind": "Secret",
              "metadata": { "name": "db-creds" },
              "data": { "password": "anNvbi1zZWNyZXQ=" }
            }
            """;

        string shown = Hidden("Manifest", yaml);

        shown.Should().NotContain("anNvbi1zZWNyZXQ=");
        shown.Should().Be(SecretYaml.HiddenSecretManifest);
    }

    [Fact]
    public void A_secret_inside_a_list_is_not_shown()
    {
        // kubectl accepts a List of objects; the Secret's keys are then indented under items.
        string yaml = """
            apiVersion: v1
            kind: List
            items:
              - apiVersion: v1
                kind: Secret
                metadata:
                  name: db-creds
                stringData:
                  password: listed-secret
            """;

        string shown = Hidden("List", yaml);

        shown.Should().NotContain("listed-secret");
        shown.Should().Be(SecretYaml.HiddenSecretManifest);
    }

    [Fact]
    public void A_secret_whose_data_key_is_quoted_is_not_shown()
    {
        string yaml = """
            apiVersion: v1
            kind: Secret
            "stringData":
              password: quoted-secret
            """;

        Hidden("Secret", yaml).Should().NotContain("quoted-secret");
    }

    [Fact]
    public void A_secret_whose_last_applied_annotation_is_escaped_json_is_not_shown()
    {
        // With its key in quotes the annotation is not the one the blanking recognises, and its
        // value is JSON escaped inside a double-quoted string: every key is written \"data\", with
        // a backslash before each quote. The Secret is still all there, values and all.
        string yaml = """
            apiVersion: v1
            kind: Secret
            metadata:
              name: db-creds
              annotations:
                "kubectl.kubernetes.io/last-applied-configuration": "{\"apiVersion\":\"v1\",\"data\":{\"password\":\"ZXNjYXBlZC1zZWNyZXQ=\"},\"kind\":\"Secret\"}"
            type: Opaque
            data:
              password: ZXNjYXBlZC1zZWNyZXQ=
            """;

        string shown = Hidden("Secret", yaml);

        shown.Should().NotContain("ZXNjYXBlZC1zZWNyZXQ=");
        shown.Should().Be(SecretYaml.HiddenSecretManifest);
    }

    [Fact]
    public void A_secret_that_is_not_shown_says_which_permission_would_show_it()
    {
        SecretYaml.HiddenSecretManifest.Should().Contain(PermissionCatalog.Describe(TenantFeature.Secrets).Label + ": View");
    }

    [Fact]
    public void A_secret_in_the_one_shape_the_blanking_reads_is_still_shown_blanked_rather_than_hidden()
    {
        // Hiding every Secret would be safe, but a person who may open deployments should still see
        // what a stored Secret is called and which keys it holds.
        Hidden("Secret", StoredSecret).Should().NotBe(SecretYaml.HiddenSecretManifest);
    }
}
