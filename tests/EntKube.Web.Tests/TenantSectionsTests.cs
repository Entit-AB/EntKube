using System.Text.RegularExpressions;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// Which permission opens each of the tenant page's sections. The page's tree and router live in
/// a Razor file; the permission for each section lives here, in code, so a test can hold every
/// routed section to having one — a section without an entry would open for anybody.
/// </summary>
public class TenantSectionsTests
{
    private const string TenantPage =
        "../../../../../src/EntKube.Web/Components/Pages/Tenants/TenantExplorer.razor";

    private static HashSet<string> RoutedKeys()
    {
        string path = Path.Combine(AppContext.BaseDirectory, TenantPage);
        File.Exists(path).Should().BeTrue("the tenant page lives in " + TenantPage);

        return [.. Regex.Matches(File.ReadAllText(path), """case "([a-z0-9-]+)":""").Select(m => m.Groups[1].Value)];
    }

    /// <summary>
    /// <b>The one that matters.</b> A section the router opens but the table does not name has no
    /// permission, and <see cref="TenantSections.OpensFor"/> refuses it — but the next person to add
    /// a section should learn that here, not from a support ticket.
    /// </summary>
    [Fact]
    public void Every_routed_section_names_the_permission_that_opens_it()
    {
        HashSet<string> routed = RoutedKeys();

        routed.Should().HaveCountGreaterThan(40, "the pattern must still fit the tenant page's router");
        routed.Where(k => TenantSections.Find(k) is null).Should().BeEmpty();
        TenantSections.All.Keys.Where(k => !routed.Contains(k)).Should().BeEmpty("an entry for a section nothing routes is stale");
    }

    [Fact]
    public void Every_section_asks_for_a_platform_permission_at_a_level_it_has()
    {
        foreach ((string key, TenantSectionPermission needs) in TenantSections.All)
        {
            FeaturePermission permission = PermissionCatalog.Describe(needs.Feature);

            permission.Area.Should().Be(PermissionArea.Platform, key);
            permission.Levels.Should().Contain(needs.Level, key);
        }
    }

    [Theory]
    [InlineData("vault", TenantFeature.Secrets)]
    [InlineData("certificates", TenantFeature.Secrets)]
    [InlineData("databases", TenantFeature.Databases)]
    [InlineData("search", TenantFeature.Databases)]
    [InlineData("ldap", TenantFeature.Keycloak)]
    [InlineData("mail", TenantFeature.Keycloak)]
    [InlineData("kafka", TenantFeature.Messaging)]
    [InlineData("alerts", TenantFeature.Alerting)]
    [InlineData("maintenance", TenantFeature.Alerting)]
    [InlineData("cost", TenantFeature.Cost)]
    [InlineData("disaster-recovery", TenantFeature.Backups)]
    [InlineData("upgrades", TenantFeature.Lifecycle)]
    [InlineData("virtual-machines", TenantFeature.VirtualMachines)]
    [InlineData("api-tokens", TenantFeature.ApiTokens)]
    [InlineData("logs", TenantFeature.Monitoring)]
    public void A_section_belongs_to_the_permission_its_subject_does(string key, TenantFeature feature)
    {
        TenantSections.Find(key)!.Feature.Should().Be(feature);
    }

    [Fact]
    public void Opening_the_new_cluster_wizard_is_creating_a_cluster()
    {
        // The wizard's only purpose is to create one, so it opens where creating does.
        TenantSections.Find("new-cluster").Should().Be(new TenantSectionPermission(TenantFeature.Clusters, AccessLevel.Manage));
    }

    [Fact]
    public void A_role_without_a_permission_does_not_open_its_sections()
    {
        EffectivePermissions viewer = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Databases] = AccessLevel.View,
        });

        TenantSections.OpensFor("databases", viewer).Should().BeTrue();
        TenantSections.OpensFor("vault", viewer).Should().BeFalse();
        TenantSections.OpensFor("no-such-section", EffectivePermissions.Everything).Should().BeFalse("an unknown key opens for nobody");
    }
}
