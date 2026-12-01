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

    // ───────────────────────────── Passwords already in the vault ─────────────────────────────
    //
    // The same hole, open for everyone, not only for those without Secrets: View. The form starts
    // every field at its catalog default, and a vault-backed password is never loaded back from the
    // vault (secrets are not echoed into the page). So Grafana's password field still said "admin"
    // when the form was saved, and the save wrote "admin" over the password in the vault.

    private static readonly ComponentFormField GrafanaPassword = new()
    {
        Key = "grafana-password",
        Label = "Grafana Admin Password",
        YamlPath = "grafana.adminPassword",
        Type = FormFieldType.Password,
        DefaultValue = "admin",
        StoreAsSecret = true,
        SecretName = "GRAFANA_ADMIN_PASSWORD"
    };

    private static readonly ComponentFormField WireGuardHost = new()
    {
        Key = "wg-host",
        Label = "Public host",
        YamlPath = "",
        Type = FormFieldType.Text,
        DefaultValue = "vpn.example.com",
        StoreAsSecret = true,
        SecretName = "WG_HOST"
    };

    [Fact]
    public void StoredPasswords_APasswordAlreadyInTheVault_IsBlanked()
    {
        // Arrange — the vault holds Grafana's password under its secret name, not its field key.
        HashSet<string> stored = new(StringComparer.OrdinalIgnoreCase) { "GRAFANA_ADMIN_PASSWORD" };

        // Act
        IReadOnlySet<string> blanked = SecretFormFields.StoredPasswords([GrafanaPassword, WireGuardHost], stored);

        // Assert — the field opens empty, and an empty secret field keeps the stored password.
        blanked.Should().BeEquivalentTo(new[] { "grafana-password" });
    }

    [Fact]
    public void StoredPasswords_APasswordNothingWasStoredFor_KeepsItsDefault()
    {
        // Arrange — a component registered without its password ever reaching the vault: the
        // first save is what puts the default there, as it always did.
        HashSet<string> stored = new(StringComparer.OrdinalIgnoreCase);

        // Act
        IReadOnlySet<string> blanked = SecretFormFields.StoredPasswords([GrafanaPassword], stored);

        // Assert
        blanked.Should().BeEmpty();
    }

    [Fact]
    public void StoredPasswords_AVaultBackedFieldThatIsNotAPassword_IsLeftToTheVaultLoad()
    {
        // Arrange — a stored WG host is loaded back into the form from the vault, so it never
        // holds a stale default at save time; it is not this rule's to blank.
        HashSet<string> stored = new(StringComparer.OrdinalIgnoreCase) { "WG_HOST" };

        // Act
        IReadOnlySet<string> blanked = SecretFormFields.StoredPasswords([WireGuardHost], stored);

        // Assert
        blanked.Should().BeEmpty();
    }
}
