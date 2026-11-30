using System.Net;
using System.Text;
using System.Text.Json;
using EntKube.Contracts.Catalog;
using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A realm's mail server password, saved back by somebody who was never shown it.
///
/// <para>Whoever may not see secrets is shown Keycloak's own mask in place of the realm's SMTP
/// password, and the settings form sends whatever it holds back on a save. A current Keycloak
/// takes its mask back as "keep the password you have". An older or external Keycloak — the very
/// one that returned the password in plain text, which is why it was masked — stores what it is
/// given: the real password would be overwritten with ten asterisks, and the realm's mail would
/// stop. So the service, not the page, puts the stored password back in the mask's place: the
/// secret never has to enter the page to survive a save.</para>
/// </summary>
public sealed class KeycloakRealmSettingsMaskTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb testDb = new(TestRootKey);
    private readonly KeycloakAdminApi keycloak = new();
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid realmId = Guid.NewGuid();
    private readonly KeycloakService service;

    public KeycloakRealmSettingsMaskTests()
    {
        // One tenant, with a Keycloak EntKube knows one realm of, and the admin password it signs
        // in to Keycloak with in the vault.
        Guid environmentId = Guid.NewGuid();
        Guid clusterId = Guid.NewGuid();
        Guid componentId = Guid.NewGuid();
        Guid configId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
            db.Set<Data.Environment>().Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "prod" });
            db.KubernetesClusters.Add(new KubernetesCluster
            {
                Id = clusterId, TenantId = tenantId, EnvironmentId = environmentId,
                Name = "prod", ApiServerUrl = "https://k8s.example.com",
            });
            db.ClusterComponents.Add(new ClusterComponent
            {
                Id = componentId, ClusterId = clusterId, Name = "keycloak",
                ComponentType = "Helm", ReleaseName = "keycloak", Namespace = "iam",
            });
            db.KeycloakComponentConfigs.Add(new KeycloakComponentConfig
            {
                Id = configId, TenantId = tenantId, ClusterComponentId = componentId, DisplayName = "SSO",
                AdminUrl = KeycloakAdminApi.BaseUrl, AdminUsername = "admin",
            });
            db.KeycloakRealms.Add(new KeycloakRealm
            {
                Id = realmId, KeycloakComponentConfigId = configId, TenantId = tenantId,
                RealmName = "staff", DisplayName = "Staff",
            });
            db.SaveChanges();
        }

        VaultService vault = testDb.CreateVaultService();
        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
        vault.SetComponentSecretAsync(tenantId, componentId, "KC_BOOTSTRAP_ADMIN_PASSWORD", "admin-password")
            .GetAwaiter().GetResult();

        service = new KeycloakService(testDb.Factory, vault, keycloak, null!, new Mock<ICatalogApi>().Object, null!);
    }

    public void Dispose()
    {
        testDb.Dispose();
        GC.SuppressFinalize(this);
    }

    // The mail server password in the one realm update Keycloak was sent.
    private string SentSmtpPassword()
    {
        keycloak.PutBodies.Should().ContainSingle("one save is one realm update");

        using JsonDocument sent = JsonDocument.Parse(keycloak.PutBodies[0]);
        return sent.RootElement.GetProperty("smtpServer").GetProperty("password").GetString() ?? "";
    }

    /// <summary>
    /// ⭐ The page held the mask in place of a password its viewer may not see, and saving the
    /// realm's settings sent the mask to Keycloak as the new password.
    /// </summary>
    [Fact]
    public async Task UpdateRealmSettingsAsync_WithTheMaskInPlaceOfThePassword_SendsTheStoredPassword()
    {
        // Arrange — the settings as the page holds them for somebody who may not see secrets.
        KeycloakRealmSettings settings = await service.GetRealmSettingsAsync(tenantId, realmId);
        settings.SmtpPassword = KeycloakService.SecretMask;

        // Act
        await service.UpdateRealmSettingsAsync(tenantId, realmId, settings);

        // Assert — Keycloak is handed the password it already stores, not ten asterisks.
        SentSmtpPassword().Should().Be(KeycloakAdminApi.StoredSmtpPassword);
    }

    /// <summary>
    /// The other side: a password somebody typed is the new password, and is sent as typed.
    /// </summary>
    [Fact]
    public async Task UpdateRealmSettingsAsync_WithANewPassword_SendsTheNewPassword()
    {
        // Arrange
        KeycloakRealmSettings settings = await service.GetRealmSettingsAsync(tenantId, realmId);
        settings.SmtpPassword = "a-new-smtp-password";

        // Act
        await service.UpdateRealmSettingsAsync(tenantId, realmId, settings);

        // Assert
        SentSmtpPassword().Should().Be("a-new-smtp-password");
    }

    /// <summary>
    /// An older Keycloak's admin API: a token for the admin, the staff realm with its mail server's
    /// password in plain text, and an empty answer to anything else. It keeps the body of every
    /// realm update it is sent.
    /// </summary>
    private sealed class KeycloakAdminApi : HttpMessageHandler, IHttpClientFactory
    {
        public const string BaseUrl = "https://sso.example.test";

        public const string StoredSmtpPassword = "the-realms-smtp-password";

        public List<string> PutBodies { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();

            if (request.Method == HttpMethod.Put && request.Content is not null)
            {
                PutBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            string body = url.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal)
                ? """{"access_token":"token","expires_in":300}"""
                : url == $"{BaseUrl}/admin/realms/staff" && request.Method == HttpMethod.Get
                    ? "{\"realm\":\"staff\",\"smtpServer\":{\"host\":\"smtp.entit.se\",\"port\":\"465\",\"auth\":\"true\",\"user\":\"noreply\",\"password\":\""
                        + StoredSmtpPassword + "\"}}"
                    : "{}";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
