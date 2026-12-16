using EntKube.Web.Services;
using FluentAssertions;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Tests;

/// <summary>
/// Which catalog components an API caller can put on a cluster, and with which values.
///
/// <para>The story: on the cluster page, adding a component from the catalog opens a form. For most
/// components the form only fills in Helm values — a port, a resource request, a toggle — and a
/// caller who sends the values themselves has said everything the form would. For others the form
/// does work of its own after the component is registered: it writes passwords into the vault, ties
/// Keycloak or Harbor to a database, points Loki, Mimir, Tempo and Velero at a bucket, and renders
/// the mail stack's manifests. A component added without that work installs and then does not run.
/// So the API adds the first kind and refuses the second, saying why.</para>
///
/// <para>⚠️ The rule is read off the form's fields, not a list of names. A new catalog entry with a
/// vaulted password is refused the day it is added, without anybody remembering to list it.</para>
/// </summary>
public sealed class CatalogApiInstallTests
{
    [Theory]
    [InlineData("cert-manager")]
    [InlineData("traefik")]
    [InlineData("keda")]
    [InlineData("kyverno")]
    [InlineData("metrics-server")]
    [InlineData("gateway-api-crds")]
    public void A_component_whose_form_only_fills_in_values_can_be_added_by_the_api(string key)
    {
        CatalogEntry entry = ComponentCatalog.GetByKey(key)!;

        entry.WhyOnlyThePageCanAdd().Should().BeNull();
    }

    [Theory]
    // Database, bucket and password set up after registering.
    [InlineData("harbor")]
    [InlineData("keycloak")]
    [InlineData("loki")]
    [InlineData("mimir")]
    [InlineData("tempo")]
    [InlineData("velero")]
    [InlineData("openldap")]
    // Manifests the page renders from its own fields.
    [InlineData("stalwart")]
    [InlineData("roundcube")]
    [InlineData("wg-easy")]
    // ACME solvers built from the form's selections.
    [InlineData("letsencrypt-issuer")]
    // A vaulted admin password.
    [InlineData("kube-prometheus-stack")]
    public void A_component_the_page_sets_up_after_registering_is_refused_with_the_reason(string key)
    {
        CatalogEntry entry = ComponentCatalog.GetByKey(key)!;

        string? why = entry.WhyOnlyThePageCanAdd();

        why.Should().NotBeNull();
        why.Should().Contain("cluster page", "the caller has to be told where it CAN be added");
    }

    [Fact]
    public void A_field_kept_in_the_vault_is_page_setup_even_when_it_is_plain_text()
    {
        // Every entry in today's catalog with a vaulted field also has some other field the page acts
        // on, so the catalog alone cannot show this clause matters. An entry made for the purpose
        // can: a text field whose value the page writes into the vault after registering. Installed
        // without the page, that secret is never written and the component starts without it.
        CatalogEntry entry = new()
        {
            Key = "example", DisplayName = "Example", Description = "", Icon = "", Category = "Test",
            HelmRepoUrl = "https://charts.example", HelmChartName = "example", DefaultNamespace = "example",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "token", Label = "API token", YamlPath = "auth.token",
                    Type = FormFieldType.Text, StoreAsSecret = true,
                },
            ],
        };

        entry.WhyOnlyThePageCanAdd().Should().Contain("API token");
    }

    [Fact]
    public void A_retired_component_is_not_added_at_all()
    {
        CatalogEntry retired = ComponentCatalog.GetByKey("minio-operator")!;
        retired.Retired.Should().BeTrue("the test needs a retired entry whose form is otherwise plain");

        retired.WhyOnlyThePageCanAdd().Should().Contain("retired");
    }

    [Fact]
    public void Every_entry_the_page_does_extra_work_for_is_refused()
    {
        // The page's own setup steps after registering, by what they key on. Anything they act on
        // must be refused here, or an API install skips the step and leaves the component broken.
        HashSet<FormFieldType> pickers =
        [
            FormFieldType.CnpgDatabase, FormFieldType.StorageLink, FormFieldType.RedisSelector,
            FormFieldType.ClusterIssuer, FormFieldType.GatewaySelector,
            FormFieldType.KeycloakRealmSelector, FormFieldType.OidcAppRegistrationSelector,
        ];

        List<string> admittedThoughSetUpByThePage = [.. ComponentCatalog.Entries
            .Where(e => e.WhyOnlyThePageCanAdd() is null)
            .Where(e => e.FormFields.Any(f => f.StoreAsSecret || f.IsPseudoPath
                || f.Type == FormFieldType.Password || pickers.Contains(f.Type)))
            .Select(e => e.Key)];

        admittedThoughSetUpByThePage.Should().BeEmpty();
    }

    [Fact]
    public void The_starting_values_are_the_ones_the_page_form_opens_with()
    {
        // The page merges every field's default into the values it registers, so a caller who sends
        // no values must get the same — not the bare YAML. Today every plain entry's YAML already
        // carries its fields' defaults, so the rule is pinned on an entry made for the purpose: the
        // next entry whose field sets a path its YAML leaves out is installed correctly the day it
        // is added.
        CatalogEntry entry = new()
        {
            Key = "example", DisplayName = "Example", Description = "", Icon = "", Category = "Test",
            HelmRepoUrl = "https://charts.example", HelmChartName = "example", DefaultNamespace = "example",
            DefaultValues = "providers:\n  enabled: true\n",
            FormFields =
            [
                new ComponentFormField
                {
                    Key = "gateway", Label = "Gateway API", YamlPath = "gatewayAPI.enabled",
                    Type = FormFieldType.Toggle, DefaultValue = "true",
                },
                new ComponentFormField
                {
                    Key = "port", Label = "Port", YamlPath = "ports.web.exposedPort",
                    Type = FormFieldType.Number, DefaultValue = "8080",
                },

                // Neither of these is a place in the values: the page keeps them out, and so must this.
                new ComponentFormField
                {
                    Key = "password", Label = "Password", YamlPath = "admin.password",
                    Type = FormFieldType.Password, DefaultValue = "admin", StoreAsSecret = true,
                },
                new ComponentFormField
                {
                    Key = "db", Label = "Database", YamlPath = "cnpg:database",
                    Type = FormFieldType.Text, DefaultValue = "keycloak",
                },
            ],
        };

        string values = entry.StartingValues();
        YamlMappingNode root = Parse(values);

        Scalar(root, "gatewayAPI", "enabled").Should().Be("true", "the field's default is merged in");
        Scalar(root, "ports", "web", "exposedPort").Should().Be("8080");
        Scalar(root, "providers", "enabled").Should().Be("true", "the catalog's YAML is kept");
        values.Should().NotContain("admin", "a vaulted password never lands in the values");
        values.Should().NotContain("keycloak", "a pseudo-path is the page's to act on, not a value");
    }

    [Fact]
    public void An_entry_without_field_defaults_starts_from_its_yaml_unchanged()
    {
        CatalogEntry crds = ComponentCatalog.GetByKey("gateway-api-crds")!;
        crds.FormFields.Should().NotContain(f => f.DefaultValue != null);

        crds.StartingValues().Should().Be(crds.DefaultValues ?? "");
    }

    private static YamlMappingNode Parse(string yaml)
    {
        YamlStream stream = [];
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static string? Scalar(YamlMappingNode node, params string[] path)
    {
        YamlNode current = node;

        foreach (string key in path)
        {
            current = ((YamlMappingNode)current).Children[new YamlScalarNode(key)];
        }

        return ((YamlScalarNode)current).Value;
    }
}
