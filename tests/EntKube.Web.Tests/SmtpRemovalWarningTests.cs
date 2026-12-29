using System.Security.Claims;
using System.Text.Json;
using Bunit;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EntKube.Web.Tests;

/// <summary>
/// What the Notification Providers page says will happen to e-mail when the tenant's own mail
/// server is removed or switched off.
///
/// <para>⚠️ It said "Email notification channels will stop delivering until it is
/// reconfigured." They do not, when the installation has a mail server of its own (the
/// <c>Smtp__*</c> settings, documented in docs/installing.md as the fallback): the tenant's alert
/// mail then goes out through the platform's relay, from the platform's address, and nothing on
/// the page said so. Someone removing the provider to stop mail leaving through a server, or
/// believing alerts had gone quiet, was told the opposite of what happens. The page now says
/// which of the two it will be. It never names the installation's server: that is the
/// operator's business, not the tenant's.</para>
/// </summary>
public class SmtpRemovalWarningTests : BunitContext, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly TestDbContextFactory factory;
    private readonly Guid tenantId = Guid.NewGuid();

    public SmtpRemovalWarningTests()
    {
        Services.AddCascadingValue(_ => EffectivePermissions.Everything);

        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = "entit" });
        db.SaveChanges();

        factory = new TestDbContextFactory(connection);

        Services.AddSingleton<IDbContextFactory<TelemetryDbContext>>(factory);
        Services.AddSingleton(new ToastService());
        Services.AddSingleton<AuthenticationStateProvider>(new SignedInAs());
        Services.AddSingleton(new NotificationProviderConfigService(factory));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Removing_the_tenant_mail_server_says_mail_goes_through_the_installation_when_it_has_one()
    {
        IRenderedComponent<NotificationProviders> page = RenderWith(installationMailServer: "relay.platform.internal");

        await ClickAsync(page, "Remove");

        string question = page.Find(".bi-exclamation-triangle").Parent!.TextContent;
        question.Should().Contain("installation's own mail server");
        question.Should().NotContain("stop delivering");

        // The installation's relay is the operator's, and its name is not the tenant's to know.
        page.Markup.Should().NotContain("relay.platform.internal");
    }

    [Fact]
    public async Task Removing_the_tenant_mail_server_says_mail_stops_when_the_installation_has_none()
    {
        // Pins the other branch: with nowhere to fall back to, "stop delivering" is the truth.

        IRenderedComponent<NotificationProviders> page = RenderWith(installationMailServer: null);

        await ClickAsync(page, "Remove");

        string question = page.Find(".bi-exclamation-triangle").Parent!.TextContent;
        question.Should().Contain("stop delivering");
        question.Should().NotContain("installation");
    }

    [Fact]
    public void Switching_the_tenant_mail_server_off_says_where_mail_goes_meanwhile()
    {
        IRenderedComponent<NotificationProviders> page = RenderWith(installationMailServer: "relay.platform.internal");

        page.Find("#smtpEnabled").Change(false);

        page.Markup.Should().Contain("goes out through the installation's own mail server");
    }

    [Fact]
    public void A_tenant_mail_server_that_is_on_says_nothing_about_the_installation()
    {
        IRenderedComponent<NotificationProviders> page = RenderWith(installationMailServer: "relay.platform.internal");

        page.Markup.Should().NotContain("installation's own mail server");
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>
    /// The page with the tenant's own SMTP provider stored and switched on, on an installation
    /// that has — or has not — a mail server of its own to fall back to.
    /// </summary>
    private IRenderedComponent<NotificationProviders> RenderWith(string? installationMailServer)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = installationMailServer,
        }).Build();

        Services.AddSingleton(config);

        // Seeded straight into the database: saving through the service checks the mail server
        // can be reached, and mail.entit.test is a name that never resolves.
        db.Set<NotificationProviderConfig>().Add(new NotificationProviderConfig
        {
            TenantId = tenantId,
            ProviderType = NotificationProviderType.Smtp,
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                host = "mail.entit.test",
                port = 587,
                from = "alerts@entit.test",
                username = "alerts",
                password = "s3cret-smtp",
                enableSsl = true,
            }),
            IsEnabled = true,
            UpdatedByUserId = "admin",
        });
        db.SaveChanges();

        IRenderedComponent<NotificationProviders> page = Render<NotificationProviders>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.FindAll("button").Any(b => b.TextContent.Trim() == "Remove").Should().BeTrue());

        return page;
    }

    private static Task ClickAsync(IRenderedComponent<NotificationProviders> page, string text) =>
        page.InvokeAsync(() => page.FindAll("button").First(b => b.TextContent.Trim() == text).Click());

    private sealed class SignedInAs : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "anna"), new Claim(ClaimTypes.NameIdentifier, "user-anna")], "test"))));
    }
}
