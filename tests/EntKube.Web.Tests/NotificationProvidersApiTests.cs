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
/// The tenant's notification providers over HTTP, as an agent meets them: read at Alerting: View,
/// saved and tested at Edit, removed at Manage, and never answering the password or client secret
/// that is saved with them.
///
/// <para>The story: the token's tenant has a mail server with a password. An agent reads it, tries
/// to point it inside the platform, and removes the Graph registration the tenant does not have.
/// What each route decides is tested below the HTTP layer in
/// <see cref="NotificationProviderOperationsTests"/>; here it is the scopes, the statuses and
/// what crosses the wire.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class NotificationProvidersApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;

    private const string Password = "np-s3cret-on-the-wire";

    public NotificationProvidersApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Clear();

        using TelemetryDbContextScope scope = new(fixture);
        scope.Db.Set<NotificationProviderConfig>().Add(new NotificationProviderConfig
        {
            TenantId = fixture.TokenTenantId,
            ProviderType = NotificationProviderType.Smtp,
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                host = "8.8.8.8", port = 587, from = "alerts@entit.test", username = "alerts", password = Password, enableSsl = true,
            }),
            IsEnabled = true,
        });
        scope.Db.SaveChanges();
    }

    public void Dispose() => Clear();

    private void Clear()
    {
        using TelemetryDbContextScope scope = new(fixture);
        scope.Db.Set<NotificationProviderConfig>().RemoveRange(
            scope.Db.Set<NotificationProviderConfig>().Where(c => c.TenantId == fixture.TokenTenantId));
        scope.Db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, string Body)> CallAsync(string method, string url, string scope, object? body = null)
    {
        (HttpStatusCode status, _, string raw) = await fixture.SendForResponseAsync(
            method, url, scope, body is null ? null : JsonSerializer.Serialize(body));
        return (status, raw);
    }

    [Fact]
    public async Task Reading_answers_the_mail_server_but_never_its_password()
    {
        (HttpStatusCode status, string body) = await CallAsync("GET", "/api/v1/notification-providers", ApiScopes.AlertsRead);

        status.Should().Be(HttpStatusCode.OK, body);
        JsonElement smtp = JsonDocument.Parse(body).RootElement.GetProperty("smtp");
        smtp.GetProperty("host").GetString().Should().Be("8.8.8.8");
        smtp.GetProperty("hasPassword").GetBoolean().Should().BeTrue();
        body.Should().NotContain(Password);
    }

    [Fact]
    public async Task Saving_is_Edit_and_a_mail_server_inside_the_platform_is_a_bad_request()
    {
        object inside = new { host = "169.254.169.254", port = 80, password = "x" };

        (HttpStatusCode atRead, _) = await CallAsync("PUT", "/api/v1/notification-providers/smtp", ApiScopes.AlertsRead, inside);
        (HttpStatusCode atWrite, string refusal) = await CallAsync("PUT", "/api/v1/notification-providers/smtp", ApiScopes.AlertsWrite, inside);

        atRead.Should().Be(HttpStatusCode.Forbidden);
        atWrite.Should().Be(HttpStatusCode.BadRequest, refusal);
        refusal.Should().Contain("refused");
    }

    [Fact]
    public async Task Removing_is_Manage_and_what_the_tenant_does_not_have_is_not_found()
    {
        (HttpStatusCode atWrite, _) = await CallAsync("DELETE", "/api/v1/notification-providers/teams-graph", ApiScopes.AlertsWrite);
        (HttpStatusCode none, _) = await CallAsync("DELETE", "/api/v1/notification-providers/teams-graph", ApiScopes.AlertsManage);
        (HttpStatusCode removed, string body) = await CallAsync("DELETE", "/api/v1/notification-providers/smtp", ApiScopes.AlertsManage);

        atWrite.Should().Be(HttpStatusCode.Forbidden);
        none.Should().Be(HttpStatusCode.NotFound);
        removed.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.TryGetProperty("fallsBackToInstallation", out _).Should().BeTrue();
    }

    /// <summary>The shared host's telemetry tables, for seeding and clearing.</summary>
    private sealed class TelemetryDbContextScope : IDisposable
    {
        private readonly IServiceScope scope;

        public TelemetryDbContextScope(GeneratedOpenApiDocumentFixture fixture)
        {
            scope = fixture.Services.CreateScope();
            Db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<EntKube.Web.Data.Modules.TelemetryDbContext>>().CreateDbContext();
        }

        public EntKube.Web.Data.Modules.TelemetryDbContext Db { get; }

        public void Dispose()
        {
            Db.Dispose();
            scope.Dispose();
        }
    }
}
