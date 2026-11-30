using System.Text.RegularExpressions;
using EntKube.Web.Components.Pages.Portal;
using EntKube.Web.Components.Pages.Tenants;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// What a customer sees when they open one of their apps in an environment on the portal.
///
/// <para>The page has two halves. The tabs across the top are about the app itself: what is
/// deployed, what it runs as, who it talks to, how it performs. The services the app uses —
/// secrets, databases, messaging, cache, storage, registries, identity, its addresses — are
/// leaves under the app in the portal's tree, each with its own page. A service used to be in
/// both places, and VPN was offered to customers at all; these tests hold the split.</para>
/// </summary>
public class PortalAppPageTests
{
    // ───────────────────────────── The tabs across the top ─────────────────────────────

    [Fact]
    public void The_portal_app_page_keeps_only_the_tabs_about_the_app_itself()
    {
        PortalAppPage.Tabs.Should().BeEquivalentTo(["deployments", "resources", "connectivity", "metrics"]);
    }

    [Theory]
    [InlineData("vault")]
    [InlineData("external-access")]
    [InlineData("identity")]
    [InlineData("storage")]
    [InlineData("registries")]
    [InlineData("vpn")]
    public void A_service_or_the_vpn_is_not_a_tab_on_the_portal_app_page(string tab)
    {
        PortalAppPage.Tabs.Should().NotContain(tab);
    }

    /// <summary>
    /// The app page is shared with the tenant's own view, where the role decides. In the portal
    /// the portal's list does, and nothing else: a tab that is not on it is not shown.
    /// </summary>
    [Fact]
    public void The_app_page_asks_the_portal_list_when_it_is_shown_in_the_portal()
    {
        string page = Source("Tenants/AppEnvironmentDetail.razor");

        Regex.IsMatch(page,
                @"private bool TabOpens\(string tab\) =>\s*IsPortalView\s*\?\s*PortalAppPage\.Tabs\.Contains\(tab\)")
            .Should().BeTrue("TabOpens must ask PortalAppPage.Tabs in the portal");
    }

    // ───────────────────────────── Where the page opens ─────────────────────────────

    [Fact]
    public void A_requested_tab_the_page_offers_is_opened()
    {
        AppEnvironmentDetail.StartingSection("deployments", "metrics", PortalAppPage.Tabs.Contains)
            .Should().Be("metrics");
    }

    /// <summary>
    /// An old portal link such as <c>?section=vault</c> opened a tab the portal no longer offers.
    /// It opens on deployments instead of on a refusal.
    /// </summary>
    [Theory]
    [InlineData("vault")]
    [InlineData("vpn")]
    [InlineData("no-such-tab")]
    public void A_requested_tab_the_page_does_not_offer_opens_the_default(string requested)
    {
        AppEnvironmentDetail.StartingSection("deployments", requested, PortalAppPage.Tabs.Contains)
            .Should().Be("deployments");
    }

    [Fact]
    public void When_the_default_is_not_offered_the_first_tab_that_is_opens()
    {
        AppEnvironmentDetail.StartingSection("deployments", null, tab => tab is "metrics" or "databases")
            .Should().Be(TenantSections.AppTabs.Keys.First(tab => tab is "metrics" or "databases"));
    }

    // ───────────────────────────── The services under the app ─────────────────────────────

    [Fact]
    public void Storage_and_registries_are_services_of_the_app_like_the_others()
    {
        IEnumerable<string> keys = PortalAppPage.Services(hasIdentity: false, hasHarborProject: false).Select(s => s.Key);

        keys.Should().ContainInOrder("secrets", "databases", "messaging", "cache", "storage", "registries");
        PortalAppPage.EnvironmentServices.Should().Contain(["storage", "registries"]);
    }

    [Fact]
    public void Identity_and_the_harbor_project_are_listed_only_when_the_app_has_them()
    {
        PortalAppPage.Services(hasIdentity: false, hasHarborProject: false).Select(s => s.Key)
            .Should().NotContain(["identity", "registry"]);

        PortalAppPage.Services(hasIdentity: true, hasHarborProject: true).Select(s => s.Key)
            .Should().Contain(["identity", "registry"]);
    }

    /// <summary>
    /// "Registries" (the app's registry credentials) and the app's Harbor project were both
    /// called some form of "registry". Side by side in one list they need names that differ.
    /// </summary>
    [Fact]
    public void No_two_services_share_a_label()
    {
        PortalAppPage.Services(hasIdentity: true, hasHarborProject: true).Select(s => s.Label)
            .Should().OnlyHaveUniqueItems();
    }

    /// <summary>
    /// Every service that is chosen per environment has a page of its own in the portal; a key
    /// without one would fall through to the app page, which no longer has that tab.
    /// </summary>
    [Fact]
    public void Every_service_chosen_per_environment_has_its_own_page_in_the_portal()
    {
        string portal = Source("Portal/CustomerPortal.razor");

        foreach (string key in PortalAppPage.EnvironmentServices)
        {
            portal.Should().Contain($"portalInitialSection == \"{key}\"", "the portal must render a page for '{0}'", key);
        }
    }

    [Fact]
    public void The_portal_tree_lists_the_services_from_this_one_list()
    {
        string portal = Source("Portal/CustomerPortal.razor");

        portal.Should().Contain("PortalAppPage.Services(");
        portal.Should().NotContain("(\"secrets\", \"App Secrets\", \"bi-key\")", "the list lives in PortalAppPage");
    }

    private static string Source(string file)
    {
        string path = Path.Combine(AppContext.BaseDirectory, $"../../../../../src/EntKube.Web/Components/Pages/{file}");
        File.Exists(path).Should().BeTrue(path);
        return File.ReadAllText(path);
    }
}
