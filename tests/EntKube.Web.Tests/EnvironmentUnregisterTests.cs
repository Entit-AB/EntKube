using EntKube.Web.Data;
using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Tests;

/// <summary>
/// Unregistering an environment: EntKube forgets the deployment stage, and nothing on any cluster
/// is touched.
///
/// <para><b>The bug this covers.</b> Unregistering an environment that still held anything — a
/// cluster, an app linked to it, a quota, a policy — failed on a Restrict key
/// (<c>KubernetesClusters.EnvironmentId</c> and seventeen others), and the page did not catch it.
/// Two references did not fail at all, which was worse: an app secret and a registry credential
/// bound to the environment are let go by a set-null key, and an app secret with no environment
/// is one <i>shared by every environment of the app</i>. A production secret would have quietly
/// become a test secret too.</para>
///
/// <para>What happens instead:</para>
/// <list type="bullet">
/// <item>Things with a page of their own, and decisions of their own, refuse it: the clusters
/// registered in it (each cluster's own unregister says what goes with it), a deployment of it on
/// a cluster elsewhere, its storage, just-in-time access that may be live, a git repository that
/// signs in with its credential, a secret of it that something outside it uses.</item>
/// <item>Settings that only mean something inside the environment are listed and go with it.</item>
/// <item>Secrets and credentials bound to it are listed by name and go only when the person
/// explicitly asks; they are never unbound.</item>
/// </list>
///
/// <para>Backed by relational SQLite with its foreign keys enforced, so a missed reference fails
/// here the way it failed in production.</para>
/// </summary>
public class EnvironmentUnregisterTests : IDisposable
{
    private static readonly byte[] TestRootKey = Convert.FromBase64String(TestServices.TestRootKeyBase64);

    private readonly InterceptingTestDb db;
    private readonly VaultService vault;
    private readonly TenantService tenants;

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Guid envId = Guid.NewGuid();
    private readonly Guid otherEnvId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid appId = Guid.NewGuid();
    private readonly Guid otherEnvClusterId = Guid.NewGuid();
    private readonly string userId = Guid.NewGuid().ToString();

