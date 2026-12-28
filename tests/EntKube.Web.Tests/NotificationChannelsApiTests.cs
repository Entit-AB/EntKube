using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// A tenant's notification channels through the API, so an agent can do what an operator does on
/// the Notification Channels page: see the channels and their latest deliveries, add one, switch one
/// on or off, send a test through it, and delete it.
///
/// <para>The story: the tenant has a pager webhook with a bearer token and a signing secret, and a
/// routing rule sending critical alerts to it. Its receiver lives on the platform's own loopback, so
/// the platform refuses to dial it — which is exactly what a test should say. One of the tenant's
/// customers keeps a channel of their own in the portal, and a second tenant has one too; every
/// route here must treat both as though they did not exist.</para>
///
/// <para>The page's levels: reading is <c>alerts:read</c> (Alerting: View), switching and testing
/// are <c>alerts:write</c> (Edit), adding and deleting are <c>alerts:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class NotificationChannelsApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid pagerId = Guid.NewGuid();
    private readonly Guid customersId = Guid.NewGuid();
    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerChannelId = Guid.NewGuid();

    public NotificationChannelsApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    /// <summary>The pager's secret address path, token and signing secret. No answer may ever carry any of them.</summary>
    private string PagerPath => $"P4g3rP4th{suffix}";

    private string PagerToken => $"PagerT0ken{suffix}";

    private string PagerSecret => $"PagerS3cret{suffix}";

    private string PagerName => $"nc-pager-{suffix}";

    /// <summary>⚠️ Staged, principals first: foreign keys are enforced in this host.</summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"ncstranger-{suffix}", Slug = $"ncstranger-{suffix}" });
        db.SaveChanges();

        // The pager is switched off, so no sync in this host can send it anything by accident.
        db.NotificationChannels.AddRange(
            new NotificationChannel
            {
                Id = pagerId, TenantId = fixture.TokenTenantId, Name = PagerName, Type = NotificationChannelType.Webhook,
                SeverityFilter = AlertSeverityFilter.CriticalOnly, IsEnabled = false,
                ConfigurationJson = JsonSerializer.Serialize(new
                {
                    url = $"https://127.0.0.1:9/hooks/{PagerPath}", token = PagerToken, secret = PagerSecret,
                }),
            },
            new NotificationChannel
            {
                Id = customersId, TenantId = fixture.TokenTenantId, CustomerId = Guid.NewGuid(), Name = $"nc-customers-{suffix}",
                Type = NotificationChannelType.Slack, IsEnabled = false, ConfigurationJson = "{\"webhookUrl\":\"https://hooks.example.invalid/c\"}",
            },
            new NotificationChannel
            {
                Id = strangerChannelId, TenantId = strangerTenantId, Name = $"nc-theirs-{suffix}",
                Type = NotificationChannelType.Slack, IsEnabled = false, ConfigurationJson = "{\"webhookUrl\":\"https://hooks.example.invalid/t\"}",
            });
        db.SaveChanges();

        // Far above anything else the shared host's tenant might hold, so it is tried last.
        db.AlertRoutingRules.Add(new AlertRoutingRule
        {
            TenantId = fixture.TokenTenantId, Name = $"critical to the pager {suffix}", Priority = 950,
            ChannelId = pagerId, MatchSeverity = "critical",
        });
        db.SaveChanges();
    }

    public void Dispose()
    {
        using ApplicationDbContext db = Db();

        db.AlertRoutingRules.RemoveRange(db.AlertRoutingRules.Where(r => r.Name.EndsWith(suffix)));
        db.SaveChanges();
        db.NotificationChannels.RemoveRange(db.NotificationChannels.Where(c => c.Name.EndsWith(suffix)));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 || body[0] is not ('{' or '[') ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    private NotificationChannel? Stored(Guid id)
    {
        using ApplicationDbContext db = Db();
        return db.NotificationChannels.AsNoTracking().SingleOrDefault(c => c.Id == id);
    }

    [Fact]
    public async Task ListAndGet_TheTenantsOwnChannels_NeverTheirConfiguration_NorACustomersOrAStrangers()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", "/api/v1/notification-channels", ApiScopes.AlertsRead);
        (HttpStatusCode one, JsonElement pager, string oneRaw) =
            await CallAsync("GET", $"/api/v1/notification-channels/{pagerId}", ApiScopes.AlertsRead);
        (HttpStatusCode customers, _, _) =
            await CallAsync("GET", $"/api/v1/notification-channels/{customersId}", ApiScopes.AlertsRead);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("GET", $"/api/v1/notification-channels/{strangerChannelId}", ApiScopes.AlertsRead);
        (HttpStatusCode incidentsOnly, _, _) =
            await CallAsync("GET", "/api/v1/notification-channels", ApiScopes.IncidentsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        string[] ours = [.. body.GetProperty("channels").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()!).Where(n => n.EndsWith(suffix))];
        ours.Should().Equal(PagerName);

        one.Should().Be(HttpStatusCode.OK, oneRaw);
        pager.GetProperty("transport").GetString().Should().Be("Webhook");
        pager.GetProperty("severityFilter").GetString().Should().Be("CriticalOnly");
        pager.GetProperty("hasBearerToken").GetBoolean().Should().BeTrue();
        pager.GetProperty("hasSigningSecret").GetBoolean().Should().BeTrue();

        foreach (string answered in new[] { raw, oneRaw })
        {
            answered.Should().NotContain(PagerPath).And.NotContain(PagerToken).And.NotContain(PagerSecret);
        }

        customers.Should().Be(HttpStatusCode.NotFound, "a channel a customer keeps in the portal is theirs");
        theirs.Should().Be(HttpStatusCode.NotFound);
        incidentsOnly.Should().Be(HttpStatusCode.Forbidden, "channels are the Alerting page's, at Alerting: View");
    }

    [Fact]
    public async Task Create_NeedsManage_StoresTheSecretsWithoutAnsweringThem_AndRefusesWhatTheFormWouldNot()
    {
        string body = JsonSerializer.Serialize(new
        {
            name = $"nc-receiver-{suffix}", type = "Webhook", webhookUrl = $"https://receiver.example.invalid/{PagerPath}",
            bearerToken = PagerToken, signingSecret = PagerSecret, severityFilter = "WarningAndAbove", isEnabled = false,
        });

        (HttpStatusCode writeOnly, _, _) = await CallAsync("POST", "/api/v1/notification-channels", ApiScopes.AlertsWrite, body);
        (HttpStatusCode created, JsonElement channel, string raw) =
            await CallAsync("POST", "/api/v1/notification-channels", ApiScopes.AlertsManage, body);
        (HttpStatusCode again, _, string againRaw) =
            await CallAsync("POST", "/api/v1/notification-channels", ApiScopes.AlertsManage, body);
        (HttpStatusCode noAddress, _, string noAddressRaw) = await CallAsync("POST", "/api/v1/notification-channels", ApiScopes.AlertsManage,
            JsonSerializer.Serialize(new { name = $"nc-nowhere-{suffix}", type = "Slack" }));

        writeOnly.Should().Be(HttpStatusCode.Forbidden, "adding a channel is the page's Manage");
        created.Should().Be(HttpStatusCode.OK, raw);
        raw.Should().NotContain(PagerPath).And.NotContain(PagerToken).And.NotContain(PagerSecret);
        channel.GetProperty("hasBearerToken").GetBoolean().Should().BeTrue();

        NotificationChannel stored = Stored(channel.GetProperty("id").GetGuid())!;
        stored.TenantId.Should().Be(fixture.TokenTenantId);
        stored.CustomerId.Should().BeNull();
        stored.IsEnabled.Should().BeFalse();
        stored.SeverityFilter.Should().Be(AlertSeverityFilter.WarningAndAbove);
        stored.ConfigurationJson.Should().Contain(PagerToken).And.Contain(PagerSecret);

        again.Should().Be(HttpStatusCode.Conflict, againRaw);
        noAddress.Should().Be(HttpStatusCode.BadRequest, noAddressRaw);

        using ApplicationDbContext db = Db();
        db.NotificationChannels.Count(c => c.Name == $"nc-receiver-{suffix}").Should().Be(1);
        db.NotificationChannels.Count(c => c.Name == $"nc-nowhere-{suffix}").Should().Be(0, "nothing refused may be stored");
    }

    [Fact]
    public async Task SetEnabled_NeedsWrite_AndCannotReachACustomersOrAStrangers()
    {
        string on = JsonSerializer.Serialize(new { enabled = true });

        (HttpStatusCode readOnly, _, _) =
            await CallAsync("PUT", $"/api/v1/notification-channels/{customersId}/enabled", ApiScopes.AlertsRead, on);
        (HttpStatusCode customers, _, _) =
            await CallAsync("PUT", $"/api/v1/notification-channels/{customersId}/enabled", ApiScopes.AlertsWrite, on);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("PUT", $"/api/v1/notification-channels/{strangerChannelId}/enabled", ApiScopes.AlertsWrite, on);
        (HttpStatusCode missing, _, _) =
            await CallAsync("PUT", $"/api/v1/notification-channels/{pagerId}/enabled", ApiScopes.AlertsWrite, "{}");

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        customers.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        missing.Should().Be(HttpStatusCode.BadRequest);
        Stored(customersId)!.IsEnabled.Should().BeFalse();
        Stored(strangerChannelId)!.IsEnabled.Should().BeFalse();

        // Off again at once, so no sync in the shared host sends the pager anything.
        (HttpStatusCode switchedOn, _, _) =
            await CallAsync("PUT", $"/api/v1/notification-channels/{pagerId}/enabled", ApiScopes.AlertsWrite, on);
        bool wasOn = Stored(pagerId)!.IsEnabled;
        await CallAsync("PUT", $"/api/v1/notification-channels/{pagerId}/enabled", ApiScopes.AlertsWrite,
            JsonSerializer.Serialize(new { enabled = false }));

        switchedOn.Should().Be(HttpStatusCode.NoContent);
        wasOn.Should().BeTrue();
        Stored(pagerId)!.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Test_SaysTheLoopbackReceiverWasRefused_WithoutRepeatingItsAddress()
    {
        (HttpStatusCode readOnly, _, _) = await CallAsync("POST", $"/api/v1/notification-channels/{pagerId}/test", ApiScopes.AlertsRead);
        (HttpStatusCode status, JsonElement test, string raw) =
            await CallAsync("POST", $"/api/v1/notification-channels/{pagerId}/test", ApiScopes.AlertsWrite);
        (HttpStatusCode theirs, _, _) =
            await CallAsync("POST", $"/api/v1/notification-channels/{strangerChannelId}/test", ApiScopes.AlertsWrite);

        readOnly.Should().Be(HttpStatusCode.Forbidden);
        status.Should().Be(HttpStatusCode.OK, raw);
        test.GetProperty("delivered").GetBoolean().Should().BeFalse();
        test.GetProperty("problem").GetString().Should().Contain("refused").And.Contain("loopback");
        raw.Should().NotContain(PagerPath).And.NotContain(PagerToken);
        theirs.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Delete_NeedsManage_NamesTheRoutingRulesThatWentWithIt_AndCannotReachACustomersOrAStrangers()
    {
        (HttpStatusCode writeOnly, _, _) = await CallAsync("DELETE", $"/api/v1/notification-channels/{pagerId}", ApiScopes.AlertsWrite);
        (HttpStatusCode customers, _, _) = await CallAsync("DELETE", $"/api/v1/notification-channels/{customersId}", ApiScopes.AlertsManage);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE", $"/api/v1/notification-channels/{strangerChannelId}", ApiScopes.AlertsManage);
        (HttpStatusCode deleted, JsonElement body, string raw) =
            await CallAsync("DELETE", $"/api/v1/notification-channels/{pagerId}", ApiScopes.AlertsManage);

        writeOnly.Should().Be(HttpStatusCode.Forbidden, "deleting a channel is the page's Manage");
        customers.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(customersId).Should().NotBeNull();
        Stored(strangerChannelId).Should().NotBeNull();

        deleted.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("routingRulesDeleted").EnumerateArray().Select(r => r.GetString())
            .Should().Equal($"critical to the pager {suffix}");
        Stored(pagerId).Should().BeNull();

        using ApplicationDbContext db = Db();
        db.AlertRoutingRules.Any(r => r.Name == $"critical to the pager {suffix}").Should().BeFalse();
    }
}
