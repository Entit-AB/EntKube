using Bunit;
using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// Adding a notification channel with the page's own form.
///
/// <para>⚠️ <b>It added nothing, of any type, since 3 July 2026.</b> Commit d7d1a8a4 put
/// <c>[Url]</c> on the form's webhook address and <c>[EmailAddress]</c> on its e-mail address.
/// Both attributes call an empty string invalid, and every type leaves one of the two empty: a
/// Slack, Teams or Webhook channel has no e-mail address, an Email channel has no URL. Blazor
/// validates every property on submit, the empty field is not drawn so its message never
/// showed, and the form has no summary — "Save Channel" simply did nothing. The address that
/// matters for the chosen type is now checked in the form's own <c>Validate</c>, and only
/// that one.</para>
///
/// <para>⚠️ <b>And a name the tenant already used went in.</b> Routing rules and the Incidents
/// page tell channels apart by name. SQL Server's unique index on (TenantId, CustomerId, Name)
/// counts two empty CustomerIds as equal and threw, which the page showed as a raw database
/// error; Postgres and SQLite count them as different and stored the duplicate. The API has
/// refused it since #611; the page now asks the same question, in the same words.</para>
/// </summary>
public class AddChannelFormTests : BunitContext, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid strangerId = Guid.NewGuid();

    public AddChannelFormTests()
    {
        Services.AddCascadingValue(_ => EffectivePermissions.Everything);

        connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = "entit" });
        db.Tenants.Add(new Tenant { Id = strangerId, Name = "Other", Slug = "other" });
        db.SaveChanges();

        TestDbContextFactory factory = new TestDbContextFactory(connection);
        IConfiguration config = new ConfigurationBuilder().Build();

        Services.AddSingleton<IDbContextFactory<TelemetryDbContext>>(factory);
        Services.AddSingleton(new ToastService());
        Services.AddSingleton(new NotificationProviderConfigService(factory));
        Services.AddSingleton(new NotificationService(
            Mock.Of<IHttpClientFactory>(), factory, config, NullLogger<NotificationService>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public new void Dispose()
    {
        db.Dispose();
        connection.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    // ───────────────────────────── Every type can be added ─────────────────────────────

    [Theory]
    [InlineData(nameof(NotificationChannelType.Slack), "input[placeholder^='https://hooks.slack.com']", "https://hooks.slack.com/services/T0/B0/x")]
    [InlineData(nameof(NotificationChannelType.Teams), "input[placeholder^='https://…webhook.office.com']", "https://entit.webhook.office.com/x")]
    [InlineData(nameof(NotificationChannelType.Email), "input[placeholder='ops@example.com']", "ops@entit.se")]
    [InlineData(nameof(NotificationChannelType.Webhook), "input[placeholder='https://…']", "https://hooks.entit.se/pager")]
    public async Task Each_type_is_added_with_only_its_own_address_filled_in(string type, string addressInput, string address)
    {
        await AddChannelAsync(type, "Ops", addressInput, address);

        NotificationChannel stored = db.NotificationChannels.AsNoTracking().Single(c => c.TenantId == tenantId);
        stored.Type.ToString().Should().Be(type);
        stored.ConfigurationJson.Should().Contain(address);
    }

    [Fact]
    public async Task A_webhook_address_that_is_not_a_URL_is_still_refused()
    {
        IRenderedComponent<NotificationChannels> page = await AddChannelAsync(
            nameof(NotificationChannelType.Slack), "Ops", "input[placeholder^='https://hooks.slack.com']", "hooks.slack.com/x");

        ChannelsOf(tenantId).Should().Be(0);
        page.Markup.Should().Contain("Enter a valid URL");
    }

    [Fact]
    public async Task An_email_address_that_is_not_one_is_still_refused()
    {
        IRenderedComponent<NotificationChannels> page = await AddChannelAsync(
            nameof(NotificationChannelType.Email), "Ops", "input[placeholder='ops@example.com']", "not an address");

        ChannelsOf(tenantId).Should().Be(0);
        page.Markup.Should().Contain("Enter a valid email address");
    }

    // ───────────────────────────── A name the tenant already uses ─────────────────────────────

    [Fact]
    public async Task A_name_the_tenant_already_uses_is_refused_whatever_its_case()
    {
        StoreChannel(tenantId, customerId: null, "Pager");

        IRenderedComponent<NotificationChannels> page = await AddSlackChannelAsync("pager");

        page.WaitForAssertion(() => page.Find(".modal .alert-danger").TextContent
            .Should().Contain("The tenant already has a notification channel called \"pager\""));
        ChannelsOf(tenantId).Should().Be(1);
    }

    [Fact]
    public async Task A_name_only_another_tenant_uses_is_free()
    {
        StoreChannel(strangerId, customerId: null, "Pager");

        await AddSlackChannelAsync("Pager");

        ChannelsOf(tenantId).Should().Be(1);
    }

    [Fact]
    public async Task A_name_only_a_customer_portal_channel_uses_is_free()
    {
        // A customer's own channel lives in the portal, not on this page, and is not the
        // tenant's to collide with: the API counts only the tenant's own channels too.
        // CustomerId is not a foreign key, so any customer id stands for one.

        StoreChannel(tenantId, customerId: Guid.NewGuid(), "Pager");

        await AddSlackChannelAsync("Pager");

        ChannelsOf(tenantId).Should().Be(2);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private Task<IRenderedComponent<NotificationChannels>> AddSlackChannelAsync(string name) =>
        AddChannelAsync(nameof(NotificationChannelType.Slack), name,
            "input[placeholder^='https://hooks.slack.com']", "https://hooks.slack.com/services/T0/B0/x");

    /// <summary>Opens the page, chooses a type, fills in the name and that type's address, and saves.</summary>
    private async Task<IRenderedComponent<NotificationChannels>> AddChannelAsync(
        string type, string name, string addressInput, string address)
    {
        IRenderedComponent<NotificationChannels> page =
            Render<NotificationChannels>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.FindAll("button").Any(b => b.TextContent.Contains("Add Channel")).Should().BeTrue());

        await page.InvokeAsync(() => page.FindAll("button").First(b => b.TextContent.Contains("Add Channel")).Click());
        await page.InvokeAsync(() => page.FindAll("button").First(b => b.TextContent.Trim() == type).Click());

        page.Find("input[placeholder='e.g. Ops Slack']").Change(name);
        page.Find(addressInput).Change(address);
        await page.InvokeAsync(() => page.Find("form").Submit());

        return page;
    }

    private int ChannelsOf(Guid tenant) =>
        db.NotificationChannels.AsNoTracking().Count(c => c.TenantId == tenant);

    private void StoreChannel(Guid tenant, Guid? customerId, string name)
    {
        db.NotificationChannels.Add(new NotificationChannel
        {
            TenantId = tenant,
            CustomerId = customerId,
            Name = name,
            Type = NotificationChannelType.Slack,
            ConfigurationJson = "{\"webhookUrl\":\"https://hooks.slack.test/x\"}",
        });
        db.SaveChanges();
    }
}
