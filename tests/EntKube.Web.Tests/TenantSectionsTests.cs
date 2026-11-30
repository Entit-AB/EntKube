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

    // ───────────────────────────── Tabs inside a cluster's and an app's page ─────────────────────────────

    private static string Source(string file)
    {
        string path = Path.Combine(AppContext.BaseDirectory, $"../../../../../src/EntKube.Web/Components/Pages/Tenants/{file}");
        File.Exists(path).Should().BeTrue(path);
        return File.ReadAllText(path);
    }

    private static HashSet<string> TabKeys(string source) =>
        [.. Regex.Matches(source, """section = "([a-z-]+)"|section == "([a-z-]+)"\)""").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)];

    /// <summary>
    /// A cluster's page and an app's page are opened by one permission each, but their tabs belong
    /// to others — a cluster's VPN tab is the VPN's, an app's Vault tab the secrets'. Every tab the
    /// page has must name its permission, or it opens to anybody who may open the page.
    /// </summary>
    [Fact]
    public void Every_tab_of_a_clusters_page_names_its_permission()
    {
        HashSet<string> tabs = TabKeys(Source("ClusterDetail.razor"));

        tabs.Should().HaveCountGreaterThan(8, "the pattern must still fit the cluster page");
        tabs.Where(t => !TenantSections.ClusterTabs.ContainsKey(t)).Should().BeEmpty();
    }

    [Fact]
    public void Every_tab_of_an_apps_page_names_its_permission()
    {
        HashSet<string> tabs = TabKeys(Source("AppEnvironmentDetail.razor"));

        tabs.Should().HaveCountGreaterThan(12, "the pattern must still fit the app page");
        tabs.Where(t => !TenantSections.AppTabs.ContainsKey(t)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("networking", TenantFeature.VPN)]
    [InlineData("vpn", TenantFeature.VPN)]
    [InlineData("workloads", TenantFeature.Deployments)]
    [InlineData("logs", TenantFeature.Monitoring)]
    [InlineData("policies", TenantFeature.Governance)]
    [InlineData("nodes", TenantFeature.Clusters)]
    public void A_clusters_tab_belongs_to_its_subjects_permission(string tab, TenantFeature feature)
    {
        TenantSections.ClusterTabs[tab].Should().Be(feature);
    }

    [Theory]
    [InlineData("vault", TenantFeature.Secrets)]
    [InlineData("databases", TenantFeature.Databases)]
    [InlineData("governance", TenantFeature.Governance)]
    [InlineData("git-access", TenantFeature.GitRepositories)]
    [InlineData("deployments", TenantFeature.Deployments)]
    public void An_apps_tab_belongs_to_its_subjects_permission(string tab, TenantFeature feature)
    {
        TenantSections.AppTabs[tab].Should().Be(feature);
    }

    [Fact]
    public void A_tab_opens_only_with_its_permission_and_an_unknown_tab_never()
    {
        EffectivePermissions clusters = EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel> { [TenantFeature.Clusters] = AccessLevel.View });

        TenantSections.TabOpens(TenantSections.ClusterTabs, "nodes", clusters).Should().BeTrue();
        TenantSections.TabOpens(TenantSections.ClusterTabs, "networking", clusters).Should().BeFalse();
        TenantSections.TabOpens(TenantSections.ClusterTabs, "no-such-tab", EffectivePermissions.Everything).Should().BeFalse();
        TenantSections.TabOpens(TenantSections.ClusterTabs, "nodes", null).Should().BeFalse("handed nothing, nothing opens");
    }

    /// <summary>
    /// The pages render their tabs behind the map. Rendering either needs some twenty services, so
    /// this checks the guard is there: the content is gated on the tab, and the tab buttons too.
    /// </summary>
    [Theory]
    [InlineData("ClusterDetail.razor", "TenantSections.ClusterTabs", @"@if \(!TenantSections\.TabOpens\(TenantSections\.ClusterTabs, section, Permissions\)\)\s*\{\s*<div class=""alert alert-warning"" data-test=""cluster-tab-refused"">")]
    [InlineData("AppEnvironmentDetail.razor", "TenantSections.AppTabs", @"@if \(!TabOpens\(section\)\)\s*\{\s*<div class=""alert alert-warning"" data-test=""app-tab-refused"">")]
    public void Each_page_asks_the_map_before_showing_a_tab(string file, string map, string contentGate)
    {
        string source = Source(file);

        // The tab's content sits behind a refusal when the tab is not this person's, and the map
        // is what decides (the app page's helper also lets the portal's roles decide in portal mode).
        source.Should().Contain($"TenantSections.TabOpens({map}");
        source.Should().MatchRegex(contentGate);
        Regex.Matches(source, @"TabOpens\(""[a-z-]+""\)").Count.Should().BeGreaterThan(7, "each tab button asks too");
    }

    /// <summary>The Environments section embeds a cluster's page; it asks what the tenant page's cluster pane asks.</summary>
    [Fact]
    public void The_environments_section_opens_a_clusters_page_only_with_Clusters_View()
    {
        string source = Source("EnvironmentTab.razor");

        source.Should().MatchRegex(@"Held\.Allows\(TenantFeature\.Clusters, AccessLevel\.View\)\)\s*\{\s*<ClusterDetail",
            "the embedded cluster page is behind Clusters: View");
        source.Should().MatchRegex(@"Held\.Allows\(TenantFeature\.Governance, AccessLevel\.View\)\)\s*\{\s*<TenantKyvernoPoliciesTab",
            "the environment's policies are behind Governance: View");
    }

    [Fact]
    public void Audit_has_no_page_yet_and_says_so()
    {
        PermissionCatalog.Describe(TenantFeature.Audit).Enforcement.Should().Be(PermissionEnforcement.None);
    }
}
