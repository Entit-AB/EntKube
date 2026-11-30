using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// A component's config form keeps some of its fields in the vault rather than in the Helm values
/// (StoreAsSecret). Someone who may change the component but not see secrets (Clusters: Edit
/// without Secrets: View) opens the form with those fields never loaded from the vault. The form
/// used to fill them with the catalog's default anyway, and saving wrote every non-empty secret
/// field back to the vault — so a save by that person replaced the stored secrets with the
/// catalog's defaults. These tests hold the rule that stops it: a secret field the form did not
/// load is never written.
/// </summary>
public class SecretFormFieldsTests
{
    private static ComponentFormField Field(string key, FormFieldType type, bool storeAsSecret, string? defaultValue = null) => new()
    {
        Key = key,
        Label = key,
        YamlPath = storeAsSecret ? "" : $"config.{key}",
        Type = type,
        StoreAsSecret = storeAsSecret,
        DefaultValue = defaultValue
    };

    private static readonly ComponentFormField[] Fields =
    [
        Field("grafana-password", FormFieldType.Password, storeAsSecret: true, defaultValue: "admin"),
        Field("wg-host", FormFieldType.Text, storeAsSecret: true),
        Field("replicas", FormFieldType.Number, storeAsSecret: false, defaultValue: "1"),
    ];

    [Fact]
    public void NotLoaded_WithoutSecretsView_IsEveryVaultBackedField()
    {
        // Act
        IReadOnlySet<string> notLoaded = SecretFormFields.NotLoaded(Fields, maySeeSecrets: false);

        // Assert — the vault-backed fields, and only those; the ordinary field is the Helm values'.
        notLoaded.Should().BeEquivalentTo(new[] { "grafana-password", "wg-host" });
    }

    [Fact]
    public void NotLoaded_WithSecretsView_IsNothing()
    {
        // Act
        IReadOnlySet<string> notLoaded = SecretFormFields.NotLoaded(Fields, maySeeSecrets: true);

        // Assert
        notLoaded.Should().BeEmpty();
    }

    [Fact]
    public void ShouldWrite_AFieldThatWasNotLoaded_IsNeverWritten_EvenWithAValue()
    {
        // Arrange — the catalog default ("admin") is what InitEditFormFields put in the field.
        IReadOnlySet<string> notLoaded = SecretFormFields.NotLoaded(Fields, maySeeSecrets: false);

        // Act
        bool written = SecretFormFields.ShouldWrite("grafana-password", "admin", notLoaded);

        // Assert
        written.Should().BeFalse("the stored password must not be replaced by the catalog default");
    }

    [Fact]
    public void ShouldWrite_ALoadedFieldWithAValue_IsWritten()
    {
        // Act
        bool written = SecretFormFields.ShouldWrite("wg-host", "vpn.example.com", new HashSet<string>());

        // Assert
        written.Should().BeTrue();
    }

    [Fact]
    public void ShouldWrite_AnEmptyField_IsNeverWritten()
    {
        // Act
        bool written = SecretFormFields.ShouldWrite("wg-host", "", new HashSet<string>());

        // Assert — an empty secret field means "leave the stored value alone".
        written.Should().BeFalse();
    }

    [Fact]
    public void Savable_LeavesOutTheFieldsThatWereNotLoaded()
    {
        // Arrange
        Dictionary<string, string> values = new()
        {
            ["grafana-password"] = "admin",
            ["wg-host"] = "",
            ["replicas"] = "3"
        };

        IReadOnlySet<string> notLoaded = SecretFormFields.NotLoaded(Fields, maySeeSecrets: false);

        // Act
        Dictionary<string, string> savable = SecretFormFields.Savable(values, notLoaded);

        // Assert — the per-component save helpers see no opinion about a secret they were not shown.
        savable.Should().BeEquivalentTo(new Dictionary<string, string> { ["replicas"] = "3" });
    }
}