    public EnvironmentUnregisterTests()
    {
        db = new InterceptingTestDb(TestRootKey);
        vault = db.CreateVaultService();
        tenants = new TenantService(db.Factory, vault, new EntKube.Web.Modules.Api.CatalogApi(db.Factory));

        // One tenant with two environments: "test", the one being unregistered, and "production",
        // which stays and has a cluster of its own. One customer with one app.
        using ApplicationDbContext ctx = db.CreateContext();
        ctx.Tenants.Add(new Tenant { Id = tenantId, Name = "ENTIT", Slug = $"entit-{tenantId:N}" });
        ctx.Environments.AddRange(
            new Data.Environment { Id = envId, TenantId = tenantId, Name = "test" },
            new Data.Environment { Id = otherEnvId, TenantId = tenantId, Name = "production" });
        ctx.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, Name = "Region Skåne" });
        ctx.Apps.Add(new App { Id = appId, CustomerId = customerId, Name = "journal" });
        ctx.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = otherEnvClusterId, TenantId = tenantId, EnvironmentId = otherEnvId,
            Name = "prod-a", ApiServerUrl = "https://a.example.invalid",
        });

        // Just-in-time grants name the person they were for.
        ctx.Users.Add(new ApplicationUser
        {
            Id = userId, UserName = "ops@entit.se", NormalizedUserName = "OPS@ENTIT.SE",
            Email = "ops@entit.se", NormalizedEmail = "OPS@ENTIT.SE", SecurityStamp = Guid.NewGuid().ToString(),
        });
        ctx.SaveChanges();

        vault.InitializeVaultAsync(tenantId).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        db.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── Nothing in it ─────────────────────────────────────────────────────────

    [Fact]
    public async Task UnregisterEnvironment_WithNothingInIt_ForgetsIt()
    {
        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().BeEmpty();
        plan.Settings.Should().BeEmpty();
        plan.Credentials.Should().BeEmpty();

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.Environments.AnyAsync(e => e.Id == envId)).Should().BeFalse();
        (await check.Environments.AnyAsync(e => e.Id == otherEnvId)).Should().BeTrue();
    }

    /// <summary>Another tenant's environment is answered exactly like one that does not exist.</summary>
    [Fact]
    public async Task UnregisterEnvironment_OfAnotherTenant_IsNotFoundAndKeepsIt()
    {
        Guid strangerTenant = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.Tenants.Add(new Tenant { Id = strangerTenant, Name = "Stranger", Slug = $"stranger-{strangerTenant:N}" });
            await ctx.SaveChangesAsync();
        }

        (await tenants.GetEnvironmentUnregisterPlanAsync(strangerTenant, envId)).Should().BeNull();

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(strangerTenant, envId, EnvironmentUnregisterPlan.Empty);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.NotFound);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.Environments.AnyAsync(e => e.Id == envId)).Should().BeTrue();
    }

    // ── What refuses it ───────────────────────────────────────────────────────

    /// <summary>
    /// The reported failure: an environment with a cluster in it. The cluster's own unregister is
    /// where its deployments, links and settings are shown and decided on, so this one refuses and
    /// sends the person there — rather than crashing on the cluster's Restrict key.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithClustersInIt_IsRefusedNamingThemAndDeletesNothing()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.KubernetesClusters.AddRange(
                new KubernetesCluster { Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = envId, Name = "test-b", ApiServerUrl = "https://b.example.invalid" },
                new KubernetesCluster { Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = envId, Name = "test-a", ApiServerUrl = "https://c.example.invalid" });
            ctx.AppEnvironments.Add(new AppEnvironment { AppId = appId, EnvironmentId = envId });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("test-a, test-b").And.Contain("Unregister each");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);
        result.Message.Should().Contain("test-a, test-b");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.Environments.AnyAsync(e => e.Id == envId)).Should().BeTrue();
        (await check.KubernetesClusters.CountAsync(c => c.EnvironmentId == envId)).Should().Be(2);
        (await check.AppEnvironments.AnyAsync(l => l.EnvironmentId == envId)).Should().BeTrue();
    }

    /// <summary>
    /// A deployment of this environment that runs on a cluster registered elsewhere. No cluster's
    /// unregister would take it, so it is named here.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithADeploymentOnAClusterElsewhere_IsRefusedNamingIt()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AppDeployments.Add(new AppDeployment
            {
                Id = Guid.NewGuid(), AppId = appId, Name = "journal-test", EnvironmentId = envId,
                ClusterId = otherEnvClusterId, Namespace = "journal",
            });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("journal/journal-test").And.Contain("prod-a");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.AppDeployments.AnyAsync(d => d.EnvironmentId == envId)).Should().BeTrue();
    }

    /// <summary>
    /// A storage link names a bucket and carries its credentials, and data services anywhere may
    /// back up to it. Deleting the environment would cascade it away and quietly leave those
    /// backups with no target, so the Storage page — where it is removed deliberately — goes first.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithStorageInIt_IsRefusedNamingTheStorage()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.StorageLinks.Add(new StorageLink { Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = envId, Name = "backups" });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("backups").And.Contain("Storage page");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.StorageLinks.AnyAsync(l => l.EnvironmentId == envId)).Should().BeTrue();
    }

    /// <summary>
    /// Just-in-time access waiting for a decision, or approved and not torn down, may be live on a
    /// cluster. Each refuses with what to do; a grant that is over is history and goes.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithPendingOrLiveAccess_IsRefusedAndHistoryWouldGo()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.JitGrants.AddRange(
                Grant("pending@entit.se", approved: false, endedLongAgo: false),
                Grant("active@entit.se", approved: true, endedLongAgo: false),
                Grant("history@entit.se", approved: true, endedLongAgo: true));
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().HaveCount(2);
        plan.Blockers.Should().ContainSingle(b => b.Contains("pending@entit.se") && b.Contains("Deny or withdraw"));
        plan.Blockers.Should().ContainSingle(b => b.Contains("active@entit.se") && b.Contains("Revoke it first"));
        plan.Settings.Should().Contain("Just-in-time access history: 1 grant");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.JitGrants.CountAsync(g => g.EnvironmentId == envId)).Should().Be(3);
    }

    [Fact]
    public async Task UnregisterEnvironment_WithOnlyAccessHistory_RemovesTheHistory()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.JitGrants.Add(Grant("history@entit.se", approved: true, endedLongAgo: true));
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;
        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.JitGrants.AnyAsync(g => g.EnvironmentId == envId)).Should().BeFalse();

        // A grant is the only record that access was given, so what its row said outlives it.
        AuditEvent kept = await check.AuditEvents.SingleAsync(e => e.Action == "RemoveJitGrantRecord");
        kept.Details.Should().Contain("history@entit.se").And.Contain("journal").And.Contain("Reason: Incident")
            .And.Contain("environment test");
    }

    /// <summary>
    /// A grant that ran out but whose access EntKube has not yet removed from the cluster. Nobody
    /// can revoke it any more, so the refusal does not ask them to; it says EntKube retries on its own.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithExpiredAccessNotYetRemoved_IsRefusedWithoutAskingForARevoke()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            JitGrant expired = Grant("expired@entit.se", approved: true, endedLongAgo: false);
            expired.ApprovedAt = DateTime.UtcNow.AddHours(-3);
            expired.ExpiresAt = DateTime.UtcNow.AddHours(-2);
            ctx.JitGrants.Add(expired);
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("expired@entit.se").And.Contain("retries that on its own").And.NotContain("Revoke");
    }

    /// <summary>
    /// A git repository signs in with a customer's git credential, and the credential belongs to
    /// this environment. Removing the credential would set the repository's link to nothing, and
    /// its next clone would fail with no word as to why.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenAGitRepositorySignsInWithItsCredential_IsRefused()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid credentialId = Guid.NewGuid();
            ctx.CustomerGitCredentials.Add(new CustomerGitCredential
            {
                Id = credentialId, CustomerId = customerId, TenantId = tenantId, EnvironmentId = envId, Name = "gitlab-test",
            });
            ctx.GitRepositories.Add(new GitRepository
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Name = "journal-config",
                Url = "https://git.example.invalid/journal-config.git", CustomerGitCredentialId = credentialId,
            });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("journal-config").And.Contain("gitlab-test");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.CustomerGitCredentials.AnyAsync(c => c.EnvironmentId == envId)).Should().BeTrue();
    }

    /// <summary>
    /// A certificate bound to this environment that a distribution outside it mirrors. Removing the
    /// secret would leave the distribution pointing at nothing.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenASecretOfItIsUsedOutsideIt_IsRefused()
    {
        VaultSecret certificate = await vault.SetAppSecretAsync(tenantId, appId, "partner-cert", "-----BEGIN-----", environmentId: envId);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.CertificateDistributions.Add(new CertificateDistribution
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Name = "partner-ca", VaultSecretId = certificate.Id,
                AppId = appId, EnvironmentId = otherEnvId, TargetSecretName = "partner-ca",
            });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("partner-cert").And.Contain("partner-ca");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.AnyAsync(s => s.Id == certificate.Id)).Should().BeTrue();
    }


    /// <summary>
    /// An outbound mTLS credential for production — or for every environment of the app — that uses
    /// a certificate bound to this one. Each refuses the unregister.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnregisterEnvironment_WhenAnMtlsCredentialOutsideItUsesItsSecret_IsRefused(bool forEveryEnvironment)
    {
        VaultSecret certificate = await vault.SetAppSecretAsync(tenantId, appId, "client-cert", "-----BEGIN-----", environmentId: envId);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.OutboundMtlsCredentials.Add(new OutboundMtlsCredential
            {
                Id = Guid.NewGuid(), TenantId = tenantId, AppId = appId, EnvironmentId = forEveryEnvironment ? null : otherEnvId,
                Name = "partner-api", Host = "api.partner.example", VaultSecretId = certificate.Id,
            });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("client-cert").And.Contain("outbound mTLS credential partner-api");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.AnyAsync(s => s.Id == certificate.Id)).Should().BeTrue();
    }

    /// <summary>
    /// A use inside the environment is not a use outside it: a distribution for this environment
    /// that mirrors this environment's certificate goes with it, listed, and refuses nothing.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenItsOwnDistributionUsesItsSecret_RemovesBoth()
    {
        VaultSecret certificate = await vault.SetAppSecretAsync(tenantId, appId, "partner-cert", "-----BEGIN-----", environmentId: envId);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.CertificateDistributions.Add(new CertificateDistribution
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Name = "partner-ca", VaultSecretId = certificate.Id,
                AppId = appId, EnvironmentId = envId, TargetSecretName = "partner-ca",
            });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().BeEmpty();
        plan.Settings.Should().Contain("Certificate distributions: partner-ca");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.AnyAsync(s => s.Id == certificate.Id)).Should().BeFalse();
        (await check.CertificateDistributions.AnyAsync()).Should().BeFalse();
    }

    /// <summary>
    /// The tenant's mail server signs people in through an app's OAuth client registration that is
    /// bound to this environment. Removing it would leave the server on values nobody could derive again.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenTheMailServerSignsInWithItsSecret_IsRefused()
    {
        VaultSecret registration = await vault.SetAppSecretAsync(tenantId, appId, "entra-app", "{}", environmentId: envId);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.StalwartComponentConfigs.Add(new StalwartComponentConfig
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Hostname = "mail.entit.example", OidcAppRegistrationSecretId = registration.Id,
            });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().ContainSingle().Which.Should()
            .Contain("entra-app").And.Contain("mail server mail.entit.example");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.AnyAsync(s => s.Id == registration.Id)).Should().BeTrue();
    }

    /// <summary>
    /// Another tenant's secret bound to this environment. Secrets go only when somebody who may
    /// remove them asks; nobody here may decide for another tenant, so the unregister refuses —
    /// with the count, never the name — and the secret stays.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithAnotherTenantsSecretBoundToIt_IsRefusedWithoutNamingIt()
    {
        Guid strangerTenant = Guid.NewGuid();
        Guid strangerApp = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid strangerCustomer = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = strangerTenant, Name = "Stranger", Slug = $"stranger-{strangerTenant:N}" });
            ctx.Customers.Add(new Customer { Id = strangerCustomer, TenantId = strangerTenant, Name = "Secret Customer" });
            ctx.Apps.Add(new App { Id = strangerApp, CustomerId = strangerCustomer, Name = "hidden-app" });
            await ctx.SaveChangesAsync();
        }

        await vault.InitializeVaultAsync(strangerTenant);
        VaultSecret theirs = await vault.SetAppSecretAsync(strangerTenant, strangerApp, "HIDDEN_PASSWORD", "theirs", environmentId: envId);

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Credentials.Should().BeEmpty();
        plan.Blockers.Should().ContainSingle().Which.Should().Contain("1 secret of another tenant");
        string.Join(" ", plan.Blockers.Concat(plan.Settings)).Should().NotContain("HIDDEN_PASSWORD").And.NotContain("hidden-app");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.SingleAsync(s => s.Id == theirs.Id)).EnvironmentId.Should().Be(envId);
    }

    /// <summary>
    /// The same for another tenant's registry credential and git credential bound to this
    /// environment: each refuses, counted and never named, and stays.
    /// </summary>
    [Theory]
    [InlineData(EnvironmentCredentialKind.RegistryCredential)]
    [InlineData(EnvironmentCredentialKind.GitCredential)]
    public async Task UnregisterEnvironment_WithAnotherTenantsCredentialBoundToIt_IsRefused(EnvironmentCredentialKind kind)
    {
        Guid strangerTenant = Guid.NewGuid();
        Guid credentialId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid strangerCustomer = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = strangerTenant, Name = "Stranger", Slug = $"stranger-{strangerTenant:N}" });
            ctx.Customers.Add(new Customer { Id = strangerCustomer, TenantId = strangerTenant, Name = "Secret Customer" });
            await ctx.SaveChangesAsync();

            if (kind == EnvironmentCredentialKind.RegistryCredential)
            {
                await vault.InitializeVaultAsync(strangerTenant);
                Guid strangerVault = await ctx.SecretVaults.Where(v => v.TenantId == strangerTenant).Select(v => v.Id).SingleAsync();
                ctx.DockerRegistryCredentials.Add(new DockerRegistryCredential
                {
                    Id = credentialId, VaultId = strangerVault, Name = "hidden-registry", Server = "harbor.example.invalid",
                    Username = "robot", EncryptedPassword = [1], PasswordNonce = [2], EnvironmentId = envId,
                });
            }
            else
            {
                ctx.CustomerGitCredentials.Add(new CustomerGitCredential
                {
                    Id = credentialId, CustomerId = strangerCustomer, TenantId = strangerTenant, EnvironmentId = envId, Name = "hidden-git",
                });
            }

            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Credentials.Should().BeEmpty();
        plan.Blockers.Should().ContainSingle().Which.Should().Contain("1 secret of another tenant").And.NotContain("hidden");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Blocked);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.DockerRegistryCredentials.AnyAsync(c => c.Id == credentialId)
            || await check.CustomerGitCredentials.AnyAsync(c => c.Id == credentialId)).Should().BeTrue();
    }

    /// <summary>
    /// The environment's own outbound mTLS credential, using the environment's own certificate, is
    /// a setting that goes with it — not a use from outside.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenItsOwnMtlsCredentialUsesItsSecret_RemovesBoth()
    {
        VaultSecret certificate = await vault.SetAppSecretAsync(tenantId, appId, "client-cert", "-----BEGIN-----", environmentId: envId);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.OutboundMtlsCredentials.Add(new OutboundMtlsCredential
            {
                Id = Guid.NewGuid(), TenantId = tenantId, AppId = appId, EnvironmentId = envId,
                Name = "partner-api", Host = "api.partner.example", VaultSecretId = certificate.Id,
            });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().BeEmpty();
        plan.Settings.Should().Contain("Outbound mTLS: journal/partner-api");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.AnyAsync(s => s.Id == certificate.Id)).Should().BeFalse();
        (await check.OutboundMtlsCredentials.AnyAsync()).Should().BeFalse();
    }

    // ── What goes with it ─────────────────────────────────────────────────────

    /// <summary>
    /// Everything an environment carries once its clusters are gone: the apps and customers linked
    /// to it, and each app's settings for it. Each is listed, by what the person knows it as, and
    /// each goes. The same settings in the other environment stay.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithEverySettingKind_ListsEachAndRemovesThem()
    {
        await SeedEverySettingAsync(envId);
        await SeedEverySettingAsync(otherEnvId);

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().BeEmpty();
        plan.Settings.Should().BeEquivalentTo(
            "App links: journal",
            "Customer memberships: Region Skåne",
            "Resource quotas: journal",
            "RBAC policies: journal/journal-sa",
            "Network policies: journal/allow-monitoring",
            "Service ports: journal/journal-api:8080",
            "Connectivity rules: journal",
            "External dependencies: journal → api.partner.example:443",
            "KEDA scalers: journal/queue-depth",
            "Kyverno policies: no-privileged",
            "Service allowances: journal (×3)",
            "Git repository policies: Region Skåne: https://git.example.invalid/*",
            "Certificate distributions: partner-ca",
            "Outbound mTLS: journal/partner-api",
            "Blueprint variable values: replicas");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.Environments.AnyAsync(e => e.Id == envId)).Should().BeFalse();
        (await check.AppEnvironments.CountAsync(l => l.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.CustomerEnvironments.CountAsync(l => l.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppQuotas.CountAsync(q => q.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppRbacPolicies.CountAsync(p => p.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppRbacRules.CountAsync()).Should().Be(1);
        (await check.AppNetworkPolicies.CountAsync(p => p.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppServicePorts.CountAsync(p => p.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.ConnectivityRules.CountAsync(r => r.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.ExternalDependencies.CountAsync(d => d.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.KedaScalers.CountAsync(s => s.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.KyvernoPolicies.CountAsync(p => p.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppAllowedDatabases.CountAsync(a => a.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppAllowedCaches.CountAsync(a => a.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppAllowedStorages.CountAsync(a => a.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.AppAllowedCaches.CountAsync()).Should().Be(1);
        (await check.AppAllowedStorages.CountAsync()).Should().Be(1);
        (await check.CustomerGitRepoPolicies.CountAsync(p => p.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.CertificateDistributions.CountAsync()).Should().Be(1);
        (await check.CertificateDistributions.CountAsync(d => d.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.OutboundMtlsCredentials.CountAsync()).Should().Be(1);
        (await check.OutboundMtlsCredentials.CountAsync(c => c.EnvironmentId == otherEnvId)).Should().Be(1);
        (await check.BlueprintVariableValues.CountAsync()).Should().Be(1);
        (await check.BlueprintVariableValues.CountAsync(v => v.EnvironmentId == otherEnvId)).Should().Be(1);
    }

    /// <summary>
    /// A record of another tenant that names this environment is counted, never named, and goes
    /// with it like ours would.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithAnotherTenantsRecord_CountsItWithoutNamingIt()
    {
        Guid strangerTenant = Guid.NewGuid();
        Guid strangerApp = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid strangerCustomer = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = strangerTenant, Name = "Stranger", Slug = $"stranger-{strangerTenant:N}" });
            ctx.Customers.Add(new Customer { Id = strangerCustomer, TenantId = strangerTenant, Name = "Secret Customer" });
            ctx.Apps.Add(new App { Id = strangerApp, CustomerId = strangerCustomer, Name = "hidden-app" });
            ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = strangerApp, EnvironmentId = envId, MaxPods = 5 });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Settings.Should().BeEmpty();
        plan.OtherTenantsRecords.Should().Be(1);
        string.Join(" ", plan.Settings.Concat(plan.Blockers)).Should().NotContain("hidden-app");

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Unregistered, result.Message);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.AppQuotas.AnyAsync(q => q.AppId == strangerApp)).Should().BeFalse();
    }

    // ── What the person saw ───────────────────────────────────────────────────

    /// <summary>
    /// Called without the plan the person was shown, an unregister that would take settings along
    /// is refused with the plan, and nothing goes.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithoutThePlanItWouldCarryOut_IsRefusedWithThePlan()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = envId, MaxPods = 5 });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, seen: null);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.PlanChanged);
        result.Plan.Settings.Should().Contain("Resource quotas: journal");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.Environments.AnyAsync(e => e.Id == envId)).Should().BeTrue();
    }

    /// <summary>
    /// A setting added after the dialog opened was never shown, so the unregister refuses with the
    /// fresh plan rather than take it along unseen.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenSomethingAppearedAfterThePlan_IsRefusedWithTheFreshPlan()
    {
        EnvironmentUnregisterPlan seen = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AppNetworkPolicies.Add(new AppNetworkPolicy { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = envId, Name = "deny-all" });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, seen);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.PlanChanged);
        result.Message.Should().Contain("changed");
        result.Plan.Settings.Should().Contain("Network policies: journal/deny-all");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.AppNetworkPolicies.AnyAsync(p => p.EnvironmentId == envId)).Should().BeTrue();
    }


    /// <summary>
    /// The person was shown one secret and asked for it to go; a second was bound to the
    /// environment before the click. The say-so covered what they saw, not this, so nothing goes.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenASecretWasBoundAfterThePlan_IsRefusedAndRemovesNeither()
    {
        VaultSecret shown = await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "test-only", environmentId: envId);
        EnvironmentUnregisterPlan seen = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        VaultSecret unseen = await vault.SetAppSecretAsync(tenantId, appId, "API_KEY", "test-only", environmentId: envId);

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, seen, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.PlanChanged);
        result.Plan.Credentials.Select(c => c.Name).Should().BeEquivalentTo("API_KEY", "DB_PASSWORD");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.AnyAsync(s => s.Id == shown.Id)).Should().BeTrue();
        (await check.VaultSecrets.AnyAsync(s => s.Id == unseen.Id)).Should().BeTrue();
    }

    /// <summary>
    /// The secret shown was removed and another bound in its place: the count is the same, but the
    /// say-so was for the one shown, so nothing goes.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenTheShownSecretWasSwappedForAnother_IsRefused()
    {
        VaultSecret shown = await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "test-only", environmentId: envId);
        EnvironmentUnregisterPlan seen = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        await vault.DeleteSecretAsync(tenantId, shown.Id);
        VaultSecret swapped = await vault.SetAppSecretAsync(tenantId, appId, "API_KEY", "test-only", environmentId: envId);

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, seen, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.PlanChanged);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.VaultSecrets.AnyAsync(s => s.Id == swapped.Id)).Should().BeTrue();
    }

    /// <summary>
    /// Two unregisters that both got past the first look: the other one removes the environment
    /// while this one is under way (a trigger stands in for it, firing as this one clears the
    /// settings). This one finds nothing left to remove, answers NotFound, and rolls back — the
    /// trail does not record a second unregister.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenAnotherUnregisterRemovesItMidway_IsNotFoundAndRecordsNothing()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = envId, MaxPods = 5 });
            await ctx.SaveChangesAsync();
            await ctx.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER other_unregister AFTER DELETE ON AppQuotas " +
                "BEGIN DELETE FROM Environments WHERE Name = 'test'; END;");
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;
        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, performedBy: "ops@entit.se");

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.NotFound);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.AuditEvents.AnyAsync(e => e.Action == "UnregisterEnvironment")).Should().BeFalse();
        (await check.AppQuotas.AnyAsync(q => q.EnvironmentId == envId)).Should().BeTrue("the rollback put back what this unregister removed");
    }

    /// <summary>Another tenant's record that arrived after the plan is a change too, though it is only counted.</summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenAnotherTenantsRecordArrivedAfterThePlan_IsRefused()
    {
        EnvironmentUnregisterPlan seen = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;
        Guid strangerApp = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid strangerTenant = Guid.NewGuid();
            Guid strangerCustomer = Guid.NewGuid();
            ctx.Tenants.Add(new Tenant { Id = strangerTenant, Name = "Stranger", Slug = $"stranger-{strangerTenant:N}" });
            ctx.Customers.Add(new Customer { Id = strangerCustomer, TenantId = strangerTenant, Name = "Secret Customer" });
            ctx.Apps.Add(new App { Id = strangerApp, CustomerId = strangerCustomer, Name = "hidden-app" });
            ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = strangerApp, EnvironmentId = envId, MaxPods = 5 });
            await ctx.SaveChangesAsync();
        }

        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, seen);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.PlanChanged);
        result.Plan.OtherTenantsRecords.Should().Be(1);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.AppQuotas.AnyAsync(q => q.AppId == strangerApp)).Should().BeTrue();
    }

    /// <summary>
    /// A double click, or two people: the second unregister finds no environment, and the trail
    /// records one unregister, not two.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_Twice_TheSecondIsNotFoundAndOnlyOneIsRecorded()
    {
        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        (await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, performedBy: "ops@entit.se")).Succeeded.Should().BeTrue();
        EnvironmentUnregisterResult second = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, performedBy: "ops@entit.se");

        second.Outcome.Should().Be(EnvironmentUnregisterOutcome.NotFound);

        await using ApplicationDbContext check = db.CreateContext();
        (await check.AuditEvents.CountAsync(e => e.Action == "UnregisterEnvironment")).Should().Be(1);
    }

    // ── Secrets bound to it ───────────────────────────────────────────────────

    /// <summary>
    /// The widening bug. Secrets and credentials bound to this environment are listed by name and
    /// owner. Without the person's explicit say-so nothing goes; with it they are deleted — never
    /// unbound, because an unbound app secret is shared with every environment of the app. The
    /// app's shared secret and its production secret stay exactly as they were.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WithSecretsBoundToIt_RemovesThemOnlyWhenAskedAndNeverUnbindsThem()
    {
        VaultSecret testSecret = await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "test-only", environmentId: envId);
        VaultSecret prodSecret = await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "prod-only", environmentId: otherEnvId);
        VaultSecret sharedSecret = await vault.SetAppSecretAsync(tenantId, appId, "SMTP_HOST", "mail.example.invalid");
        Guid registryCredentialId = Guid.NewGuid();
        Guid gitCredentialId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Guid vaultId = await ctx.SecretVaults.Where(v => v.TenantId == tenantId).Select(v => v.Id).SingleAsync();
            ctx.DockerRegistryCredentials.Add(new DockerRegistryCredential
            {
                Id = registryCredentialId, VaultId = vaultId, Name = "harbor-test", Server = "harbor.example.invalid",
                Username = "robot", EncryptedPassword = [1], PasswordNonce = [2], AppId = appId, EnvironmentId = envId,
            });
            ctx.CustomerGitCredentials.Add(new CustomerGitCredential
            {
                Id = gitCredentialId, CustomerId = customerId, TenantId = tenantId, EnvironmentId = envId, Name = "gitlab-test",
            });
            await ctx.SaveChangesAsync();
        }

        await vault.SetCustomerGitCredentialSecretAsync(tenantId, gitCredentialId, "PAT", "glpat-test");

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;

        plan.Blockers.Should().BeEmpty();
        plan.Credentials.Select(c => (c.Kind, c.Name, c.Owner)).Should().BeEquivalentTo(new[]
        {
            (EnvironmentCredentialKind.VaultSecret, "DB_PASSWORD", "journal"),
            (EnvironmentCredentialKind.RegistryCredential, "harbor-test", "journal"),
            (EnvironmentCredentialKind.GitCredential, "gitlab-test", "Region Skåne"),
        });

        // Without the say-so: refused, nothing touched.
        EnvironmentUnregisterResult refused = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan);

        refused.Outcome.Should().Be(EnvironmentUnregisterOutcome.CredentialsNotConfirmed);

        await using (ApplicationDbContext check = db.CreateContext())
        {
            (await check.VaultSecrets.SingleAsync(s => s.Id == testSecret.Id)).EnvironmentId.Should().Be(envId);
            (await check.Environments.AnyAsync(e => e.Id == envId)).Should().BeTrue();
        }

        // With it: they are gone, and gone is not "shared".
        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true);

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Unregistered, result.Message);

        await using (ApplicationDbContext check = db.CreateContext())
        {
            (await check.VaultSecrets.AnyAsync(s => s.Id == testSecret.Id)).Should().BeFalse();
            (await check.DockerRegistryCredentials.AnyAsync(c => c.Id == registryCredentialId)).Should().BeFalse();
            (await check.CustomerGitCredentials.AnyAsync(c => c.Id == gitCredentialId)).Should().BeFalse();
            (await check.VaultSecrets.AnyAsync(s => s.CustomerGitCredentialId == gitCredentialId)).Should().BeFalse();
            (await check.VaultSecrets.SingleAsync(s => s.Id == prodSecret.Id)).EnvironmentId.Should().Be(otherEnvId);
            (await check.VaultSecrets.SingleAsync(s => s.Id == sharedSecret.Id)).EnvironmentId.Should().BeNull();
            (await check.VaultSecrets.CountAsync(s => s.AppId == appId && s.EnvironmentId == null)).Should().Be(1);
        }
    }

    // ── The record of it ──────────────────────────────────────────────────────

    [Fact]
    public async Task UnregisterEnvironment_WritesAnAuditEventNamingWhoAndWhatWent()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = envId, MaxPods = 5 });
            await ctx.SaveChangesAsync();
        }

        await vault.SetAppSecretAsync(tenantId, appId, "DB_PASSWORD", "test-only", environmentId: envId);

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;
        await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, removeCredentials: true, performedBy: "ops@entit.se");

        await using ApplicationDbContext check = db.CreateContext();
        AuditEvent audit = await check.AuditEvents.SingleAsync(e => e.Action == "UnregisterEnvironment");
        audit.PerformedBy.Should().Be("ops@entit.se");
        audit.ResourceKind.Should().Be("Environment");
        audit.ResourceName.Should().Be("test");
        audit.Details.Should().Contain(envId.ToString()).And.Contain("Resource quotas: journal").And.Contain("DB_PASSWORD");
    }


    /// <summary>
    /// The audit text is cut to its column. A character outside the basic plane is two UTF-16
    /// units; the cut never splits one, which Postgres would refuse to store.
    /// </summary>
    [Fact]
    public void FitAuditDetails_NeverSplitsACharacterInTwo()
    {
        string text = new string('a', EnvironmentUnregisterWording.AuditDetailsLength - 2) + "🚀" + new string('b', 50);

        string fitted = EnvironmentUnregisterWording.FitAuditDetails(text);

        fitted.Length.Should().BeLessThanOrEqualTo(EnvironmentUnregisterWording.AuditDetailsLength);
        fitted.Should().EndWith("…");
        char.IsHighSurrogate(fitted[^2]).Should().BeFalse();
        new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(fitted).Should().NotBeEmpty();
    }

    [Fact]
    public void FitAuditDetails_LeavesShortTextAlone()
    {
        EnvironmentUnregisterWording.FitAuditDetails("short").Should().Be("short");
    }

    // ── When the database refuses ─────────────────────────────────────────────

    /// <summary>
    /// A reference nobody mapped yet: the database refuses the environment's delete (a trigger
    /// stands in for it). The unregister comes back Failed with the database's own words, and
    /// everything rolls back — the settings removed a moment earlier are back, and nothing was
    /// recorded as done.
    /// </summary>
    [Fact]
    public async Task UnregisterEnvironment_WhenTheDatabaseRefusesTheDelete_ComesBackFailedAndRollsEverythingBack()
    {
        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = envId, MaxPods = 5 });
            await ctx.SaveChangesAsync();
            await ctx.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER refuse_environment_delete BEFORE DELETE ON Environments " +
                "BEGIN SELECT RAISE(ABORT, 'held by a reference nobody mapped'); END;");
        }

        EnvironmentUnregisterPlan plan = (await tenants.GetEnvironmentUnregisterPlanAsync(tenantId, envId))!;
        EnvironmentUnregisterResult result = await tenants.UnregisterEnvironmentAsync(tenantId, envId, plan, performedBy: "ops@entit.se");

        result.Outcome.Should().Be(EnvironmentUnregisterOutcome.Failed);
        result.Message.Should().Contain("held by a reference nobody mapped");

        await using ApplicationDbContext check = db.CreateContext();
        (await check.Environments.AnyAsync(e => e.Id == envId)).Should().BeTrue();
        (await check.AppQuotas.AnyAsync(q => q.EnvironmentId == envId)).Should().BeTrue();
        (await check.AuditEvents.AnyAsync(e => e.Action == "UnregisterEnvironment")).Should().BeFalse();
    }

    /// <summary>
    /// The unregister runs serializable, so a concurrent change makes the database abort it. That
    /// is timing, not a broken reference, and the person is told to try again.
    /// </summary>
    [Fact]
    public void FromDatabaseRefusal_WithASerializationFailure_SaysTryAgain()
    {
        EnvironmentUnregisterResult conflict = EnvironmentUnregisterResult.FromDatabaseRefusal(
            EnvironmentUnregisterPlan.Empty, new DbUpdateException("wrapped", new FakeDbException("could not serialize access", "40001")));
        EnvironmentUnregisterResult broken = EnvironmentUnregisterResult.FromDatabaseRefusal(
            EnvironmentUnregisterPlan.Empty, new FakeDbException("violates foreign key constraint", "23503"));

        conflict.Outcome.Should().Be(EnvironmentUnregisterOutcome.Failed);
        conflict.Message.Should().Contain("try again");
        broken.Message.Should().Contain("violates foreign key constraint").And.NotContain("try again");
    }

    [Theory]
    [InlineData("40001", true)]
    [InlineData("40P01", true)]
    [InlineData("23503", false)]
    public void IsConcurrencyConflict_WithASqlState_RecognisesSerializationFailuresAndDeadlocks(string sqlState, bool conflict)
    {
        DatabaseRefusal.IsConcurrencyConflict(new DbUpdateException("wrapped", new FakeDbException("Postgres said no", sqlState)))
            .Should().Be(conflict);
    }

    [Theory]
    [InlineData(1205, true)]
    [InlineData(3960, true)]
    [InlineData(547, false)]
    public void IsConcurrencyConflict_WithASqlServerError_RecognisesDeadlocksAndSnapshotConflicts(int number, bool conflict)
    {
        DatabaseRefusal.IsConcurrencyConflict(new SqlException("SQL Server said no", number)).Should().Be(conflict);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(19, false)]
    public void IsConcurrencyConflict_WithASqliteError_RecognisesBusyAndLocked(int code, bool conflict)
    {
        DatabaseRefusal.IsConcurrencyConflict(new Microsoft.Data.Sqlite.SqliteException("SQLite said no", code)).Should().Be(conflict);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>A just-in-time grant for the app in the environment being unregistered.</summary>
    private JitGrant Grant(string requestedBy, bool approved, bool endedLongAgo)
    {
        DateTime requested = endedLongAgo ? DateTime.UtcNow.AddDays(-30) : DateTime.UtcNow.AddMinutes(-5);

        return new JitGrant
        {
            Id = Guid.NewGuid(), TenantId = tenantId, CustomerId = customerId, AppId = appId, EnvironmentId = envId,
            KubernetesClusterId = otherEnvClusterId, Namespace = "journal", UserId = userId,
            Reason = "Incident", RequestedBy = requestedBy, RequestedAt = requested,
            ApprovedAt = approved ? requested : null,
            ExpiresAt = approved ? requested.AddHours(1) : null,
            TornDownAt = endedLongAgo ? requested.AddHours(1) : null,
        };
    }

    /// <summary>One of every setting an app or customer can have for an environment.</summary>
    private async Task SeedEverySettingAsync(Guid environmentId)
    {
        await using ApplicationDbContext ctx = db.CreateContext();

        ctx.AppEnvironments.Add(new AppEnvironment { AppId = appId, EnvironmentId = environmentId });
        ctx.CustomerEnvironments.Add(new CustomerEnvironment { CustomerId = customerId, EnvironmentId = environmentId });
        ctx.AppQuotas.Add(new AppQuota { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId, MaxPods = 10 });

        AppRbacPolicy rbac = new() { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId, ServiceAccountName = "journal-sa" };
        rbac.Rules.Add(new AppRbacRule { Id = Guid.NewGuid(), Resources = "configmaps", Verbs = "get" });
        ctx.AppRbacPolicies.Add(rbac);

        ctx.AppNetworkPolicies.Add(new AppNetworkPolicy { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId, Name = "allow-monitoring" });
        ctx.AppServicePorts.Add(new AppServicePort { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId, ServiceName = "journal-api", Port = 8080 });
        ctx.ConnectivityRules.Add(new ConnectivityRule
        {
            Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId,
            PeerType = ConnectivityPeerType.Namespace, PeerNamespace = "monitoring",
        });
        ctx.ExternalDependencies.Add(new ExternalDependency { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId, Host = "api.partner.example", Port = 443 });
        ctx.KedaScalers.Add(new KedaScaler { Id = Guid.NewGuid(), TenantId = tenantId, AppId = appId, EnvironmentId = environmentId, Name = "queue-depth" });
        ctx.KyvernoPolicies.Add(new KyvernoPolicy
        {
            Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = environmentId,
            PolicyType = KyvernoPolicyType.DisallowPrivilegedContainers, Name = "no-privileged",
        });
        ctx.AppAllowedDatabases.Add(new AppAllowedDatabase { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId });

        // A cache and a bucket the app may use here. Both live with production — storage in the
        // environment being unregistered would refuse it — and only the allowances go.
        Guid cacheId = await ctx.RedisClusters.Where(r => r.Name == "sessions").Select(r => r.Id).FirstOrDefaultAsync();
        Guid bucketId = await ctx.StorageLinks.Where(l => l.Name == "uploads").Select(l => l.Id).FirstOrDefaultAsync();

        if (cacheId == Guid.Empty)
        {
            cacheId = Guid.NewGuid();
            bucketId = Guid.NewGuid();
            ctx.RedisClusters.Add(new RedisCluster
            {
                Id = cacheId, TenantId = tenantId, KubernetesClusterId = otherEnvClusterId, Name = "sessions",
                Namespace = "redis", RedisVersion = "7.2", StorageSize = "1Gi",
            });
            ctx.StorageLinks.Add(new StorageLink { Id = bucketId, TenantId = tenantId, EnvironmentId = otherEnvId, Name = "uploads" });
        }

        ctx.AppAllowedCaches.Add(new AppAllowedCache { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId, RedisClusterId = cacheId });
        ctx.AppAllowedStorages.Add(new AppAllowedStorage { Id = Guid.NewGuid(), AppId = appId, EnvironmentId = environmentId, StorageLinkId = bucketId });
        ctx.CustomerGitRepoPolicies.Add(new CustomerGitRepoPolicy
        {
            Id = Guid.NewGuid(), CustomerId = customerId, EnvironmentId = environmentId, UrlPattern = "https://git.example.invalid/*",
        });

        // Settings that name the environment without a foreign key: a certificate distribution and
        // an outbound mTLS credential restricted to it, and a blueprint variable's value for it. An
        // app's mTLS credentials are named uniquely across its environments.
        ctx.CertificateDistributions.Add(new CertificateDistribution
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = "partner-ca", VaultSecretId = Guid.NewGuid(),
            AppId = appId, EnvironmentId = environmentId, TargetSecretName = "partner-ca",
        });
        ctx.OutboundMtlsCredentials.Add(new OutboundMtlsCredential
        {
            Id = Guid.NewGuid(), TenantId = tenantId, AppId = appId, EnvironmentId = environmentId,
            Name = environmentId == envId ? "partner-api" : "partner-api-production", Host = "api.partner.example", VaultSecretId = Guid.NewGuid(),
        });

        Guid variableId = await ctx.BlueprintVariables.Where(v => v.Name == "replicas").Select(v => v.Id).FirstOrDefaultAsync();

        if (variableId == Guid.Empty)
        {
            ClusterBlueprint blueprint = new() { Id = Guid.NewGuid(), TenantId = tenantId, Name = "standard" };
            ctx.ClusterBlueprints.Add(blueprint);
            variableId = Guid.NewGuid();
            ctx.BlueprintVariables.Add(new BlueprintVariable { Id = variableId, BlueprintId = blueprint.Id, Name = "replicas" });
        }

        ctx.BlueprintVariableValues.Add(new BlueprintVariableValue { Id = Guid.NewGuid(), VariableId = variableId, EnvironmentId = environmentId, Value = "3" });

        await ctx.SaveChangesAsync();
    }

    /// <summary>A database error with a SQLSTATE, the way Npgsql reports one.</summary>
    private sealed class FakeDbException(string message, string sqlState) : System.Data.Common.DbException(message)
    {
        public override string SqlState => sqlState;
    }

    /// <summary>Stands in for SQL Server's exception: recognised by its type's name and its error number.</summary>
    private sealed class SqlException(string message, int number) : System.Data.Common.DbException(message)
    {
        public int Number => number;
    }
}
