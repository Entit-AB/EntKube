using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using EntKube.Contracts.Secrets;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// An app's vault through the API, so an agent can store, rotate, scope and sync an app's
/// secrets the way an operator does on the app's Vault tab — without ever being handed a value.
///
/// <para>The story: one tenant has an app, "shop", linked to two environments. Staging has a
/// cluster and locks the app's namespace; production has a cluster and a deployment of shop in its
/// own namespace. A third environment, "lab", has a cluster but shop is not linked to it. Shop's
/// vault holds a shared password, a staging-only API key, a TLS certificate and an OAuth client.
/// Another of our apps, "admin", has a secret of its own, and one of our clusters has a kubeconfig
/// secret that belongs to no app. A second tenant has an app and a secret, which every route here
/// must treat as though they do not exist.</para>
///
/// <para>⚠️ <b>No value ever comes back.</b> A token can write a secret and never read it: the list
/// carries names, scopes, sync targets, certificate and OAuth metadata, never a value, a private key
/// or a client secret. Revealing is a person's act on the page.</para>
///
/// <para>The page's levels: reading is <c>secrets:read</c> (Secrets: View), changing is
/// <c>secrets:write</c> (Edit), deleting is <c>secrets:manage</c> (Manage).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class AppVaultApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid stagingId = Guid.NewGuid();
    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid labId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid adminId = Guid.NewGuid();
    private readonly Guid stagingClusterId = Guid.NewGuid();
    private readonly Guid productionClusterId = Guid.NewGuid();
    private readonly Guid labClusterId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerClusterId = Guid.NewGuid();

    private readonly Guid unvaultedTenantId = Guid.NewGuid();
    private readonly Guid unvaultedCustomerId = Guid.NewGuid();
    private readonly Guid unvaultedAppId = Guid.NewGuid();

    private Guid passwordId;
    private Guid apiKeyId;
    private Guid tlsId;
    private Guid loginId;
    private Guid adminSecretId;
    private Guid kubeconfigSecretId;
    private Guid strangerSecretId;

    private const string Password = "pa55word-never-shown";
    private const string ApiKey = "api-key-never-shown";
    private const string ClientSecret = "client-secret-never-shown";

    private readonly string certificatePem;
    private readonly string privateKeyPem;

    public AppVaultApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        (certificatePem, privateKeyPem) = SelfSigned("CN=shop.example.test");
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private SecretsDbContext SecretsDb() =>
        fixture.Services.GetRequiredService<IDbContextFactory<SecretsDbContext>>().CreateDbContext();

    private string LockedNamespace => $"shop-locked-{suffix}";

    private string ProductionNamespace => $"shop-prod-{suffix}";

    private static (string Certificate, string PrivateKey) SelfSigned(string subject)
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));

        return (certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using (ApplicationDbContext db = Db())
        {
            db.Tenants.AddRange(
                new Tenant { Id = strangerTenantId, Name = $"vstranger-{suffix}", Slug = $"vstranger-{suffix}" },
                new Tenant { Id = unvaultedTenantId, Name = $"vnone-{suffix}", Slug = $"vnone-{suffix}" });
            db.SaveChanges();

            db.Environments.AddRange(
                new Environment { Id = stagingId, TenantId = fixture.TokenTenantId, Name = $"vstaging-{suffix}" },
                new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"vproduction-{suffix}" },
                new Environment { Id = labId, TenantId = fixture.TokenTenantId, Name = $"vlab-{suffix}" },
                new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"vtheirs-{suffix}" });
            db.Customers.AddRange(
                new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"vault-cust-{suffix}" },
                new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"vault-scust-{suffix}" },
                new Customer { Id = unvaultedCustomerId, TenantId = unvaultedTenantId, Name = $"vault-ncust-{suffix}" });
            db.SaveChanges();

            db.KubernetesClusters.AddRange(
                new KubernetesCluster
                {
                    Id = stagingClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = stagingId,
                    Name = $"vault-staging-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
                },
                new KubernetesCluster
                {
                    Id = productionClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                    Name = $"vault-production-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
                },
                new KubernetesCluster
                {
                    Id = labClusterId, TenantId = fixture.TokenTenantId, EnvironmentId = labId,
                    Name = $"vault-lab-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
                },
                new KubernetesCluster
                {
                    Id = strangerClusterId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                    Name = $"vault-theirs-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
                });
            db.Apps.AddRange(
                new App { Id = shopId, CustomerId = customerId, Name = $"vshop-{suffix}" },
                new App { Id = adminId, CustomerId = customerId, Name = $"vadmin-{suffix}" },
                new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"vtheirs-{suffix}" },
                new App { Id = unvaultedAppId, CustomerId = unvaultedCustomerId, Name = $"vnone-{suffix}" });
            db.SaveChanges();

            db.AppEnvironments.AddRange(
                new AppEnvironment { AppId = shopId, EnvironmentId = stagingId, Namespace = LockedNamespace },
                new AppEnvironment { AppId = shopId, EnvironmentId = productionId });
            db.AppDeployments.Add(new AppDeployment
            {
                Id = Guid.NewGuid(), AppId = shopId, Name = $"vshop-web-{suffix}", EnvironmentId = productionId,
                ClusterId = productionClusterId, Namespace = ProductionNamespace, Type = DeploymentType.Yaml,
            });
            db.SaveChanges();
        }

        using IServiceScope scope = fixture.Services.CreateScope();
        VaultService vault = scope.ServiceProvider.GetRequiredService<VaultService>();

        vault.InitializeVaultAsync(fixture.TokenTenantId).GetAwaiter().GetResult();
        vault.InitializeVaultAsync(strangerTenantId).GetAwaiter().GetResult();

        passwordId = vault.SetAppSecretAsync(fixture.TokenTenantId, shopId, "DB_PASSWORD", Password).GetAwaiter().GetResult().Id;
        apiKeyId = vault.SetAppSecretAsync(fixture.TokenTenantId, shopId, "API_KEY", ApiKey, environmentId: stagingId).GetAwaiter().GetResult().Id;
        adminSecretId = vault.SetAppSecretAsync(fixture.TokenTenantId, adminId, "ADMIN_TOKEN", "admin-token").GetAwaiter().GetResult().Id;
        strangerSecretId = vault.SetAppSecretAsync(strangerTenantId, strangerAppId, "THEIR_PASSWORD", "theirs").GetAwaiter().GetResult().Id;
        kubeconfigSecretId = vault.SetClusterSecretAsync(fixture.TokenTenantId, stagingClusterId, "kubeconfig", "apiVersion: v1").GetAwaiter().GetResult().Id;

        vault.SetAppCertificateAsync(fixture.TokenTenantId, shopId, "tls",
            new CertificateBundle { Certificate = certificatePem, PrivateKey = privateKeyPem }).GetAwaiter().GetResult();
        vault.SetAppOAuthClientAsync(fixture.TokenTenantId, shopId, "login",
            new OAuthClientBundle
            {
                Provider = OAuthProvider.GenericOidc, ClientId = "shop-web", ClientSecret = ClientSecret,
                Issuer = "https://login.example.test/realms/shop",
            }).GetAwaiter().GetResult();

        using SecretsDbContext secrets = SecretsDb();
        tlsId = secrets.VaultSecrets.Single(s => s.AppId == shopId && s.Name == "tls").Id;
        loginId = secrets.VaultSecrets.Single(s => s.AppId == shopId && s.Name == "login").Id;
    }

    public void Dispose()
    {
        using (SecretsDbContext secrets = SecretsDb())
        {
            Guid[] apps = [shopId, adminId, strangerAppId, unvaultedAppId];
            List<Guid> ids = [.. secrets.VaultSecrets
                .Where(s => (s.AppId != null && apps.Contains(s.AppId.Value)) || s.Id == kubeconfigSecretId)
                .Select(s => s.Id)];

            secrets.VaultSecretVersions.RemoveRange(secrets.VaultSecretVersions.Where(v => ids.Contains(v.SecretId)));
            secrets.SaveChanges();
            secrets.VaultSecrets.RemoveRange(secrets.VaultSecrets.Where(s => ids.Contains(s.Id)));
            secrets.SaveChanges();
            secrets.SecretVaults.RemoveRange(secrets.SecretVaults.Where(v => v.TenantId == strangerTenantId || v.TenantId == unvaultedTenantId));
            secrets.SaveChanges();
        }

        using ApplicationDbContext db = Db();
        Guid[] environments = [stagingId, productionId, labId, strangerEnvironmentId];
        Guid[] appIds = [shopId, adminId, strangerAppId, unvaultedAppId];
        Guid[] clusters = [stagingClusterId, productionClusterId, labClusterId, strangerClusterId];

        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => appIds.Contains(d.AppId)));
        db.AppEnvironments.RemoveRange(db.AppEnvironments.Where(e => appIds.Contains(e.AppId)));
        db.SaveChanges();
        db.Apps.RemoveRange(db.Apps.Where(a => appIds.Contains(a.Id)));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => clusters.Contains(c.Id)));
        db.SaveChanges();
        db.Customers.RemoveRange(db.Customers.Where(c => c.Id == customerId || c.Id == strangerCustomerId || c.Id == unvaultedCustomerId));
        db.Environments.RemoveRange(db.Environments.Where(e => environments.Contains(e.Id)));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId || t.Id == unvaultedTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed, body);
    }

    private VaultSecret Stored(Guid id)
    {
        using SecretsDbContext secrets = SecretsDb();
        return secrets.VaultSecrets.AsNoTracking().Single(s => s.Id == id);
    }

    private string? ValueOf(Guid id)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<VaultService>()
            .GetSecretValueByIdAsync(fixture.TokenTenantId, id).GetAwaiter().GetResult();
    }

    private static JsonElement Named(JsonElement list, string name) =>
        list.GetProperty("secrets").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

    // ── Reading ──

    [Fact]
    public async Task ListAppSecrets_ShowsWhatEachSecretIs_AndNeverAValue()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/apps/{shopId}/secrets", ApiScopes.SecretsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("vaultInitialized").GetBoolean().Should().BeTrue();
        body.GetProperty("secrets").EnumerateArray().Select(s => s.GetProperty("name").GetString())
            .Should().BeEquivalentTo(["API_KEY", "DB_PASSWORD", "login", "tls"]);

        Named(body, "API_KEY").GetProperty("environmentId").GetGuid().Should().Be(stagingId);
        Named(body, "DB_PASSWORD").GetProperty("kind").GetString().Should().Be("Opaque");
        Named(body, "DB_PASSWORD").GetProperty("environmentId").ValueKind.Should().Be(JsonValueKind.Null);

        JsonElement tls = Named(body, "tls");
        tls.GetProperty("kind").GetString().Should().Be("Certificate");
        tls.GetProperty("certificate").GetProperty("subject").GetString().Should().Be("CN=shop.example.test");
        tls.GetProperty("certificate").GetProperty("expired").GetBoolean().Should().BeFalse();

        JsonElement login = Named(body, "login");
        login.GetProperty("kind").GetString().Should().Be("OAuthClient");
        login.GetProperty("oauthClient").GetProperty("clientId").GetString().Should().Be("shop-web");
        login.GetProperty("oauthClient").GetProperty("provider").GetString().Should().Be("GenericOidc");

        raw.Should().NotContain(Password).And.NotContain(ApiKey).And.NotContain(ClientSecret)
            .And.NotContain("PRIVATE KEY", "a private key is a value");
    }

    [Fact]
    public async Task ListAppSecrets_InOneEnvironment_HidesWhatIsBoundToAnother()
    {
        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/apps/{shopId}/secrets?environmentId={productionId}", ApiScopes.SecretsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("secrets").EnumerateArray().Select(s => s.GetProperty("name").GetString())
            .Should().BeEquivalentTo(["DB_PASSWORD", "login", "tls"], "API_KEY is staging's alone");
    }

    [Fact]
    public async Task ListAppSecrets_OfAStrangersAppOrEnvironment_IsNotFound()
    {
        (HttpStatusCode theirApp, _, _) =
            await CallAsync("GET", $"/api/v1/apps/{strangerAppId}/secrets", ApiScopes.SecretsRead);
        (HttpStatusCode theirEnvironment, _, _) =
            await CallAsync("GET", $"/api/v1/apps/{shopId}/secrets?environmentId={strangerEnvironmentId}", ApiScopes.SecretsRead);

        theirApp.Should().Be(HttpStatusCode.NotFound);
        theirEnvironment.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListAppSecretVersions_OnlyReachesTheAppsOwnSecrets()
    {
        await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets", ApiScopes.SecretsWrite,
            $$"""{"name":"DB_PASSWORD","value":"rotated"}""");

        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("GET", $"/api/v1/apps/{shopId}/secrets/{passwordId}/versions", ApiScopes.SecretsRead);
        (HttpStatusCode anotherApps, _, _) =
            await CallAsync("GET", $"/api/v1/apps/{shopId}/secrets/{adminSecretId}/versions", ApiScopes.SecretsRead);
        (HttpStatusCode noAppsAtAll, _, _) =
            await CallAsync("GET", $"/api/v1/apps/{shopId}/secrets/{kubeconfigSecretId}/versions", ApiScopes.SecretsRead);

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("versions").GetArrayLength().Should().Be(1);
        body.GetProperty("versions")[0].GetProperty("versionNumber").GetInt32().Should().Be(1);
        raw.Should().NotContain(Password);
        anotherApps.Should().Be(HttpStatusCode.NotFound, "admin's secret is not reached through shop");
        noAppsAtAll.Should().Be(HttpStatusCode.NotFound, "a cluster's kubeconfig is no app's secret");
    }

    // ── Writing values ──

    [Fact]
    public async Task SetAppSecret_StoresAnEnvironmentBoundSecret_AndNamesTheToken()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets",
            ApiScopes.SecretsWrite, $$"""{"name":"SMTP_PASSWORD","value":"smtp-secret","environmentId":"{{productionId}}"}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        raw.Should().NotContain("smtp-secret");
        Guid id = body.GetProperty("id").GetGuid();
        body.GetProperty("environmentId").GetGuid().Should().Be(productionId);

        VaultSecret stored = Stored(id);
        stored.AppId.Should().Be(shopId);
        stored.EnvironmentId.Should().Be(productionId);
        stored.UpdatedBy.Should().StartWith("api-token:");
        ValueOf(id).Should().Be("smtp-secret");
    }

    [Fact]
    public async Task SetAppSecret_OverOneOfTheSameName_KeepsTheOldValueAsAVersion()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets",
            ApiScopes.SecretsWrite, """{"name":"DB_PASSWORD","value":"rotated"}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("id").GetGuid().Should().Be(passwordId);
        ValueOf(passwordId).Should().Be("rotated");
        Stored(passwordId).UpdatedBy.Should().StartWith("api-token:");

        using SecretsDbContext secrets = SecretsDb();
        secrets.VaultSecretVersions.Count(v => v.SecretId == passwordId).Should().Be(1);
    }

    [Fact]
    public async Task SetAppSecret_WhereACertificateHasThatName_IsRefusedAndLeavesItACertificate()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets",
            ApiScopes.SecretsWrite, """{"name":"tls","value":"not a certificate"}""");

        status.Should().Be(HttpStatusCode.Conflict, raw);
        body.GetProperty("detail").GetString().Should().Contain("Certificate");
        Stored(tlsId).SecretType.Should().Be(VaultSecretType.Certificate);
    }

    [Fact]
    public async Task SetAppSecret_WithANameKubernetesCannotUse_IsABadRequest()
    {
        (HttpStatusCode status, _, string raw) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets",
            ApiScopes.SecretsWrite, """{"name":"has space","value":"x"}""");
        (HttpStatusCode empty, _, _) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets",
            ApiScopes.SecretsWrite, """{"name":"OK_NAME","value":""}""");

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        empty.Should().Be(HttpStatusCode.BadRequest, "an empty value is not a secret");
    }

    [Fact]
    public async Task SetAppSecret_ForAStrangersAppOrEnvironment_IsNotFoundAndWritesNothing()
    {
        (HttpStatusCode theirApp, _, _) = await CallAsync("PUT", $"/api/v1/apps/{strangerAppId}/secrets",
            ApiScopes.SecretsWrite, """{"name":"PLANTED","value":"x"}""");
        (HttpStatusCode theirEnvironment, _, _) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets",
            ApiScopes.SecretsWrite, $$"""{"name":"PLANTED","value":"x","environmentId":"{{strangerEnvironmentId}}"}""");

        theirApp.Should().Be(HttpStatusCode.NotFound);
        theirEnvironment.Should().Be(HttpStatusCode.NotFound);

        using SecretsDbContext secrets = SecretsDb();
        secrets.VaultSecrets.Any(s => s.Name == "PLANTED").Should().BeFalse();
    }

    [Fact]
    public async Task SetAppSecret_WithAppsWrite_IsForbidden()
    {
        (HttpStatusCode status, _, _) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets",
            ApiScopes.AppsWrite, """{"name":"DB_PASSWORD","value":"x"}""");

        status.Should().Be(HttpStatusCode.Forbidden, "the vault has scopes of its own");
        ValueOf(passwordId).Should().Be(Password);
    }

    [Fact]
    public async Task SetAppSecret_WhenTheTenantHasNoVault_IsRefused()
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        IAppVaultOperations vault = scope.ServiceProvider.GetRequiredService<IAppVaultOperations>();

        AppSecretChange change = await vault.SetSecretAsync(
            unvaultedTenantId, unvaultedAppId, new AppSecretValue("KEY", "value", null), "api-token:test");
        AppSecretList? list = await vault.ListAsync(unvaultedTenantId, unvaultedAppId, null);

        change.Outcome.Should().Be(VaultOutcome.Refused);
        change.Refusal.Should().Contain("vault");
        list!.VaultInitialized.Should().BeFalse();
        list.Secrets.Should().BeEmpty();
    }

    [Fact]
    public async Task SetAppCertificate_StoresItAndListsItsSubject_AndRefusesWhatIsNotACertificate()
    {
        (string certificate, string key) = SelfSigned("CN=api.example.test");
        string json = JsonSerializer.Serialize(new { name = "api-tls", certificate, privateKey = key });

        (HttpStatusCode status, JsonElement body, string raw) =
            await CallAsync("PUT", $"/api/v1/apps/{shopId}/certificates", ApiScopes.SecretsWrite, json);
        (HttpStatusCode bad, JsonElement badBody, _) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/certificates",
            ApiScopes.SecretsWrite, """{"name":"broken","certificate":"not pem"}""");
        (HttpStatusCode overOpaque, _, _) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/certificates",
            ApiScopes.SecretsWrite, JsonSerializer.Serialize(new { name = "DB_PASSWORD", certificate, privateKey = key }));

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("kind").GetString().Should().Be("Certificate");
        body.GetProperty("certificate").GetProperty("subject").GetString().Should().Be("CN=api.example.test");
        raw.Should().NotContain("PRIVATE KEY");
        Stored(body.GetProperty("id").GetGuid()).UpdatedBy.Should().StartWith("api-token:");

        bad.Should().Be(HttpStatusCode.BadRequest);
        badBody.GetProperty("detail").GetString().Should().Contain("PEM");
        overOpaque.Should().Be(HttpStatusCode.Conflict, "a password does not quietly become a certificate");
        Stored(passwordId).SecretType.Should().Be(VaultSecretType.Opaque);
    }

    [Fact]
    public async Task SetAppOAuthClient_StoresIt_AndRefusesAnUnknownProviderOrAMissingSecret()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/oauth-clients",
            ApiScopes.SecretsWrite,
            """{"name":"entra","provider":"Entra","clientId":"abc","clientSecret":"entra-secret","directoryId":"contoso"}""");
        (HttpStatusCode unknown, _, _) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/oauth-clients",
            ApiScopes.SecretsWrite, """{"name":"other","provider":"Myspace","clientId":"abc","clientSecret":"x"}""");
        (HttpStatusCode noSecret, _, _) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/oauth-clients",
            ApiScopes.SecretsWrite, """{"name":"other","provider":"GenericOidc","clientId":"abc"}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("kind").GetString().Should().Be("OAuthClient");
        body.GetProperty("oauthClient").GetProperty("provider").GetString().Should().Be("Entra");
        body.GetProperty("oauthClient").GetProperty("directoryId").GetString().Should().Be("contoso");
        raw.Should().NotContain("entra-secret");
        unknown.Should().Be(HttpStatusCode.BadRequest);
        noSecret.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// A provider is one of the names the page offers, and nothing that merely resembles one. A
    /// lenient parse would take a number as whichever provider has that position, or a list as
    /// the providers combined; a lenient match would take any text that contains a name.
    /// </summary>
    [Theory]
    [InlineData("7")]
    [InlineData("Entra,Google")]
    [InlineData("EntraID")]
    public async Task SetAppOAuthClient_TakesOnlyAProvidersExactName(string provider)
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT", $"/api/v1/apps/{shopId}/oauth-clients",
            ApiScopes.SecretsWrite,
            $$"""{"name":"near-miss","provider":"{{provider}}","clientId":"abc","clientSecret":"x","directoryId":"contoso"}""");

        status.Should().Be(HttpStatusCode.BadRequest, raw);
        body.GetProperty("detail").GetString().Should().Contain("is not a provider");
    }

    // ── Scope ──

    [Fact]
    public async Task ChangeAppSecretScope_MovesItBetweenSharedAndAnEnvironment()
    {
        (HttpStatusCode shared, JsonElement body, string raw) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{apiKeyId}/scope", ApiScopes.SecretsWrite, """{"environmentId":null}""");
        (HttpStatusCode same, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{apiKeyId}/scope", ApiScopes.SecretsWrite, """{"environmentId":null}""");
        (HttpStatusCode theirs, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{apiKeyId}/scope", ApiScopes.SecretsWrite, $$"""{"environmentId":"{{strangerEnvironmentId}}"}""");

        shared.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("environmentId").ValueKind.Should().Be(JsonValueKind.Null);
        Stored(apiKeyId).EnvironmentId.Should().BeNull();
        same.Should().Be(HttpStatusCode.Conflict, "it is already shared");
        theirs.Should().Be(HttpStatusCode.NotFound);
        Stored(apiKeyId).EnvironmentId.Should().BeNull();
    }

    [Fact]
    public async Task ChangeAppSecretScope_OfAnotherAppsSecret_IsNotFound()
    {
        (HttpStatusCode status, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{adminSecretId}/scope", ApiScopes.SecretsWrite, $$"""{"environmentId":"{{stagingId}}"}""");

        status.Should().Be(HttpStatusCode.NotFound);
        Stored(adminSecretId).EnvironmentId.Should().BeNull();
    }

    // ── Sync target ──

    [Fact]
    public async Task ConfigureAppSecretSync_InALockedEnvironment_UsesTheLockedNamespace()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{stagingClusterId}}","secretName":"shop-db"}""");
        (HttpStatusCode elsewhere, JsonElement elsewhereBody, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{stagingClusterId}}","secretName":"shop-db","namespace":"kube-system"}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("sync").GetProperty("namespace").GetString().Should().Be(LockedNamespace);
        elsewhere.Should().Be(HttpStatusCode.BadRequest);
        elsewhereBody.GetProperty("detail").GetString().Should().Contain(LockedNamespace);

        VaultSecret stored = Stored(passwordId);
        stored.SyncToKubernetes.Should().BeTrue();
        stored.KubernetesClusterId.Should().Be(stagingClusterId);
        stored.KubernetesNamespace.Should().Be(LockedNamespace);
        stored.KubernetesSecretName.Should().Be("shop-db");
    }

    [Fact]
    public async Task ConfigureAppSecretSync_WithoutALock_DefaultsToWhereTheAppIsDeployed()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{productionClusterId}}","secretName":"shop-db"}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("sync").GetProperty("namespace").GetString().Should().Be(ProductionNamespace);
    }

    [Fact]
    public async Task ConfigureAppSecretSync_RefusesAClusterOutsideTheSecretsReach()
    {
        (HttpStatusCode unlinked, JsonElement unlinkedBody, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{labClusterId}}","secretName":"shop-db","namespace":"shop"}""");
        (HttpStatusCode otherEnvironment, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{apiKeyId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{productionClusterId}}","secretName":"shop-api"}""");
        (HttpStatusCode theirs, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{strangerClusterId}}","secretName":"shop-db","namespace":"shop"}""");
        (HttpStatusCode noCluster, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            """{"enabled":true,"secretName":"shop-db"}""");
        (HttpStatusCode badName, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{productionClusterId}}","secretName":"Shop_DB"}""");

        unlinked.Should().Be(HttpStatusCode.BadRequest, "shop is not in the lab environment");
        unlinkedBody.GetProperty("detail").GetString().Should().Contain("environment");
        otherEnvironment.Should().Be(HttpStatusCode.BadRequest, "API_KEY is staging's, and this is production's cluster");
        theirs.Should().Be(HttpStatusCode.NotFound);
        noCluster.Should().Be(HttpStatusCode.BadRequest, "turning it on names where");
        badName.Should().Be(HttpStatusCode.BadRequest, "a Kubernetes Secret name is a DNS name");

        Stored(passwordId).SyncToKubernetes.Should().BeFalse();
        Stored(apiKeyId).SyncToKubernetes.Should().BeFalse();
    }

    [Fact]
    public async Task ConfigureAppSecretSync_Off_ForgetsTheTarget()
    {
        await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{productionClusterId}}","secretName":"shop-db"}""");

        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/sync", ApiScopes.SecretsWrite, """{"enabled":false}""");

        status.Should().Be(HttpStatusCode.OK, raw);
        body.GetProperty("sync").GetProperty("enabled").GetBoolean().Should().BeFalse();
        VaultSecret stored = Stored(passwordId);
        stored.SyncToKubernetes.Should().BeFalse();
        stored.KubernetesClusterId.Should().BeNull();
    }

    [Fact]
    public async Task ConfigureAppSecretSync_OfAnotherAppsSecret_IsNotFound()
    {
        (HttpStatusCode status, _, _) = await CallAsync("PUT",
            $"/api/v1/apps/{shopId}/secrets/{kubeconfigSecretId}/sync", ApiScopes.SecretsWrite,
            $$"""{"enabled":true,"clusterId":"{{productionClusterId}}","secretName":"stolen"}""");

        status.Should().Be(HttpStatusCode.NotFound, "a cluster's kubeconfig is no app's secret");
        Stored(kubeconfigSecretId).SyncToKubernetes.Should().BeFalse();
    }

    // ── History and the cluster ──

    [Fact]
    public async Task RollbackAppSecret_RestoresAnEarlierValue_OnlyFromItsOwnHistory()
    {
        await CallAsync("PUT", $"/api/v1/apps/{shopId}/secrets", ApiScopes.SecretsWrite,
            """{"name":"DB_PASSWORD","value":"rotated"}""");
        await CallAsync("PUT", $"/api/v1/apps/{adminId}/secrets", ApiScopes.SecretsWrite,
            """{"name":"ADMIN_TOKEN","value":"rotated-admin"}""");

        Guid versionId;
        Guid adminVersionId;

        using (SecretsDbContext secrets = SecretsDb())
        {
            versionId = secrets.VaultSecretVersions.Single(v => v.SecretId == passwordId).Id;
            adminVersionId = secrets.VaultSecretVersions.Single(v => v.SecretId == adminSecretId).Id;
        }

        (HttpStatusCode crossed, _, _) = await CallAsync("POST", $"/api/v1/apps/{shopId}/secrets/{passwordId}/rollback",
            ApiScopes.SecretsWrite, $$"""{"versionId":"{{adminVersionId}}"}""");
        ValueOf(passwordId).Should().Be("rotated", "another secret's version is not this one's history");

        (HttpStatusCode status, _, string raw) = await CallAsync("POST", $"/api/v1/apps/{shopId}/secrets/{passwordId}/rollback",
            ApiScopes.SecretsWrite, $$"""{"versionId":"{{versionId}}"}""");

        crossed.Should().Be(HttpStatusCode.NotFound);
        status.Should().Be(HttpStatusCode.OK, raw);
        raw.Should().NotContain(Password);
        ValueOf(passwordId).Should().Be(Password);
        Stored(passwordId).UpdatedBy.Should().StartWith("api-token:");
    }

    [Fact]
    public async Task RefreshAppSecretFromCluster_WithNoTarget_SaysSo()
    {
        (HttpStatusCode status, JsonElement body, string raw) = await CallAsync("POST",
            $"/api/v1/apps/{shopId}/secrets/{passwordId}/refresh", ApiScopes.SecretsWrite);
        (HttpStatusCode anotherApps, _, _) = await CallAsync("POST",
            $"/api/v1/apps/{shopId}/secrets/{adminSecretId}/refresh", ApiScopes.SecretsWrite);

        status.Should().Be(HttpStatusCode.Conflict, raw);
        body.GetProperty("detail").GetString().Should().Contain("cluster");
        anotherApps.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Deleting ──

    [Fact]
    public async Task DeleteAppSecret_RemovesTheAppsOwnSecret_AndNothingElse()
    {
        (HttpStatusCode write, _, _) = await CallAsync("DELETE", $"/api/v1/apps/{shopId}/secrets/{passwordId}", ApiScopes.SecretsWrite);
        (HttpStatusCode anotherApps, _, _) = await CallAsync("DELETE", $"/api/v1/apps/{shopId}/secrets/{adminSecretId}", ApiScopes.SecretsManage);
        (HttpStatusCode kubeconfig, _, _) = await CallAsync("DELETE", $"/api/v1/apps/{shopId}/secrets/{kubeconfigSecretId}", ApiScopes.SecretsManage);
        (HttpStatusCode theirs, _, _) = await CallAsync("DELETE", $"/api/v1/apps/{strangerAppId}/secrets/{strangerSecretId}", ApiScopes.SecretsManage);
        (HttpStatusCode deleted, _, string raw) = await CallAsync("DELETE", $"/api/v1/apps/{shopId}/secrets/{passwordId}", ApiScopes.SecretsManage);

        write.Should().Be(HttpStatusCode.Forbidden, "deleting is Manage");
        anotherApps.Should().Be(HttpStatusCode.NotFound);
        kubeconfig.Should().Be(HttpStatusCode.NotFound);
        theirs.Should().Be(HttpStatusCode.NotFound);
        deleted.Should().Be(HttpStatusCode.NoContent, raw);

        using SecretsDbContext secrets = SecretsDb();
        secrets.VaultSecrets.Any(s => s.Id == passwordId).Should().BeFalse();
        secrets.VaultSecrets.Count(s => s.Id == adminSecretId || s.Id == kubeconfigSecretId || s.Id == strangerSecretId)
            .Should().Be(3);
    }

    // ── Who may hand out each scope ──

    [Theory]
    [InlineData(ApiScopes.SecretsRead, "Secrets:View")]
    [InlineData(ApiScopes.SecretsWrite, "Secrets:Edit")]
    [InlineData(ApiScopes.SecretsManage, "Secrets:Manage")]
    public void VaultScopes_AskWhatTheVaultTabAsksForTheSameAction(string scope, params string[] page)
    {
        ApiScopes.RolesNeededFor(scope).Select(r => $"{r.Feature}:{r.Level}").Should().BeEquivalentTo(page);
    }
}
