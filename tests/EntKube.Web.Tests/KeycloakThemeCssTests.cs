using System.Globalization;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The login page a customer's visitors actually meet, as the theme editor writes it.
///
/// <para>A customer picked the "Dark" preset and their visitors could not read the one-time code
/// they were typing: the preset made the text in a box light and left the box itself white. The
/// page also printed the visitor's email address above the code box, which the editor's preview
/// never showed. And when the colours were corrected, visitors who had been to the page before
/// kept the unreadable version, because their browser held on to the old stylesheet for a month.
/// These tests pin each of those three down.</para>
/// </summary>
public sealed class KeycloakThemeCssTests
{
    // ── What is typed in a box can be read ───────────────────────────────────

    [Fact]
    public void Apply_EveryPreset_LeavesTypedTextReadableInItsBox()
    {
        foreach (ThemePreset preset in ThemePreset.All)
        {
            // Arrange — a theme nobody has touched yet
            ThemeVariables theme = new ThemeVariables();

            // Act
            theme.Apply(preset);

            // Assert — WCAG AA for body text, measured here independently of the editor
            ContrastRatio(theme.InputTextColor, theme.InputBackground)
                .Should().BeGreaterThanOrEqualTo(4.5, $"the '{preset.Name}' preset must not hide what is typed");
        }
    }

    [Fact]
    public void Apply_EveryPreset_LeavesMutedTextReadableOnTheCard()
    {
        foreach (ThemePreset preset in ThemePreset.All)
        {
            // Arrange
            ThemeVariables theme = new ThemeVariables();

            // Act
            theme.Apply(preset);

            // Assert — muted text is quieter than body text, not brighter, and still legible
            double muted = ContrastRatio(theme.MutedTextColor, theme.CardBackground);
            double body = ContrastRatio(theme.TextColor, theme.CardBackground);
            muted.Should().BeGreaterThanOrEqualTo(4.5, $"'{preset.Name}' muted text sits on the card");
            muted.Should().BeLessThan(body, $"'{preset.Name}' muted text should recede behind body text");
        }
    }

    [Fact]
    public void GenerateThemeCss_ButtonInsideABox_TakesTheBoxTextColour()
    {
        // Arrange — a dark page with white boxes: page text is light, box text is dark
        ThemeVariables theme = new ThemeVariables
        {
            TextColor = "#e0e0e0",
            InputBackground = "#ffffff",
            InputTextColor = "#101010"
        };

        // Act
        string css = KeycloakService.GenerateThemeCss(theme, null, null);

        // Assert — the icon button (show password, start over) is drawn on the box, not the page
        css.Should().Contain("--pf-v5-c-button--m-control--Color: #101010;");
        css.Should().NotContain("--pf-v5-c-button--m-control--Color: #e0e0e0;");
    }

    [Fact]
    public void GenerateThemeCss_Placeholder_IsMixedFromTheBoxColoursNotThePageMutedColour()
    {
        // Arrange — the muted colour is chosen against a dark card and vanishes on a white box
        ThemeVariables theme = new ThemeVariables
        {
            MutedTextColor = "#EDEDED",
            InputBackground = "#ffffff",
            InputTextColor = "#101010"
        };

        // Act
        string css = KeycloakService.GenerateThemeCss(theme, null, null);

        // Assert
        css.Should().Contain("::placeholder { color: color-mix(in srgb, #101010 60%, #ffffff) !important;");
        css.Should().NotContain("::placeholder { color: #EDEDED");
    }

    // ── The address the visitor signed in with, on the steps that follow ─────

    [Fact]
    public void GenerateThemeCss_ByDefault_HidesTheAddressTheVisitorSignedInWith()
    {
        // Arrange
        ThemeVariables theme = new ThemeVariables();

        // Act
        string css = KeycloakService.GenerateThemeCss(theme, null, null);

        // Assert — the whole labelled row goes, not just the box inside it
        css.Should().Contain(".pf-v5-c-form__group:has(#kc-attempted-username) { display: none !important; }");
    }

    [Fact]
    public void GenerateThemeCss_WhenAskedToShowTheAddress_LeavesKeycloaksRowAlone()
    {
        // Arrange
        ThemeVariables theme = new ThemeVariables { ShowAttemptedUsername = true };

        // Act
        string css = KeycloakService.GenerateThemeCss(theme, null, null);

        // Assert
        css.Should().NotContain("kc-attempted-username");
    }

    [Fact]
    public void GenerateThemeCss_ClassicBase_HidesTheAddressByItsClassicName()
    {
        // Arrange — the classic base theme prints the address in a row of its own, named differently
        ThemeVariables theme = new ThemeVariables { BaseTheme = "keycloak" };

        // Act
        string css = KeycloakService.GenerateThemeCss(theme, null, null);

        // Assert
        css.Should().Contain("#kc-username { display: none !important; }");
    }

    // ── A corrected stylesheet reaches visitors who have been here before ────

    [Fact]
    public void LoginThemeProperties_DifferentCss_AsksTheBrowserForADifferentAddress()
    {
        // Arrange
        string before = "body { color: #e0e0e0; }";
        string after = "body { color: #000000; }";

        // Act
        string propertiesBefore = KeycloakService.LoginThemeProperties(before);
        string propertiesAfter = KeycloakService.LoginThemeProperties(after);

        // Assert — Keycloak lets a browser keep a stylesheet for a month, by address
        propertiesBefore.Should().NotBe(propertiesAfter);
        propertiesAfter.Should().Contain("parent=keycloak.v2");
        propertiesAfter.Should().MatchRegex(@"styles=css/styles\.css css/login\.css\?v=[0-9a-f]{12}(\n|$)");
    }

    [Fact]
    public void LoginThemeProperties_SameCss_KeepsTheSameAddress()
    {
        // Arrange
        string css = "body { color: #000000; }";

        // Act + Assert — an unchanged theme stays cached
        KeycloakService.LoginThemeProperties(css).Should().Be(KeycloakService.LoginThemeProperties(css));
    }

    // ── WCAG 2.1 contrast, worked out here so the test does not trust the code it checks ──

    private static double ContrastRatio(string foreground, string background)
    {
        double lighter = Math.Max(Luminance(foreground), Luminance(background));
        double darker = Math.Min(Luminance(foreground), Luminance(background));
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double Luminance(string hex)
    {
        string digits = hex.TrimStart('#');
        double red = Channel(digits[0..2]);
        double green = Channel(digits[2..4]);
        double blue = Channel(digits[4..6]);
        return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
    }

    private static double Channel(string twoHexDigits)
    {
        double value = int.Parse(twoHexDigits, NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}
