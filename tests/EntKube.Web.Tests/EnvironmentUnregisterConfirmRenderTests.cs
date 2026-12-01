using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using EntKube.Web.Components.Pages.Shared;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EntKube.Web.Tests;

/// <summary>
/// The environments list's "Unregister" confirmation, rendered.
///
/// <para>Before this, the confirmation was a plain "Unregister / Cancel" pair: the page called the
/// delete, and an environment that held anything failed on a foreign key with nothing on the page
/// to say why. Now the confirmation first asks what unregistering would mean and shows it: what
/// refuses it and what to do first, what goes with it, and the secrets bound to it, which go only
/// on a button that says so. Whatever the unregister answers stays on the page.</para>
/// </summary>
public class EnvironmentUnregisterConfirmRenderTests : BunitContext, IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb;
    private readonly VaultService vault;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid envId = Guid.NewGuid();
    private readonly Guid appId = Guid.NewGuid();
    private readonly ToastService toasts = new();

    public EnvironmentUnregisterConfirmRenderTests()
    {
        testDb = new InterceptingTestDb(TestRootKey);
        vault = testDb.CreateVaultService();

        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            Guid customerId = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            ctx.Environments.Add(new Data.Environment { Id = envId, TenantId = tenantId, Name = "test" });
            ctx.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Region Skåne" });
            ctx.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "journal" });
            ctx.SaveChanges();
        }

        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();

        Services.AddSingleton(new TenantService(testDb.Factory, vault, new EntKube.Web.Modules.Api.CatalogApi(testDb.Factory)));
        Services.AddSingleton(toasts);
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs("ops@entit.se"));
        Services.AddScoped<CurrentActor>();
    }

    public new void Dispose()
    {
        testDb.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The reported case: a cluster is still registered in the environment. The confirmation says
    /// so, names it, and offers only Cancel.
    /// </summary>
    [Fact]
    public void What_refuses_it_is_listed_and_only_cancel_is_offered()
    {
        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            ctx.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = envId, Name = "test-a", ApiServerUrl = "https://a.example.invalid",
            });
            ctx.SaveChanges();
        }

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        cut.WaitForElement("[data-test=unregister-blockers]").TextContent.Should().Contain("test-a");
        cut.Find("[data-test=unregister-cancel]").Should().NotBeNull();
        cut.FindAll("[data-test=unregister-plain]").Should().BeEmpty();
        cut.FindAll("[data-test=unregister-with-secrets]").Should().BeEmpty();
    }

    [Fact]
    public void What_goes_with_it_is_listed_and_unregistering_forgets_it_and_tells_the_page()
    {
        SeedQuota();
        bool unregistered = false;

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => unregistered = true);

        cut.WaitForElement("[data-test=unregister-settings]").TextContent.Should().Contain("Resource quotas: journal");
        cut.Find("[data-test=unregister-plain]").Click();

        cut.WaitForAssertion(() => unregistered.Should().BeTrue());

        using ApplicationDbContext check = testDb.CreateContext();
        check.Environments.Any(e => e.Id == envId).Should().BeFalse();

        // Recorded under the signed-in person's name.
        check.AuditEvents.Single(e => e.Action == "UnregisterEnvironment").PerformedBy.Should().Be("ops@entit.se");
    }

    /// <summary>
    /// A secret bound to the environment is listed by name, by whose it is and by kind, and the
    /// only way on is a button that says it removes it.
    /// </summary>
    [Fact]
    public async Task Secrets_bound_to_it_are_listed_and_go_only_on_a_button_that_says_so()
    {
        VaultSecret secret = await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "test-only", environmentId: envId);
        bool unregistered = false;

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => unregistered = true);

        cut.WaitForElement("[data-test=unregister-credentials]");
        Rows(cut, "unregister-credentials").Should().BeEquivalentTo(
            new List<string[]> { new[] { "DB_PASSWORD", "journal", "App secret" } });
        cut.FindAll("[data-test=unregister-plain]").Should().BeEmpty();

        IElement button = cut.Find("[data-test=unregister-with-secrets]");
        button.TextContent.Trim().Should().Be("Unregister and remove this secret");
        button.Click();

        cut.WaitForAssertion(() => unregistered.Should().BeTrue());

        using ApplicationDbContext check = testDb.CreateContext();
        check.VaultSecrets.Any(s => s.Id == secret.Id).Should().BeFalse();
        check.Environments.Any(e => e.Id == envId).Should().BeFalse();
    }

    /// <summary>
    /// Removing secrets needs Secrets: Manage as well as Environments: Manage. Somebody with only
    /// the environment permission is told so, the button is not offered, and a click sent past the
    /// disabled button is refused in the handler — nothing goes.
    /// </summary>
    [Fact]
    public async Task Without_Secrets_Manage_the_secrets_are_not_removed_even_past_the_disabled_button()
    {
        VaultSecret secret = await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "test-only", environmentId: envId);
        EffectivePermissions environmentsOnly = Holding(environments: AccessLevel.Manage, secrets: AccessLevel.Edit);

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(environmentsOnly, () => { });

        cut.WaitForElement("[data-test=unregister-with-secrets]");
        cut.Markup.Should().Contain("Secrets: Manage");

        await ClickAnywayAsync(cut, "[data-test=unregister-with-secrets]");

        toasts.Toasts.Select(t => t.Message).Should().Contain(PermissionGuard.RefusalFor(TenantFeature.Secrets, AccessLevel.Manage));

        using ApplicationDbContext check = testDb.CreateContext();
        check.VaultSecrets.Any(s => s.Id == secret.Id).Should().BeTrue();
        check.Environments.Any(e => e.Id == envId).Should().BeTrue();
    }

    /// <summary>
    /// Unregistering an environment is the environment's Manage. Below it the confirmation says so
    /// and reads nothing: the plan names secrets, clusters and people, which this section's own
    /// permission does not cover.
    /// </summary>
    [Fact]
    public async Task Without_Environments_Manage_nothing_is_read_or_offered()
    {
        SeedQuota();
        await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "test-only", environmentId: envId);
        EffectivePermissions editOnly = Holding(environments: AccessLevel.Edit, secrets: AccessLevel.Manage);

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(editOnly, () => { });

        cut.WaitForElement("[data-test=unregister-refused]").TextContent.Should().Contain("Environments: Manage");
        cut.Markup.Should().NotContain("DB_PASSWORD").And.NotContain("Resource quotas");
        cut.FindAll("[data-test=unregister-plain]").Should().BeEmpty();
        cut.FindAll("[data-test=unregister-with-secrets]").Should().BeEmpty();

        using ApplicationDbContext check = testDb.CreateContext();
        check.Environments.Any(e => e.Id == envId).Should().BeTrue();
    }

    /// <summary>
    /// The unregister went through, but telling the page failed. The confirmation says the
    /// environment is gone and only the refresh failed — so nobody reads it as a failed unregister
    /// and tries again.
    /// </summary>
    [Fact]
    public void A_failed_refresh_after_the_unregister_is_not_reported_as_a_failed_unregister()
    {
        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(
            EffectivePermissions.Everything, () => throw new InvalidOperationException("list unavailable"));

        cut.WaitForElement("[data-test=unregister-plain]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-test=unregister-error]").TextContent
            .Should().Contain("was unregistered").And.Contain("list unavailable"));
        cut.Markup.Should().Contain("<strong>test</strong> was unregistered");

        using ApplicationDbContext check = testDb.CreateContext();
        check.Environments.Any(e => e.Id == envId).Should().BeFalse();
    }

    /// <summary>
    /// The confirmation opened on an environment with nothing in it; a quota was added before the
    /// click. The unregister refuses, and the page shows why and the fresh list — the quota now
    /// on it — instead of removing it unseen.
    /// </summary>
    [Fact]
    public void Something_added_since_the_confirmation_opened_is_shown_instead_of_removed()
    {
        bool unregistered = false;

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => unregistered = true);

        IElement button = cut.WaitForElement("[data-test=unregister-plain]");
        SeedQuota();
        button.Click();

        cut.WaitForAssertion(() => cut.Find("[data-test=unregister-error]").TextContent.Should().Contain("changed"));
        cut.Find("[data-test=unregister-settings]").TextContent.Should().Contain("Resource quotas: journal");
        unregistered.Should().BeFalse();

        using ApplicationDbContext check = testDb.CreateContext();
        check.Environments.Any(e => e.Id == envId).Should().BeTrue();
    }

    /// <summary>The database refuses; the page shows the database's words instead of crashing.</summary>
    [Fact]
    public void A_database_refusal_is_shown_on_the_page()
    {
        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            ctx.Database.ExecuteSqlRaw(
                "CREATE TRIGGER refuse_environment_delete BEFORE DELETE ON Environments " +
                "BEGIN SELECT RAISE(ABORT, 'held by a reference nobody mapped'); END;");
        }

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        cut.WaitForElement("[data-test=unregister-plain]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-test=unregister-error]").TextContent.Should().Contain("held by a reference nobody mapped"));

        using ApplicationDbContext check = testDb.CreateContext();
        check.Environments.Any(e => e.Id == envId).Should().BeTrue();
    }

    /// <summary>
    /// The database refuses before the plan could be read again (a table it reads has gone from
    /// under it). The confirmation keeps what it showed rather than redrawing as if the environment
    /// took nothing along.
    /// </summary>
    [Fact]
    public void A_refusal_before_the_plan_is_read_again_keeps_what_was_shown()
    {
        SeedQuota();

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = RenderConfirm(EffectivePermissions.Everything, () => { });

        IElement button = cut.WaitForElement("[data-test=unregister-plain]");

        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            ctx.Database.ExecuteSqlRaw("DROP TABLE StalwartComponentConfigs;");
        }

        button.Click();

        cut.WaitForAssertion(() => cut.Find("[data-test=unregister-error]").TextContent.Should().Contain("StalwartComponentConfigs"));
        cut.Find("[data-test=unregister-settings]").TextContent.Should().Contain("Resource quotas: journal");
    }

    /// <summary>
    /// Somebody else unregistered the environment while this confirmation was open. The person is
    /// told it is gone, and the page is asked to read its list again.
    /// </summary>
    [Fact]
    public void An_environment_somebody_else_unregistered_tells_the_page_to_refresh()
    {
        bool gone = false;

        IRenderedComponent<EnvironmentUnregisterConfirm> cut = Render<EnvironmentUnregisterConfirm>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.EnvironmentId, envId)
            .Add(c => c.EnvironmentName, "test")
            .Add(c => c.OnUnregistered, () => { })
            .Add(c => c.OnGone, () => gone = true)
            .Add(c => c.OnCancel, () => { })
            .AddCascadingValue(EffectivePermissions.Everything));

        IElement button = cut.WaitForElement("[data-test=unregister-plain]");

        using (ApplicationDbContext ctx = testDb.CreateContext())
        {
            ctx.Environments.Where(e => e.Id == envId).ExecuteDelete();
        }

        button.Click();

        cut.WaitForAssertion(() => gone.Should().BeTrue());
        cut.Find("[data-test=unregister-error]").TextContent.Should().Contain("does not exist");
    }

    // ── The environments list ─────────────────────────────────────────────────

    /// <summary>The list offers the unregister only to whoever may do it: Environments: Manage.</summary>
    [Theory]
    [InlineData(AccessLevel.Manage, true)]
    [InlineData(AccessLevel.Edit, false)]
    public void The_list_offers_the_unregister_only_with_Environments_Manage(AccessLevel environments, bool offered)
    {
        IRenderedComponent<EnvironmentTab> tab = RenderTab(Holding(environments, AccessLevel.Manage));

        tab.WaitForAssertion(() => tab.Markup.Should().Contain("test"));
        tab.FindAll("button[title^='Unregister environment']").Count.Should().Be(offered ? 1 : 0);
    }

    /// <summary>
    /// From the list: open the confirmation, unregister, and the list reads itself again — the
    /// environment is no longer on it, and the confirmation is closed.
    /// </summary>
    [Fact]
    public void Unregistering_from_the_list_removes_it_from_the_list()
    {
        IRenderedComponent<EnvironmentTab> tab = RenderTab(EffectivePermissions.Everything);

        tab.WaitForElement("button[title^='Unregister environment']").Click();
        tab.WaitForElement("[data-test=unregister-plain]").Click();

        tab.WaitForAssertion(() => tab.FindAll("[data-test=unregister-confirm]").Should().BeEmpty());
        tab.Markup.Should().NotContain(">test<");
        tab.FindAll("button[title^='Unregister environment']").Should().BeEmpty();

        using ApplicationDbContext check = testDb.CreateContext();
        check.Environments.Any(e => e.Id == envId).Should().BeFalse();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private IRenderedComponent<EnvironmentTab> RenderTab(EffectivePermissions permissions)
    {
        Services.AddSingleton(vault);

        return Render<EnvironmentTab>(p => p
            .Add(c => c.TenantId, tenantId)
            .AddCascadingValue(permissions));
    }

    private IRenderedComponent<EnvironmentUnregisterConfirm> RenderConfirm(EffectivePermissions permissions, Action onUnregistered) =>
        Render<EnvironmentUnregisterConfirm>(p => p
            .Add(c => c.TenantId, tenantId)
            .Add(c => c.EnvironmentId, envId)
            .Add(c => c.EnvironmentName, "test")
            .Add(c => c.OnUnregistered, onUnregistered)
            .Add(c => c.OnCancel, () => { })
            .AddCascadingValue(permissions));

    private void SeedQuota()
    {
        using ApplicationDbContext ctx = testDb.CreateContext();
        ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = envId, MaxPods = 5 });
        ctx.SaveChanges();
    }

    /// <summary>Each row of a table in the confirmation, as the text of its cells.</summary>
    private static List<string[]> Rows(IRenderedComponent<EnvironmentUnregisterConfirm> cut, string table) =>
        cut.FindAll($"[data-test={table}] tbody tr")
            .Select(tr => tr.QuerySelectorAll("td").Select(td => string.Join(" ", td.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).ToArray())
            .ToList();

    /// <summary>Fires a button's handler although the page drew it disabled.</summary>
    private static async Task ClickAnywayAsync(IRenderedComponent<EnvironmentUnregisterConfirm> cut, string selector)
    {
        IElement button = cut.WaitForElement(selector);
        button.HasAttribute("disabled").Should().BeTrue("the page does not offer it");
        button.RemoveAttribute("disabled");

        await cut.InvokeAsync(() => button.Click());
    }

    private static EffectivePermissions Holding(AccessLevel environments, AccessLevel secrets) =>
        EffectivePermissions.Granting(new Dictionary<TenantFeature, AccessLevel>
        {
            [TenantFeature.Environments] = environments,
            [TenantFeature.Secrets] = secrets,
        });

    private sealed class SignedInAs(string name) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "test"))));
    }
}
