using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using AngleSharp.Dom;
using Bunit;
using EntKube.Contracts.Catalog;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.Mail;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// The identity sections as a person uses them: the Identity tab opening a Keycloak instance,
/// deleting a realm, showing a realm's mail password and a client's secret; the directory tab removing an entry and
/// applying itself to the cluster; the mail tab's domains, which save as they are changed. Each is
/// tried by somebody whose role falls short — and nothing may change — and by somebody who holds
/// the level, so the guard is seen to let the change through.
///
/// <para>Not rendered here: the theme editor (it loads its variables from the vault and drives a
/// JavaScript preview), and the Keycloak metrics panel, whose guard is tried in
/// <see cref="MonitoringPanelRenderTests"/> where its Prometheus fakes live. Their guards are held
/// by <see cref="IdentityWriteGuardTests"/>.</para>
/// </summary>
public sealed class IdentityGuardRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(
        "dGhpcyBpcyBhIDMyIGJ5dGUga2V5ISEhMTIzNDU2Nzg=");

    private readonly InterceptingTestDb testDb = new(TestRootKey);
    private readonly KeycloakAdminApi keycloak = new();
    private readonly ToastService toasts = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid keycloakComponentId = Guid.NewGuid();
    private readonly Guid keycloakConfigId = Guid.NewGuid();
    private readonly Guid staffRealmId = Guid.NewGuid();
    private readonly Guid ldapComponentId = Guid.NewGuid();
    private readonly Guid ldapConfigId = Guid.NewGuid();
    private readonly Guid peopleOuId = Guid.NewGuid();
    private readonly Guid mailComponentId = Guid.NewGuid();
    private readonly Guid mailConfigId = Guid.NewGuid();
    private readonly Guid otherDomainId = Guid.NewGuid();

    private EffectivePermissions permissions = EffectivePermissions.Everything;

    public IdentityGuardRenderTests()
    {
        Services.AddCascadingValue(_ => permissions);
        JSInterop.Mode = JSRuntimeMode.Loose;

        // One tenant, with a Keycloak EntKube already knows one realm of, an OpenLDAP directory
        // with one organisational unit in it, and a mail server with two domains.
        using (ApplicationDbContext db = testDb.CreateContext())
        {
            Guid environmentId = Guid.NewGuid();
            Guid clusterId = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "prod" });
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
                Name = "prod", ApiServerUrl = "https://k8s.example.com",
            });
            db.ClusterComponents.AddRange(
                new ClusterComponent
                {
                    Id = keycloakComponentId, ClusterId = clusterId, Name = "keycloak",
                    ComponentType = "Helm", ReleaseName = "keycloak", Namespace = "iam",
                },
                new ClusterComponent
                {
                    Id = ldapComponentId, ClusterId = clusterId, Name = OpenLdapService.CatalogKey,
                    ComponentType = "Helm", ReleaseName = "openldap", Namespace = "ldap",
                },
                new ClusterComponent
                {
                    Id = mailComponentId, ClusterId = clusterId, Name = StalwartService.CatalogKey,
                    ComponentType = "Manifest", ReleaseName = "stalwart", Namespace = "mail",
                });
            db.KeycloakComponentConfigs.Add(new KeycloakComponentConfig
            {
                Id = keycloakConfigId, TenantId = tenantId, ClusterComponentId = keycloakComponentId, DisplayName = "SSO",
                AdminUrl = KeycloakAdminApi.BaseUrl, AdminUsername = "admin",
            });
            db.KeycloakRealms.Add(new KeycloakRealm
            {
                Id = staffRealmId, KeycloakComponentConfigId = keycloakConfigId, TenantId = tenantId,
                RealmName = "staff", DisplayName = "Staff",
            });
            db.StalwartComponentConfigs.Add(new StalwartComponentConfig
            {
                Id = mailConfigId, TenantId = tenantId, ClusterComponentId = mailComponentId,
                Hostname = "mail.entit.se", TlsMode = StalwartTlsMode.Acme,
            });
            db.StalwartMailDomains.AddRange(
                new StalwartMailDomain { Id = Guid.NewGuid(), ConfigId = mailConfigId, Name = "entit.se", IsPrimary = true },
                new StalwartMailDomain { Id = otherDomainId, ConfigId = mailConfigId, Name = "other.se" });
            db.SaveChanges();
        }

        using (DataServicesDbContext db = ((IDbContextFactory<DataServicesDbContext>)testDb.Factory).CreateDbContext())
        {
            db.OpenLdapComponentConfigs.Add(new OpenLdapComponentConfig
            {
                Id = ldapConfigId, TenantId = tenantId, ClusterComponentId = ldapComponentId, BaseDn = "dc=entit,dc=se",
            });
            db.OpenLdapOrganizationalUnits.Add(new OpenLdapOrganizationalUnit { Id = peopleOuId, ConfigId = ldapConfigId, Name = "people" });
            db.SaveChanges();
        }

        VaultService vault = testDb.CreateVaultService();
        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
        vault.SetComponentSecretAsync(tenantId, keycloakComponentId, "KC_BOOTSTRAP_ADMIN_PASSWORD", "admin-password")
            .GetAwaiter().GetResult();

        Mock<ICatalogApi> catalog = new();
        catalog.Setup(c => c.GetComponentsForTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Component(keycloakComponentId, "keycloak")]);
        catalog.Setup(c => c.FindComponentsAsync(It.IsAny<Guid>(), OpenLdapService.CatalogKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Component(ldapComponentId, OpenLdapService.CatalogKey)]);
        catalog.Setup(c => c.FindComponentsAsync(It.IsAny<Guid>(), StalwartService.CatalogKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Component(mailComponentId, StalwartService.CatalogKey)]);

        KeycloakService keycloakService = new(testDb.Factory, vault, keycloak, null!, catalog.Object, null!);
        Services.AddSingleton(toasts);
        Services.AddSingleton(keycloakService);
        Services.AddSingleton(new StalwartService(
            testDb.Factory, vault, TestServices.NoClusterAccess, null!, keycloakService, null!, null!, catalog.Object,
            NullLogger<StalwartService>.Instance));
        Services.AddSingleton(new MailDnsCheck(null!));
        Services.AddSingleton(new StorageService(testDb.Factory, vault, null!, null!, null!, null!, null!, null!, null!, catalog.Object, null!));
        Services.AddSingleton(new OpenLdapService(testDb.Factory, vault, null!, null!, null!, catalog.Object, NullLogger<OpenLdapService>.Instance));

        // Never reached in these tests: if a refused change ever got as far as one of them, it would
        // fail on the missing wiring and say so in the page, which the tests then catch.
        Services.AddSingleton(Unwired<ComponentLifecycleService>());
        Services.AddSingleton(Unwired<RegisteredPostgresService>());
        Services.AddSingleton(Unwired<ComponentInstallOrchestrator>());
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private static T Unwired<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static EffectivePermissions Holding(params (TenantFeature Feature, AccessLevel Level)[] grants) =>
        EffectivePermissions.Granting(grants.ToDictionary(g => g.Feature, g => g.Level));

    private InstalledComponent Component(Guid id, string key) => new(
        id, tenantId, Guid.NewGuid(), "prod", Guid.NewGuid(), key, key,
        EntKube.Contracts.Catalog.ComponentStatus.Installed, key, key, key, "1.0.0", null, null, null, DateTime.UtcNow);

    private List<string> RealmNames()
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return db.KeycloakRealms.AsNoTracking().Where(r => r.TenantId == tenantId).Select(r => r.RealmName).OrderBy(n => n).ToList();
    }

    private bool Refused(TenantFeature feature, AccessLevel level) =>
        toasts.Toasts.Any(t => t.Message == PermissionGuard.RefusalFor(feature, level));

    private static IElement Button(IRenderedComponent<IdentityTab> tab, string text) =>
        tab.FindAll("button").First(b => b.TextContent.Trim() == text);

    // ───────────────────────────── Opening a Keycloak instance ─────────────────────────────

    private async Task<IRenderedComponent<IdentityTab>> OpenTheInstanceAsync()
    {
        IRenderedComponent<IdentityTab> tab = Render<IdentityTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.FindAll("button").Should().Contain(b => b.TextContent.Contains("Manage Realms")));

        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Contains("Manage Realms")).Click());
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Staff"));

        return tab;
    }

    /// <summary>
    /// ⭐ Opening an instance used to bring EntKube's list of its realms up to date with Keycloak —
    /// writing the realms it did not know yet — for anybody who could see the section.
    /// </summary>
    [Fact]
    public async Task A_viewer_opening_an_instance_is_shown_the_known_realms_and_imports_nothing()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.View));

        await OpenTheInstanceAsync();

        RealmNames().Should().Equal("staff");
        keycloak.Requests.Should().BeEmpty("a viewer opening an instance does not even ask Keycloak");
        toasts.Toasts.Should().BeEmpty("nobody asked to import, so nobody is told it was refused");
    }

    [Fact]
    public async Task Whoever_may_change_the_instance_imports_the_realms_Keycloak_holds_as_it_opens()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit));

        await OpenTheInstanceAsync();

        RealmNames().Should().Equal("customers", "staff");
    }

    // ───────────────────────────── Deleting a realm ─────────────────────────────

    private async Task DeleteTheStaffRealmAsync()
    {
        IRenderedComponent<IdentityTab> tab = await OpenTheInstanceAsync();

        await tab.InvokeAsync(() => tab.Find("button[aria-label='Delete realm Staff']").Click());

        if (tab.FindAll("button").Any(b => b.TextContent.Trim() == "Delete realm"))
        {
            await tab.InvokeAsync(() => Button(tab, "Delete realm").Click());
        }
    }

    [Fact]
    public async Task Changing_realms_is_not_enough_to_delete_one()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit));

        await DeleteTheStaffRealmAsync();

        RealmNames().Should().Contain("staff");
        keycloak.Requests.Should().NotContain(r => r.StartsWith("DELETE", StringComparison.Ordinal));
        Refused(TenantFeature.Keycloak, AccessLevel.Manage).Should().BeTrue();
    }

    [Fact]
    public async Task Whoever_manages_identity_deletes_a_realm()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Manage));

        await DeleteTheStaffRealmAsync();

        RealmNames().Should().NotContain("staff");
        keycloak.Requests.Should().Contain($"DELETE {KeycloakAdminApi.BaseUrl}/admin/realms/staff");
    }

    // ───────────────────────────── The directory ─────────────────────────────

    private async Task<IRenderedComponent<LdapTab>> OpenTheOrgUnitsAsync()
    {
        IRenderedComponent<LdapTab> tab = Render<LdapTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Org Units"));

        await tab.InvokeAsync(() => tab.FindAll("a.nav-link").First(a => a.TextContent.Contains("Org Units")).Click());
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("ou=people").And.Contain("Add organizational unit"));

        return tab;
    }

    private async Task RemoveThePeopleOuAsync()
    {
        IRenderedComponent<LdapTab> tab = await OpenTheOrgUnitsAsync();

        await tab.InvokeAsync(() => tab.Find("button.btn-outline-danger").Click());

        if (tab.FindAll("button").Any(b => b.TextContent.Trim() == "Delete"))
        {
            await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Trim() == "Delete").Click());
        }
    }

    private bool PeopleOuExists()
    {
        using DataServicesDbContext db = ((IDbContextFactory<DataServicesDbContext>)testDb.Factory).CreateDbContext();
        return db.OpenLdapOrganizationalUnits.AsNoTracking().Any(o => o.Id == peopleOuId);
    }

    [Fact]
    public async Task Seeing_the_directory_is_not_enough_to_remove_an_entry_from_it()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.View));

        await RemoveThePeopleOuAsync();

        PeopleOuExists().Should().BeTrue();
        Refused(TenantFeature.Keycloak, AccessLevel.Edit).Should().BeTrue();
    }

    [Fact]
    public async Task Whoever_may_change_the_directory_removes_an_entry()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit));

        await RemoveThePeopleOuAsync();

        PeopleOuExists().Should().BeFalse();
    }

    /// <summary>
    /// "Save &amp; Apply" saves the directory and re-installs its Helm release. Refused, it does
    /// neither: the base DN typed on the page is not stored, and the install is never reached.
    /// </summary>
    [Fact]
    public async Task Seeing_the_directory_is_not_enough_to_apply_it_to_the_cluster()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.View));
        IRenderedComponent<LdapTab> tab = Render<LdapTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Save &amp; Apply to cluster"));

        await tab.InvokeAsync(() => tab.FindAll("button").First(b => b.TextContent.Contains("Apply to cluster")).Click());

        using DataServicesDbContext db = ((IDbContextFactory<DataServicesDbContext>)testDb.Factory).CreateDbContext();
        db.OpenLdapComponentConfigs.AsNoTracking().Single(c => c.Id == ldapConfigId).BaseDn.Should().Be("dc=entit,dc=se");
        Refused(TenantFeature.Keycloak, AccessLevel.Edit).Should().BeTrue();
        toasts.Toasts.Should().NotContain(t => t.Message.StartsWith("Apply failed", StringComparison.Ordinal),
            "the install is never reached");
    }

    // ───────────────────────────── A realm's mail password ─────────────────────────────

    private async Task<string> OpenTheStaffRealmSettingsAsync()
    {
        IRenderedComponent<IdentityTab> tab = await OpenTheInstanceAsync();

        await tab.InvokeAsync(() => tab.Find("button[aria-label='Manage realm Staff']").Click());
        tab.WaitForAssertion(() => tab.FindAll("button[role='tab']").Should().Contain(b => b.TextContent.Trim() == "Settings"));
        await tab.InvokeAsync(() => tab.FindAll("button[role='tab']").First(b => b.TextContent.Trim() == "Settings").Click());
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Save Settings"));

        return tab.Find("input[type='password']").GetAttribute("value") ?? "";
    }

    /// <summary>
    /// ⭐ An older or external Keycloak returns the realm's SMTP password as it is stored, and the
    /// settings tab put it in the page as the value of a password field — for anybody who could see
    /// the section.
    /// </summary>
    [Fact]
    public async Task Whoever_may_not_see_secrets_is_shown_the_mask_in_place_of_the_realms_mail_password()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit));

        string shown = await OpenTheStaffRealmSettingsAsync();

        shown.Should().Be("**********",
            "the page never holds the password; on a save the service puts the stored one back only for the same server and user");
    }

    [Fact]
    public async Task Whoever_may_see_secrets_is_shown_the_realms_mail_password()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));

        string shown = await OpenTheStaffRealmSettingsAsync();

        shown.Should().Be(KeycloakAdminApi.SmtpPassword);
    }

    // ───────────────────────────── A client's secret ─────────────────────────────

    private async Task<IRenderedComponent<IdentityTab>> OpenThePortalClientsCredentialsAsync()
    {
        IRenderedComponent<IdentityTab> tab = await OpenTheInstanceAsync();

        await tab.InvokeAsync(() => tab.Find("button[aria-label='Manage realm Staff']").Click());
        tab.WaitForAssertion(() => tab.FindAll("button[role='tab']").Should().Contain(b => b.TextContent.Trim() == "Clients"));
        await tab.InvokeAsync(() => tab.FindAll("button[role='tab']").First(b => b.TextContent.Trim() == "Clients").Click());
        tab.WaitForAssertion(() => tab.FindAll("button[aria-label='Edit client portal']").Should().NotBeEmpty());

        await tab.InvokeAsync(() => tab.Find("button[aria-label='Edit client portal']").Click());
        tab.WaitForAssertion(() => tab.FindAll("button[role='tab']").Should().Contain(b => b.TextContent.Trim() == "Credentials",
            "the Credentials tab is where the secret is regenerated, so it is offered to anybody who may open the client"));
        await tab.InvokeAsync(() => tab.FindAll("button[role='tab']").First(b => b.TextContent.Trim() == "Credentials").Click());
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("Regenerate Secret"));

        return tab;
    }

    /// <summary>
    /// ⭐ The Credentials tab was hidden from whoever may not see secrets, which hid the Regenerate
    /// Secret button with it — although regenerating asks only for the right to change the realm,
    /// and the secret it mints is shown to whoever minted it.
    /// </summary>
    [Fact]
    public async Task Whoever_may_not_see_secrets_is_told_the_current_one_is_hidden_and_may_still_regenerate_it()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit));

        IRenderedComponent<IdentityTab> tab = await OpenThePortalClientsCredentialsAsync();

        keycloak.Requests.Should().NotContain($"GET {KeycloakAdminApi.ClientSecretUrl}", "the current secret is never fetched for them");
        tab.Markup.Should().Contain("The current secret is hidden").And.NotContain(KeycloakAdminApi.CurrentClientSecret);
        Refused(TenantFeature.Secrets, AccessLevel.View).Should().BeFalse("opening a tab is not refused with a toast");

        await tab.InvokeAsync(() => Button(tab, "Regenerate Secret").Click());
        await tab.InvokeAsync(() => Button(tab, "Regenerate").Click());

        tab.WaitForAssertion(() => keycloak.Requests.Should().Contain($"POST {KeycloakAdminApi.ClientSecretUrl}"));
        tab.WaitForAssertion(() => tab.Markup.Should().Contain(KeycloakAdminApi.RegeneratedClientSecret,
            "a secret the person has just minted is shown at the level that minted it"));
    }

    [Fact]
    public async Task Whoever_may_see_secrets_is_shown_the_clients_current_secret()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit), (TenantFeature.Secrets, AccessLevel.View));

        IRenderedComponent<IdentityTab> tab = await OpenThePortalClientsCredentialsAsync();

        tab.WaitForAssertion(() => tab.Markup.Should().Contain(KeycloakAdminApi.CurrentClientSecret));
        tab.Markup.Should().NotContain("The current secret is hidden");
    }

    /// <summary>
    /// Opening the Credentials tab to anybody who may open the client brought the Regenerate
    /// Secret button to those who may only look, enabled, although regenerating changes the realm.
    /// The handler refuses them; the button now says so first.
    /// </summary>
    [Fact]
    public async Task Whoever_may_only_look_at_the_realm_is_offered_no_way_to_regenerate_the_secret()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.View));

        IRenderedComponent<IdentityTab> tab = await OpenThePortalClientsCredentialsAsync();

        Button(tab, "Regenerate Secret").HasAttribute("disabled").Should().BeTrue(
            "regenerating the secret changes the realm, which takes Keycloak: Edit");
    }

    // ───────────────────────────── The mail server's domains ─────────────────────────────

    private async Task<IRenderedComponent<MailTab>> OpenTheDomainsAsync()
    {
        IRenderedComponent<MailTab> tab = Render<MailTab>(p => p.Add(c => c.TenantId, tenantId));
        tab.WaitForAssertion(() => tab.FindAll("a.nav-link").Should().Contain(a => a.TextContent.Contains("Domains")));

        await tab.InvokeAsync(() => tab.FindAll("a.nav-link").First(a => a.TextContent.Contains("Domains")).Click());
        tab.WaitForAssertion(() => tab.Markup.Should().Contain("other.se"));

        return tab;
    }

    private static IElement RowOf(IRenderedComponent<MailTab> tab, string domain) =>
        tab.FindAll("tr").First(r => r.QuerySelector("td")?.TextContent.Trim() == domain);

    private StalwartMailDomain StoredOtherDomain()
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return db.StalwartMailDomains.AsNoTracking().Single(d => d.Id == otherDomainId);
    }

    /// <summary>
    /// The domain's fields save as they are left, and by then the field has already changed the
    /// domain on the page. Refused, the save puts the stored domain back, so the page does not show
    /// a relaying switch that was never stored.
    /// </summary>
    [Fact]
    public async Task Seeing_the_mail_server_is_not_enough_to_let_a_domain_relay_and_the_page_says_so()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.View));
        IRenderedComponent<MailTab> tab = await OpenTheDomainsAsync();

        await tab.InvokeAsync(() => RowOf(tab, "other.se").QuerySelectorAll("input[type='checkbox']")[0].Change(true));

        StoredOtherDomain().AllowRelaying.Should().BeFalse();
        Refused(TenantFeature.Keycloak, AccessLevel.Edit).Should().BeTrue();
        tab.WaitForAssertion(() => RowOf(tab, "other.se").QuerySelectorAll("input[type='checkbox']")[0]
            .HasAttribute("checked").Should().BeFalse("the page puts back what is stored"));
    }

    [Fact]
    public async Task Whoever_may_change_the_mail_server_lets_a_domain_relay()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.Edit));
        IRenderedComponent<MailTab> tab = await OpenTheDomainsAsync();

        await tab.InvokeAsync(() => RowOf(tab, "other.se").QuerySelectorAll("input[type='checkbox']")[0].Change(true));

        StoredOtherDomain().AllowRelaying.Should().BeTrue();
    }

    /// <summary>
    /// Making a domain primary marked it so on the page before it saved. Refused, it is marked
    /// nowhere: not stored, and not shown.
    /// </summary>
    [Fact]
    public async Task Seeing_the_mail_server_is_not_enough_to_make_a_domain_primary()
    {
        permissions = Holding((TenantFeature.Keycloak, AccessLevel.View));
        IRenderedComponent<MailTab> tab = await OpenTheDomainsAsync();

        await tab.InvokeAsync(() => RowOf(tab, "other.se").QuerySelector("input[type='radio']")!.Change(true));

        StoredOtherDomain().IsPrimary.Should().BeFalse();
        RowOf(tab, "other.se").QuerySelector("input[type='radio']")!.HasAttribute("checked").Should().BeFalse();
        Refused(TenantFeature.Keycloak, AccessLevel.Edit).Should().BeTrue();
    }

    /// <summary>
    /// A Keycloak admin API that answers what these tests ask of it, and remembers every request:
    /// a token for the admin, the realms the server holds, and an empty answer to anything else.
    /// </summary>
    private sealed class KeycloakAdminApi : HttpMessageHandler, IHttpClientFactory
    {
        public const string BaseUrl = "https://sso.example.test";

        public const string SmtpPassword = "the-realms-smtp-password";

        public const string ClientSecretUrl = $"{BaseUrl}/admin/realms/staff/clients/c1/client-secret";

        public const string CurrentClientSecret = "the-clients-current-secret";

        public const string RegeneratedClientSecret = "a-freshly-minted-secret";

        public List<string> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            Requests.Add($"{request.Method} {url}");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(AnswerTo(request.Method, url), Encoding.UTF8, "application/json"),
            });
        }

        private static string AnswerTo(HttpMethod method, string url)
        {
            if (url.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal))
            {
                return """{"access_token":"token","expires_in":300}""";
            }

            if (method == HttpMethod.Get && url == $"{BaseUrl}/admin/realms")
            {
                return """[{"realm":"master","enabled":true},{"realm":"staff","enabled":true},{"realm":"customers","displayName":"Customers","enabled":true}]""";
            }

            if (method == HttpMethod.Get && url == $"{BaseUrl}/admin/realms/staff")
            {
                return "{\"realm\":\"staff\",\"smtpServer\":{\"host\":\"smtp.entit.se\",\"auth\":\"true\",\"user\":\"noreply\",\"password\":\""
                    + SmtpPassword + "\"}}";
            }

            // The staff realm has one confidential client, whose secret is read and regenerated
            // on its Credentials tab.
            if (method == HttpMethod.Get && url == $"{BaseUrl}/admin/realms/staff/clients?max=200")
            {
                return """[{"id":"c1","clientId":"portal","enabled":true}]""";
            }

            if (method == HttpMethod.Get && url == $"{BaseUrl}/admin/realms/staff/clients/c1")
            {
                return """{"id":"c1","clientId":"portal","enabled":true}""";
            }

            if (url == ClientSecretUrl)
            {
                return method == HttpMethod.Post
                    ? "{\"value\":\"" + RegeneratedClientSecret + "\"}"
                    : "{\"value\":\"" + CurrentClientSecret + "\"}";
            }

            return "[]";
        }
    }
}
