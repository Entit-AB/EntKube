using System.Net;
using System.Text.Json;
using EntKube.Web.Data;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// An environment's Kyverno admission policies and an app's autoscalers through the API, so an agent
/// can tighten what an environment admits and scale an app the way an operator does on the
/// Governance and Autoscaling tabs.
///
/// <para>The story: one tenant has a "staging" environment with an app, "shop", deployed to a
/// cluster. Staging enforces "no privileged containers", audits "approved registries only" with one
/// registry, and has one custom policy. Shop has a CPU autoscaler on its web Deployment. A second
/// tenant has an environment, an app, a policy and an autoscaler of its own, which every route here
/// must treat as though they do not exist.</para>
///
/// <para>⚠️ The cluster has no kubeconfig, on purpose. Applying gets as far as the cluster and is told
/// there is no way in — which proves the route reached the real apply, and that nothing here touches
/// a cluster.</para>
///
/// <para>The page's levels. Kyverno: reading is <c>kyverno:read</c> (Governance: View); switching
/// built-in policies, applying and detecting is <c>kyverno:write</c> (Edit); custom YAML policies are
/// <c>kyverno:manage</c> (Manage). Autoscaling has scopes of its own rather than riding on
/// <c>apps:write</c>: <c>autoscaling:read</c> (Deployments: View) and <c>autoscaling:write</c>
/// (Deployments: Edit).</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class PolicyAndAutoscalingApiTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly Guid stagingId = Guid.NewGuid();
    private readonly Guid productionId = Guid.NewGuid();
    private readonly Guid productionPolicyId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid shopId = Guid.NewGuid();
    private readonly Guid clusterId = Guid.NewGuid();
    private readonly Guid privilegedPolicyId = Guid.NewGuid();
    private readonly Guid registriesPolicyId = Guid.NewGuid();
    private readonly Guid customPolicyId = Guid.NewGuid();
    private readonly Guid webScalerId = Guid.NewGuid();
    private readonly Guid adminId = Guid.NewGuid();
    private readonly Guid adminScalerId = Guid.NewGuid();

    private readonly Guid strangerTenantId = Guid.NewGuid();
    private readonly Guid strangerEnvironmentId = Guid.NewGuid();
    private readonly Guid strangerCustomerId = Guid.NewGuid();
    private readonly Guid strangerAppId = Guid.NewGuid();
    private readonly Guid strangerPolicyId = Guid.NewGuid();
    private readonly Guid strangerScalerId = Guid.NewGuid();

    private const string CustomYaml = """
        apiVersion: policies.kyverno.io/v1
        kind: NamespacedValidatingPolicy
        metadata:
          name: require-team
        spec:
          validations:
            - expression: "has(object.metadata.labels.team)"
        """;

    private const string Triggers = """
        - type: cpu
          metricType: Utilization
          metadata:
            value: "70"
        """;

    public PolicyAndAutoscalingApiTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;
        Seed();
    }

    private ApplicationDbContext Db() =>
        fixture.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private string Namespace => $"shop-{suffix}";

    /// <summary>
    /// ⚠️ Staged, principals first: foreign keys are enforced in this host, and EF may order a
    /// dependent ahead of its principal within one batch.
    /// </summary>
    private void Seed()
    {
        using ApplicationDbContext db = Db();

        db.Tenants.Add(new Tenant { Id = strangerTenantId, Name = $"stranger-{suffix}", Slug = $"stranger-{suffix}" });
        db.SaveChanges();

        db.Environments.AddRange(
            new Environment { Id = stagingId, TenantId = fixture.TokenTenantId, Name = $"staging-{suffix}" },
            new Environment { Id = productionId, TenantId = fixture.TokenTenantId, Name = $"production-{suffix}" },
            new Environment { Id = strangerEnvironmentId, TenantId = strangerTenantId, Name = $"theirs-{suffix}" });
        db.Customers.AddRange(
            new Customer { Id = customerId, TenantId = fixture.TokenTenantId, Name = $"pol-cust-{suffix}" },
            new Customer { Id = strangerCustomerId, TenantId = strangerTenantId, Name = $"pol-scust-{suffix}" });
        db.SaveChanges();

        db.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterId, TenantId = fixture.TokenTenantId, EnvironmentId = stagingId,
            Name = $"pol-cluster-{suffix}", ApiServerUrl = "https://127.0.0.9:6443",
        });
        db.Apps.AddRange(
            new App { Id = shopId, CustomerId = customerId, Name = $"shop-{suffix}" },
            new App { Id = adminId, CustomerId = customerId, Name = $"admin-{suffix}" },
            new App { Id = strangerAppId, CustomerId = strangerCustomerId, Name = $"their-shop-{suffix}" });
        db.SaveChanges();

        db.AppDeployments.Add(new AppDeployment
        {
            Id = Guid.NewGuid(), AppId = shopId, Name = $"shop-web-{suffix}", EnvironmentId = stagingId,
            ClusterId = clusterId, Namespace = Namespace, Type = DeploymentType.Yaml,
        });
        db.KyvernoPolicies.AddRange(
            new KyvernoPolicy
            {
                Id = privilegedPolicyId, TenantId = fixture.TokenTenantId, EnvironmentId = stagingId,
                PolicyType = KyvernoPolicyType.DisallowPrivilegedContainers,
                ValidationFailureAction = KyvernoValidationFailureAction.Enforce,
            },
            new KyvernoPolicy
            {
                Id = registriesPolicyId, TenantId = fixture.TokenTenantId, EnvironmentId = stagingId,
                PolicyType = KyvernoPolicyType.RestrictImageRegistries,
                ValidationFailureAction = KyvernoValidationFailureAction.Audit,
                Configuration = JsonSerializer.Serialize(new[] { "registry.example.test" }),
            },
            new KyvernoPolicy
            {
                Id = customPolicyId, TenantId = fixture.TokenTenantId, EnvironmentId = stagingId,
                PolicyType = KyvernoPolicyType.Custom, Name = "require-team", CustomYaml = CustomYaml,
            },
            new KyvernoPolicy
            {
                Id = productionPolicyId, TenantId = fixture.TokenTenantId, EnvironmentId = productionId,
                PolicyType = KyvernoPolicyType.Custom, Name = "production-only", CustomYaml = CustomYaml,
            },
            new KyvernoPolicy
            {
                Id = strangerPolicyId, TenantId = strangerTenantId, EnvironmentId = strangerEnvironmentId,
                PolicyType = KyvernoPolicyType.Custom, Name = "theirs", CustomYaml = CustomYaml,
            });
        db.KedaScalers.AddRange(
            new KedaScaler
            {
                Id = webScalerId, TenantId = fixture.TokenTenantId, AppId = shopId, EnvironmentId = stagingId,
                Name = "web", Kind = KedaScalerKind.Hpa, ScaleTargetKind = "Deployment", ScaleTargetName = "web",
                MinReplicaCount = 2, MaxReplicaCount = 6, TargetCpuUtilization = 70,
            },
            new KedaScaler
            {
                Id = adminScalerId, TenantId = fixture.TokenTenantId, AppId = adminId, EnvironmentId = stagingId,
                Name = "admin", Kind = KedaScalerKind.Hpa, ScaleTargetName = "admin", TargetCpuUtilization = 80,
            },
            new KedaScaler
            {
                Id = strangerScalerId, TenantId = strangerTenantId, AppId = strangerAppId, EnvironmentId = strangerEnvironmentId,
                Name = "theirs", Kind = KedaScalerKind.Hpa, ScaleTargetName = "web", TargetCpuUtilization = 50,
            });
        db.SaveChanges();
    }

    public void Dispose()
    {
        using ApplicationDbContext db = Db();
        Guid[] environments = [stagingId, productionId, strangerEnvironmentId];
        Guid[] apps = [shopId, adminId, strangerAppId];

        db.KedaScalers.RemoveRange(db.KedaScalers.Where(s => apps.Contains(s.AppId)));
        db.KyvernoPolicies.RemoveRange(db.KyvernoPolicies.Where(p => environments.Contains(p.EnvironmentId)));
        db.AppDeployments.RemoveRange(db.AppDeployments.Where(d => apps.Contains(d.AppId)));
        db.SaveChanges();
        db.Apps.RemoveRange(db.Apps.Where(a => apps.Contains(a.Id)));
        db.KubernetesClusters.RemoveRange(db.KubernetesClusters.Where(c => c.Id == clusterId));
        db.SaveChanges();
        db.Customers.RemoveRange(db.Customers.Where(c => c.Id == customerId || c.Id == strangerCustomerId));
        db.Environments.RemoveRange(db.Environments.Where(e => environments.Contains(e.Id)));
        db.SaveChanges();
        db.Tenants.RemoveRange(db.Tenants.Where(t => t.Id == strangerTenantId));
        db.SaveChanges();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(
        string method, string url, string scope, string? json = null)
    {
        (HttpStatusCode status, _, string body) = await fixture.SendForResponseAsync(method, url, scope, json);
        JsonElement parsed = body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
        return (status, parsed);
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private string Policies => $"/api/v1/environments/{stagingId}/kyverno-policies";

    private string Autoscalers => $"/api/v1/apps/{shopId}/environments/{stagingId}/autoscalers";

    private static JsonElement ByType(JsonElement body, string type) =>
        body.GetProperty("policies").EnumerateArray().Single(p => p.GetProperty("type").GetString() == type);

    // ── Kyverno: reading ──

    [Fact]
    public async Task ListKyvernoPolicies_ShowsEachPolicyWithItsModeAndConfiguration()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", Policies, ApiScopes.KyvernoRead);

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("kyvernoInstalled").GetBoolean().Should().BeFalse("nothing installed Kyverno on the cluster");

        ByType(body, "DisallowPrivilegedContainers").GetProperty("mode").GetString().Should().Be("Enforce");

        JsonElement registries = ByType(body, "RestrictImageRegistries");
        registries.GetProperty("mode").GetString().Should().Be("Audit");
        registries.GetProperty("values").EnumerateArray().Select(v => v.GetString()).Should().Equal("registry.example.test");

        JsonElement custom = ByType(body, "Custom");
        custom.GetProperty("id").GetGuid().Should().Be(customPolicyId);
        custom.GetProperty("name").GetString().Should().Be("require-team");
        custom.GetProperty("yaml").GetString().Should().Contain("NamespacedValidatingPolicy");
    }

    [Fact]
    public async Task ListKyvernoPolicies_OfAStrangersEnvironment_IsNotFound()
    {
        (HttpStatusCode status, _) = await CallAsync(
            "GET", $"/api/v1/environments/{strangerEnvironmentId}/kyverno-policies", ApiScopes.KyvernoRead);

        status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetKyvernoPolicyResults_SaysWhatItCouldNotRead()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", $"{Policies}/results", ApiScopes.KyvernoRead);
        (HttpStatusCode stranger, _) = await CallAsync(
            "GET", $"/api/v1/environments/{strangerEnvironmentId}/kyverno-policies/results", ApiScopes.KyvernoRead);

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("complete").GetBoolean().Should().BeFalse("the cluster could not be read, and an empty report must not pass for a clean one");
        body.GetProperty("gaps").GetArrayLength().Should().BeGreaterThan(0);
        stranger.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Kyverno: switching built-in policies ──

    [Fact]
    public async Task SetKyvernoPolicy_SwitchesABuiltInOnAndAnswersWhatItWas()
    {
        (HttpStatusCode created, JsonElement fresh) = await CallAsync(
            "PUT", $"{Policies}/DisallowHostPath", ApiScopes.KyvernoWrite, Json(new { mode = "Enforce" }));
        (HttpStatusCode changed, JsonElement relaxed) = await CallAsync(
            "PUT", $"{Policies}/DisallowPrivilegedContainers", ApiScopes.KyvernoWrite, Json(new { mode = "Audit" }));

        created.Should().Be(HttpStatusCode.OK);
        fresh.GetProperty("previous").ValueKind.Should().Be(JsonValueKind.Null, "it was off");
        fresh.GetProperty("current").GetProperty("mode").GetString().Should().Be("Enforce");

        changed.Should().Be(HttpStatusCode.OK);
        relaxed.GetProperty("previous").GetProperty("mode").GetString().Should().Be("Enforce",
            "a caller that relaxed the wrong policy can put it back with the same call");
        relaxed.GetProperty("current").GetProperty("mode").GetString().Should().Be("Audit");
    }

    [Fact]
    public async Task SetKyvernoPolicy_TakesTheListAPolicyTypeNeeds()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync(
            "PUT", $"{Policies}/RestrictImageRegistries", ApiScopes.KyvernoWrite,
            Json(new { mode = "Enforce", values = new[] { "registry.example.test", "ghcr.io/acme" } }));

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("current").GetProperty("values").EnumerateArray().Select(v => v.GetString())
            .Should().Equal("registry.example.test", "ghcr.io/acme");

        using ApplicationDbContext db = Db();
        db.KyvernoPolicies.AsNoTracking().Single(p => p.Id == registriesPolicyId).Configuration
            .Should().Contain("ghcr.io/acme", "the policy was changed in place, not duplicated");
    }

    [Fact]
    public async Task SetKyvernoPolicy_RefusesWhatThePolicyCannotUse()
    {
        (HttpStatusCode noRegistries, _) = await CallAsync("PUT", $"{Policies}/RestrictImageRegistries", ApiScopes.KyvernoWrite,
            Json(new { mode = "Enforce", values = Array.Empty<string>() }));
        (HttpStatusCode valuesItIgnores, _) = await CallAsync("PUT", $"{Policies}/DisallowHostPath", ApiScopes.KyvernoWrite,
            Json(new { mode = "Enforce", values = new[] { "x" } }));
        (HttpStatusCode unusableSignatures, JsonElement why) = await CallAsync("PUT", $"{Policies}/VerifyImageSignatures", ApiScopes.KyvernoWrite,
            Json(new { mode = "Enforce", signatures = new { imagePatterns = new[] { "registry.example.test/*" } } }));
        (HttpStatusCode unknownType, _) = await CallAsync("PUT", $"{Policies}/AllowEverything", ApiScopes.KyvernoWrite,
            Json(new { mode = "Enforce" }));
        (HttpStatusCode custom, _) = await CallAsync("PUT", $"{Policies}/Custom", ApiScopes.KyvernoWrite,
            Json(new { mode = "Enforce" }));
        (HttpStatusCode unknownMode, _) = await CallAsync("PUT", $"{Policies}/DisallowHostPath", ApiScopes.KyvernoWrite,
            Json(new { mode = "Sometimes" }));
        (HttpStatusCode noMode, _) = await CallAsync("PUT", $"{Policies}/DisallowHostPath", ApiScopes.KyvernoWrite,
            Json(new { values = Array.Empty<string>() }));

        noRegistries.Should().Be(HttpStatusCode.BadRequest);
        valuesItIgnores.Should().Be(HttpStatusCode.BadRequest);
        unusableSignatures.Should().Be(HttpStatusCode.BadRequest);
        why.GetProperty("detail").GetString().Should().Contain("key");
        unknownType.Should().Be(HttpStatusCode.BadRequest);
        custom.Should().Be(HttpStatusCode.BadRequest, "a custom policy is added as YAML, under kyverno:manage");
        unknownMode.Should().Be(HttpStatusCode.BadRequest);
        noMode.Should().Be(HttpStatusCode.BadRequest, "switching a policy on says how strictly; it is not guessed");
    }

    [Fact]
    public async Task SetKyvernoPolicy_TakesASignatureKey()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("PUT", $"{Policies}/VerifyImageSignatures", ApiScopes.KyvernoWrite,
            Json(new
            {
                mode = "Enforce",
                signatures = new { imagePatterns = new[] { "registry.example.test/*" }, publicKey = "-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----" },
            }));

        status.Should().Be(HttpStatusCode.OK);
        JsonElement signatures = body.GetProperty("current").GetProperty("signatures");
        signatures.GetProperty("imagePatterns")[0].GetString().Should().Be("registry.example.test/*");
        signatures.GetProperty("required").GetBoolean().Should().BeTrue("an unsigned image is refused unless the caller says otherwise");
    }

    [Fact]
    public async Task KyvernoPolicies_OfAStrangersEnvironment_CannotBeChanged()
    {
        (HttpStatusCode set, _) = await CallAsync("PUT", $"/api/v1/environments/{strangerEnvironmentId}/kyverno-policies/DisallowHostPath",
            ApiScopes.KyvernoWrite, Json(new { mode = "Enforce" }));
        (HttpStatusCode disabled, _) = await CallAsync("DELETE", $"/api/v1/environments/{strangerEnvironmentId}/kyverno-policies/DisallowHostPath",
            ApiScopes.KyvernoWrite);
        (HttpStatusCode custom, _) = await CallAsync("POST", $"/api/v1/environments/{strangerEnvironmentId}/kyverno-policies/custom",
            ApiScopes.KyvernoManage, Json(new { name = "mine", yaml = CustomYaml }));
        (HttpStatusCode removedThroughOurs, _) = await CallAsync("DELETE", $"{Policies}/custom/{strangerPolicyId}", ApiScopes.KyvernoManage);

        set.Should().Be(HttpStatusCode.NotFound);
        disabled.Should().Be(HttpStatusCode.NotFound);
        custom.Should().Be(HttpStatusCode.NotFound);
        removedThroughOurs.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.KyvernoPolicies.Count(p => p.EnvironmentId == strangerEnvironmentId).Should().Be(1, "theirs is untouched and nothing was added");
    }

    [Fact]
    public async Task DisableKyvernoPolicy_SwitchesABuiltInOff_AndSaysSoWhenItWasNotOn()
    {
        (HttpStatusCode disabled, JsonElement body) = await CallAsync(
            "DELETE", $"{Policies}/DisallowPrivilegedContainers", ApiScopes.KyvernoWrite);
        (HttpStatusCode notOn, _) = await CallAsync("DELETE", $"{Policies}/DisallowHostPID", ApiScopes.KyvernoWrite);
        (HttpStatusCode custom, _) = await CallAsync("DELETE", $"{Policies}/Custom", ApiScopes.KyvernoWrite);

        disabled.Should().Be(HttpStatusCode.OK);
        body.GetProperty("previous").GetProperty("mode").GetString().Should().Be("Enforce");
        notOn.Should().Be(HttpStatusCode.NotFound);
        custom.Should().Be(HttpStatusCode.BadRequest, "custom policies are removed by id, under kyverno:manage");

        using ApplicationDbContext db = Db();
        db.KyvernoPolicies.Any(p => p.Id == privilegedPolicyId).Should().BeFalse();
        db.KyvernoPolicies.Any(p => p.Id == customPolicyId).Should().BeTrue();
    }

    // ── Kyverno: custom policies ──

    [Fact]
    public async Task AddCustomKyvernoPolicy_StoresAValidatingPolicy_AndRefusesATakenName()
    {
        string yaml = CustomYaml.Replace("require-team", "require-owner");

        (HttpStatusCode added, JsonElement body) = await CallAsync("POST", $"{Policies}/custom", ApiScopes.KyvernoManage,
            Json(new { name = "Require-Owner", yaml }));
        (HttpStatusCode taken, _) = await CallAsync("POST", $"{Policies}/custom", ApiScopes.KyvernoManage,
            Json(new { name = "require-team", yaml }));
        (HttpStatusCode badName, _) = await CallAsync("POST", $"{Policies}/custom", ApiScopes.KyvernoManage,
            Json(new { name = "not a name!", yaml }));

        added.Should().Be(HttpStatusCode.OK);
        body.GetProperty("name").GetString().Should().Be("require-owner");
        body.GetProperty("mode").GetString().Should().Be("Audit", "a policy starts by reporting, as on the page");
        taken.Should().Be(HttpStatusCode.Conflict);
        badName.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// A custom policy is applied, as written, into every app namespace of the environment. Something
    /// that is not a validating policy is refused before it is stored — through the page as well, since
    /// the refusal is the service's.
    /// </summary>
    [Fact]
    public async Task AddCustomKyvernoPolicy_RefusesYamlThatIsNotAValidatingPolicy()
    {
        string binding = "apiVersion: rbac.authorization.k8s.io/v1\nkind: ClusterRoleBinding\nmetadata:\n  name: admin-for-all\n"
            + "roleRef:\n  apiGroup: rbac.authorization.k8s.io\n  kind: ClusterRole\n  name: cluster-admin\n";

        (HttpStatusCode status, JsonElement why) = await CallAsync("POST", $"{Policies}/custom", ApiScopes.KyvernoManage,
            Json(new { name = "innocent", yaml = binding }));

        status.Should().Be(HttpStatusCode.BadRequest);
        why.GetProperty("detail").GetString().Should().Contain("ClusterRoleBinding");

        using ApplicationDbContext db = Db();
        db.KyvernoPolicies.Any(p => p.EnvironmentId == stagingId && p.Name == "innocent").Should().BeFalse();
    }

    [Fact]
    public async Task RemoveCustomKyvernoPolicy_RemovesOnlyACustomPolicyOfThisEnvironment()
    {
        (HttpStatusCode builtIn, _) = await CallAsync("DELETE", $"{Policies}/custom/{privilegedPolicyId}", ApiScopes.KyvernoManage);
        (HttpStatusCode removed, _) = await CallAsync("DELETE", $"{Policies}/custom/{customPolicyId}", ApiScopes.KyvernoManage);
        (HttpStatusCode otherEnvironment, _) = await CallAsync(
            "DELETE", $"{Policies}/custom/{productionPolicyId}", ApiScopes.KyvernoManage);

        otherEnvironment.Should().Be(HttpStatusCode.NotFound, "production's policy is not staging's to remove");
        builtIn.Should().Be(HttpStatusCode.NotFound, "a built-in policy is switched off with DisableKyvernoPolicy");
        removed.Should().Be(HttpStatusCode.NoContent);

        using ApplicationDbContext db = Db();
        db.KyvernoPolicies.Any(p => p.Id == privilegedPolicyId).Should().BeTrue();
        db.KyvernoPolicies.Any(p => p.Id == customPolicyId).Should().BeFalse();
        db.KyvernoPolicies.Any(p => p.Id == productionPolicyId).Should().BeTrue();
    }

    // ── Kyverno: applying and detecting ──

    [Fact]
    public async Task ApplyKyvernoPolicies_ReachesEachAppNamespaceOfTheEnvironment()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"{Policies}/apply", ApiScopes.KyvernoWrite);
        (HttpStatusCode stranger, _) = await CallAsync(
            "POST", $"/api/v1/environments/{strangerEnvironmentId}/kyverno-policies/apply", ApiScopes.KyvernoWrite);

        status.Should().Be(HttpStatusCode.OK);
        JsonElement shop = body.GetProperty("targets").EnumerateArray()
            .Single(t => t.GetProperty("target").GetString() == $"pol-cluster-{suffix}/{Namespace}");
        shop.GetProperty("success").GetBoolean().Should().BeFalse();
        shop.GetProperty("output").GetString().Should().Contain("kubeconfig");
        body.GetProperty("allSucceeded").GetBoolean().Should().BeFalse();
        stranger.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DetectKyvernoPolicies_ReportsWhatItCouldNotRead()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"{Policies}/detect", ApiScopes.KyvernoWrite);

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("detected").GetInt32().Should().Be(0);
        body.GetProperty("errors").GetArrayLength().Should().BeGreaterThan(0, "the cluster could not be read");
    }

    // ── Autoscaling ──

    [Fact]
    public async Task ListAutoscalers_ShowsTheAppsAutoscalersInThisEnvironment()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", Autoscalers, ApiScopes.AutoscalingRead);
        (HttpStatusCode stranger, _) = await CallAsync(
            "GET", $"/api/v1/apps/{strangerAppId}/environments/{strangerEnvironmentId}/autoscalers", ApiScopes.AutoscalingRead);
        (HttpStatusCode mixed, _) = await CallAsync(
            "GET", $"/api/v1/apps/{shopId}/environments/{strangerEnvironmentId}/autoscalers", ApiScopes.AutoscalingRead);
        (HttpStatusCode theirAppHere, _) = await CallAsync(
            "GET", $"/api/v1/apps/{strangerAppId}/environments/{stagingId}/autoscalers", ApiScopes.AutoscalingRead);

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("kedaInstalled").GetBoolean().Should().BeFalse();
        JsonElement web = body.GetProperty("autoscalers").EnumerateArray().Single();
        web.GetProperty("id").GetGuid().Should().Be(webScalerId);
        web.GetProperty("kind").GetString().Should().Be("Hpa");
        web.GetProperty("targetName").GetString().Should().Be("web");
        web.GetProperty("targetCpuUtilization").GetInt32().Should().Be(70);
        stranger.Should().Be(HttpStatusCode.NotFound);
        mixed.Should().Be(HttpStatusCode.NotFound, "our app in their environment is no pair of ours");
        theirAppHere.Should().Be(HttpStatusCode.NotFound, "nor is their app in our environment");
    }

    [Fact]
    public async Task CreateAutoscaler_StoresAScaledObject_AndRefusesASecondOnTheSameWorkload()
    {
        (HttpStatusCode created, JsonElement body) = await CallAsync("POST", Autoscalers, ApiScopes.AutoscalingWrite,
            Json(new { kind = "ScaledObject", name = "worker", targetName = "worker", minReplicas = 0, maxReplicas = 10, triggers = Triggers }));
        (HttpStatusCode clash, JsonElement why) = await CallAsync("POST", Autoscalers, ApiScopes.AutoscalingWrite,
            Json(new { kind = "Hpa", name = "web-two", targetName = "web", targetCpuUtilization = 50 }));
        (HttpStatusCode sameName, _) = await CallAsync("POST", Autoscalers, ApiScopes.AutoscalingWrite,
            Json(new { kind = "Hpa", name = "web", targetName = "api", targetCpuUtilization = 50 }));

        created.Should().Be(HttpStatusCode.OK);
        body.GetProperty("kind").GetString().Should().Be("ScaledObject");
        body.GetProperty("minReplicas").GetInt32().Should().Be(0);
        clash.Should().Be(HttpStatusCode.Conflict, "two autoscalers on one workload overwrite each other's replica count");
        why.GetProperty("detail").GetString().Should().Contain("web");
        sameName.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task CreateAutoscaler_RefusesAnAutoscalerThatCouldNeverWork()
    {
        (HttpStatusCode noMetric, _) = await CallAsync("POST", Autoscalers, ApiScopes.AutoscalingWrite,
            Json(new { kind = "Hpa", name = "idle", targetName = "api" }));
        (HttpStatusCode zero, _) = await CallAsync("POST", Autoscalers, ApiScopes.AutoscalingWrite,
            Json(new { kind = "Hpa", name = "zero", targetName = "api", minReplicas = 0, targetCpuUtilization = 50 }));
        (HttpStatusCode noTriggers, _) = await CallAsync("POST", Autoscalers, ApiScopes.AutoscalingWrite,
            Json(new { kind = "ScaledObject", name = "nothing", targetName = "api" }));
        (HttpStatusCode unknownKind, _) = await CallAsync("POST", Autoscalers, ApiScopes.AutoscalingWrite,
            Json(new { kind = "Vpa", name = "v", targetName = "api" }));

        noMetric.Should().Be(HttpStatusCode.BadRequest);
        zero.Should().Be(HttpStatusCode.BadRequest, "a plain HPA cannot scale to zero; a ScaledObject can");
        noTriggers.Should().Be(HttpStatusCode.BadRequest);
        unknownKind.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateAutoscaler_ChangesItAndAnswersWhatItWas()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("PUT", $"{Autoscalers}/{webScalerId}", ApiScopes.AutoscalingWrite,
            Json(new { kind = "Hpa", name = "web", targetName = "web", minReplicas = 3, maxReplicas = 12, targetCpuUtilization = 60 }));

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("previous").GetProperty("maxReplicas").GetInt32().Should().Be(6);
        body.GetProperty("current").GetProperty("maxReplicas").GetInt32().Should().Be(12);
        body.GetProperty("current").GetProperty("id").GetGuid().Should().Be(webScalerId);
    }

    /// <summary>
    /// The service found an autoscaler to change by its id and the tenant alone, so a change named
    /// through one app could land on another app's autoscaler. Through the API the autoscaler must be
    /// the app's, in that environment.
    /// </summary>
    [Fact]
    public async Task UpdateAndDeleteAutoscaler_NamedThroughAnotherAppOrAStrangers_AreNotFound()
    {
        (HttpStatusCode viaOurApp, _) = await CallAsync("PUT", $"{Autoscalers}/{strangerScalerId}", ApiScopes.AutoscalingWrite,
            Json(new { kind = "Hpa", name = "theirs", targetName = "web", targetCpuUtilization = 99 }));
        (HttpStatusCode deleteViaOurApp, _) = await CallAsync("DELETE", $"{Autoscalers}/{strangerScalerId}", ApiScopes.AutoscalingWrite);

        viaOurApp.Should().Be(HttpStatusCode.NotFound);
        deleteViaOurApp.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        db.KedaScalers.AsNoTracking().Single(s => s.Id == strangerScalerId).TargetCpuUtilization.Should().Be(50);
    }

    /// <summary>
    /// The same tenant, another of its apps. Both the service and the API found an autoscaler by id
    /// and tenant; through the API it must also be the named app's.
    /// </summary>
    [Fact]
    public async Task UpdateAndDeleteAutoscaler_OfAnotherOfTheTenantsApps_AreNotFound()
    {
        (HttpStatusCode updated, _) = await CallAsync("PUT", $"{Autoscalers}/{adminScalerId}", ApiScopes.AutoscalingWrite,
            Json(new { kind = "Hpa", name = "admin", targetName = "admin", targetCpuUtilization = 99 }));
        (HttpStatusCode deleted, _) = await CallAsync("DELETE", $"{Autoscalers}/{adminScalerId}", ApiScopes.AutoscalingWrite);

        updated.Should().Be(HttpStatusCode.NotFound);
        deleted.Should().Be(HttpStatusCode.NotFound);

        using ApplicationDbContext db = Db();
        KedaScaler admin = db.KedaScalers.AsNoTracking().Single(s => s.Id == adminScalerId);
        admin.AppId.Should().Be(adminId, "it was not moved into shop");
        admin.TargetCpuUtilization.Should().Be(80);
    }

    [Fact]
    public async Task DeleteAutoscaler_RemovesTheAppsOwn()
    {
        (HttpStatusCode deleted, _) = await CallAsync("DELETE", $"{Autoscalers}/{webScalerId}", ApiScopes.AutoscalingWrite);
        (HttpStatusCode again, _) = await CallAsync("DELETE", $"{Autoscalers}/{webScalerId}", ApiScopes.AutoscalingWrite);

        deleted.Should().Be(HttpStatusCode.NoContent);
        again.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ApplyAutoscalers_ReachesTheAppsNamespace()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("POST", $"{Autoscalers}/apply", ApiScopes.AutoscalingWrite);
        (HttpStatusCode stranger, _) = await CallAsync(
            "POST", $"/api/v1/apps/{strangerAppId}/environments/{strangerEnvironmentId}/autoscalers/apply", ApiScopes.AutoscalingWrite);

        status.Should().Be(HttpStatusCode.OK);
        JsonElement target = body.GetProperty("targets").EnumerateArray().Single();
        target.GetProperty("target").GetString().Should().Contain(Namespace);
        target.GetProperty("success").GetBoolean().Should().BeFalse();
        target.GetProperty("output").GetString().Should().Contain("kubeconfig");
        stranger.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ScanAutoscalers_SaysWhatItCouldNotRead()
    {
        (HttpStatusCode status, JsonElement body) = await CallAsync("GET", $"{Autoscalers}/scan", ApiScopes.AutoscalingRead);

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("errors").GetArrayLength().Should().BeGreaterThan(0, "the cluster could not be read");
        body.GetProperty("notApplied").GetArrayLength().Should().Be(0,
            "unreadable is not empty: nothing is reported missing from a cluster that could not be read");
    }

    // ── Who may hand out each scope ──

    [Theory]
    [InlineData(ApiScopes.KyvernoRead, "Governance:View")]
    [InlineData(ApiScopes.KyvernoWrite, "Governance:Edit")]
    [InlineData(ApiScopes.KyvernoManage, "Governance:Manage")]
    [InlineData(ApiScopes.AutoscalingRead, "Deployments:View")]
    [InlineData(ApiScopes.AutoscalingWrite, "Deployments:Edit")]
    public void PolicyAndAutoscalingScopes_AskWhatThePageAsksForTheSameAction(string scope, params string[] page)
    {
        ApiScopes.RolesNeededFor(scope).Select(r => $"{r.Feature}:{r.Level}").Should().BeEquivalentTo(page);
    }
}
