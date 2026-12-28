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
/// What the Notification Channels page asks before it deletes a channel.
///
/// <para>⚠️ It asked "Delete the notification channel? It will stop receiving alerts." Deleting a
/// channel also deletes every routing rule that sends to it, and the alerts those rules caught
/// then go to the next rule that matches, or to every channel the tenant has. The person
/// deleting "Pager" was not told that tomorrow's critical alerts would land in every channel,
/// nor that the rules they wrote were going with it. The question now names the rules, and
/// says where their alerts will go instead.</para>
/// </summary>
public class ChannelDeleteWarningTests : BunitContext, IDisposable
{
    private readonly SqliteConnection connection;
    private readonly ApplicationDbContext db;
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid strangerId = Guid.NewGuid();

    public ChannelDeleteWarningTests()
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

    [Fact]
    public async Task Deleting_a_channel_rules_send_to_names_those_rules_and_where_their_alerts_go()
    {
        // "Pager" is where two of the tenant's rules send critical alerts. A third rule sends
        // elsewhere, and is not this deletion's business.

        Guid pager = StoreChannel(tenantId, "Pager");
        Guid slack = StoreChannel(tenantId, "Ops Slack");
        StoreRule(tenantId, "critical to the pager", pager, priority: 10);
        StoreRule(tenantId, "payments on call", pager, priority: 20);
        StoreRule(tenantId, "everything else to Slack", slack, priority: 30);

        IRenderedComponent<NotificationChannels> page = await AskToDeleteAsync("Pager");

        page.Markup.Should().Contain("critical to the pager").And.Contain("payments on call");
        page.Markup.Should().Contain("2 routing rules");
        page.Markup.Should().Contain("every channel");
        page.Markup.Should().NotContain("everything else to Slack");
    }

    [Fact]
    public async Task Deleting_a_channel_no_rule_sends_to_asks_as_before()
    {
        StoreChannel(tenantId, "Pager");

        IRenderedComponent<NotificationChannels> page = await AskToDeleteAsync("Pager");

        page.Markup.Should().Contain("It will stop receiving alerts");
        page.Markup.Should().NotContain("routing rule");
    }

    [Fact]
    public async Task A_rule_of_another_tenant_is_never_named()
    {
        // A rule in another tenant that names this channel's id cannot route through it (a rule's
        // channel must be its own tenant's), and its name is that tenant's business.

        Guid pager = StoreChannel(tenantId, "Pager");
        StoreRule(strangerId, "their secret rule", pager, priority: 10);

        IRenderedComponent<NotificationChannels> page = await AskToDeleteAsync("Pager");

        page.Markup.Should().NotContain("their secret rule");
    }

    [Fact]
    public async Task Confirming_still_deletes_the_channel_and_its_rules()
    {
        Guid pager = StoreChannel(tenantId, "Pager");
        StoreRule(tenantId, "critical to the pager", pager, priority: 10);

        IRenderedComponent<NotificationChannels> page = await AskToDeleteAsync("Pager");
        // The question is asked above the cards; its Delete is the one that is not on a card.
        await page.InvokeAsync(() => page.FindAll("button")
            .First(b => b.TextContent.Trim() == "Delete" && b.Closest(".card") is null).Click());

        page.WaitForAssertion(() =>
            db.NotificationChannels.AsNoTracking().Any(c => c.Id == pager).Should().BeFalse());
        db.AlertRoutingRules.AsNoTracking().Any(r => r.ChannelId == pager).Should().BeFalse();
    }

    /// <summary>Opens the page and presses Delete on the named channel's card.</summary>
    private async Task<IRenderedComponent<NotificationChannels>> AskToDeleteAsync(string channelName)
    {
        IRenderedComponent<NotificationChannels> page =
            Render<NotificationChannels>(p => p.Add(c => c.TenantId, tenantId));
        page.WaitForAssertion(() => page.Markup.Should().Contain(channelName));

        await page.InvokeAsync(() => page.FindAll(".card")
            .First(card => card.TextContent.Contains(channelName))
            .QuerySelectorAll("button")
            .First(b => b.TextContent.Trim() == "Delete")
            .Click());

        page.WaitForAssertion(() => page.Markup.Should().Contain($"Delete the notification channel \"{channelName}\""));
        return page;
    }

    private Guid StoreChannel(Guid tenant, string name)
    {
        Guid id = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            Id = id,
            TenantId = tenant,
            Name = name,
            Type = NotificationChannelType.Slack,
            ConfigurationJson = "{\"webhookUrl\":\"https://hooks.slack.test/x\"}",
        });
        db.SaveChanges();

        return id;
    }

    private void StoreRule(Guid tenant, string name, Guid channelId, int priority)
    {
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            TenantId = tenant,
            Name = name,
            Priority = priority,
            ChannelId = channelId,
            MatchSeverity = "critical",
        });
        db.SaveChanges();
    }
}
