using EntKube.Web.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace EntKube.Web.Tests;

/// <summary>
/// Connecting a cluster's Harbor to the image cache that runs beside EntKube.
///
/// <para>The connection is two things inside Harbor: an endpoint that says where the cache is and how
/// to sign in to it, and one project that pulls through that endpoint. After that an image is
/// addressed as <c>harbor/cache/docker.io/library/nginx</c>, and Harbor fetches it from the cache the
/// first time a node asks.</para>
///
/// <para>What is pinned here is the deciding, not the talking to Harbor. Pressing Connect twice must
/// change nothing, and a Harbor that already has something else under either name must be left alone
/// and told why — quietly reusing a stranger's endpoint would send every pull somewhere the operator
/// never chose.</para>
/// </summary>
public class HarborImageCacheTests
{
    private static readonly ImageCacheSettings Cache =
        new("https://images.example.com", "entkube-pull", "pull-password");

    private static HarborRegistryInfo Endpoint(long id, string name, string url) =>
        new() { Id = id, Name = name, Type = "docker-registry", Url = url };

    private static HarborProjectInfo Project(string name, long? registryId) =>
        new() { Name = name, IsProxyCache = registryId is not null, RegistryId = registryId };

    // ── Knowing whether there is a cache at all ──────────────────────────────────────────────────

    [Fact]
    public void Settings_are_read_from_the_values_the_installer_hands_over()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ImageCache:Url"] = "https://images.example.com/",
                ["ImageCache:PullUsername"] = "entkube-pull",
                ["ImageCache:PullPassword"] = "pull-password",
            })
            .Build();

        ImageCacheSettings? settings = ImageCacheSettings.From(configuration);

        settings.Should().Be(Cache, "a trailing slash is the same address");
    }

    [Theory]
    [InlineData(null, "entkube-pull", "pw")]
    [InlineData("", "entkube-pull", "pw")]
    [InlineData("https://images.example.com", "entkube-pull", "")]
    [InlineData("https://images.example.com", null, "pw")]
    public void An_install_without_a_complete_cache_has_none(string? url, string? user, string? password)
    {
        // Half a configuration is not a cache: an endpoint with no password would be created in
        // Harbor, look healthy, and fail every pull with an authentication error.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ImageCache:Url"] = url,
                ["ImageCache:PullUsername"] = user,
                ["ImageCache:PullPassword"] = password,
            })
            .Build();

        ImageCacheSettings.From(configuration).Should().BeNull();
    }

    // ── Deciding what to do ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_Harbor_that_has_never_been_connected_gets_the_endpoint_and_the_project()
    {
        HarborImageCachePlan plan = HarborImageCachePlan.For(Cache, registries: [], projects: []);

        plan.Refusal.Should().BeNull();
        plan.CreateRegistry.Should().BeTrue();
        plan.CreateProject.Should().BeTrue();
        plan.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void Connecting_twice_changes_nothing()
    {
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            Cache,
            registries: [Endpoint(7, HarborImageCache.RegistryName, "https://images.example.com")],
            projects: [Project(HarborImageCache.ProjectName, registryId: 7)]);

        plan.Refusal.Should().BeNull();
        plan.CreateRegistry.Should().BeFalse();
        plan.CreateProject.Should().BeFalse();
        plan.IsConnected.Should().BeTrue();
    }

    [Fact]
    public void A_connection_that_stopped_half_way_is_finished_rather_than_started_again()
    {
        // The endpoint was created and the project was not — a timeout, a closed tab. A second
        // endpoint under the same name is something Harbor refuses.
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            Cache,
            registries: [Endpoint(7, HarborImageCache.RegistryName, "https://IMAGES.example.com/")],
            projects: []);

        plan.Refusal.Should().BeNull();
        plan.CreateRegistry.Should().BeFalse();
        plan.ExistingRegistryId.Should().Be(7);
        plan.CreateProject.Should().BeTrue();
    }

    [Fact]
    public void An_endpoint_of_ours_that_points_somewhere_else_is_not_silently_reused()
    {
        // The cache was moved to a new hostname. The old endpoint still carries our name, and a
        // project built on it would pull from an address that no longer answers.
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            Cache,
            registries: [Endpoint(7, HarborImageCache.RegistryName, "https://old-images.example.com")],
            projects: []);

        plan.Refusal.Should().Contain("https://old-images.example.com")
            .And.Contain("https://images.example.com");
        plan.CreateRegistry.Should().BeFalse();
        plan.CreateProject.Should().BeFalse();
    }

    [Fact]
    public void A_project_somebody_else_made_under_the_same_name_is_left_alone()
    {
        HarborImageCachePlan ordinary = HarborImageCachePlan.For(
            Cache, registries: [], projects: [Project(HarborImageCache.ProjectName, registryId: null)]);

        HarborImageCachePlan otherProxy = HarborImageCachePlan.For(
            Cache,
            registries: [Endpoint(3, "docker-hub-proxy", "https://hub.docker.com")],
            projects: [Project(HarborImageCache.ProjectName, registryId: 3)]);

        ordinary.Refusal.Should().Contain($"\"{HarborImageCache.ProjectName}\"");
        ordinary.CreateRegistry.Should().BeFalse("nothing is created when the connection cannot be completed");
        otherProxy.Refusal.Should().Contain($"\"{HarborImageCache.ProjectName}\"");
    }

    // ── Trusting the cache's certificate ─────────────────────────────────────────────────────────

    private const string AuthorityPem = "-----BEGIN CERTIFICATE-----\nMIIBsite\n-----END CERTIFICATE-----\n";

    private static readonly ImageCacheSettings PrivateCache = Cache with { AuthorityPem = AuthorityPem };

    private static readonly HarborRegistryInfo[] Connected =
        [new() { Id = 7, Name = HarborImageCache.RegistryName, Type = "docker-registry", Url = "https://images.example.com", Status = "healthy" }];

    [Fact]
    public void The_authority_behind_the_cache_is_read_from_the_file_the_installer_mounts()
    {
        string file = Path.Combine(Path.GetTempPath(), $"entkube-authority-{Guid.NewGuid():N}.crt");
        File.WriteAllText(file, AuthorityPem);

        try
        {
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ImageCache:Url"] = "https://images.example.com",
                    ["ImageCache:PullUsername"] = "entkube-pull",
                    ["ImageCache:PullPassword"] = "pull-password",
                    ["ImageCache:CaFile"] = file,
                })
                .Build();

            ImageCacheSettings.From(configuration)!.AuthorityPem.Should().Be(AuthorityPem);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_cache_whose_authority_file_is_missing_is_still_a_cache()
    {
        // The certificate may come from an authority every machine knows, in which case there is
        // no file — and a file that has gone missing must not make the cache vanish from the page.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ImageCache:Url"] = "https://images.example.com",
                ["ImageCache:PullUsername"] = "entkube-pull",
                ["ImageCache:PullPassword"] = "pull-password",
                ["ImageCache:CaFile"] = "/nowhere/authority.crt",
            })
            .Build();

        ImageCacheSettings? settings = ImageCacheSettings.From(configuration);

        settings.Should().NotBeNull();
        settings!.AuthorityPem.Should().BeNull();
    }

    [Fact]
    public void A_Harbor_that_was_never_told_about_the_authority_is_handed_it_first()
    {
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            PrivateCache, registries: [], projects: [], new HarborTrust(BundleSecretName: null, AuthorityPem: null));

        plan.Refusal.Should().BeNull();
        plan.GiveAuthority.Should().BeTrue();
        plan.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void A_Harbor_connected_before_there_was_an_authority_is_not_finished()
    {
        // The endpoint and the project are there from an earlier Connect. Then the site handed
        // over its authority. Pressing Connect again must pass it on, so the card must offer to.
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            PrivateCache, Connected, [Project(HarborImageCache.ProjectName, registryId: 7)],
            new HarborTrust(BundleSecretName: null, AuthorityPem: null));

        plan.GiveAuthority.Should().BeTrue();
        plan.CreateRegistry.Should().BeFalse();
        plan.CreateProject.Should().BeFalse();
        plan.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void A_Harbor_that_already_holds_this_authority_is_not_handed_it_again()
    {
        // Stored text may differ in line endings and trailing space. It is the same certificate.
        HarborTrust held = new(HarborImageCache.AuthoritySecretName("harbor"), AuthorityPem.Replace("\n", "\r\n") + "  ");

        HarborImageCachePlan plan = HarborImageCachePlan.For(
            PrivateCache, Connected, [Project(HarborImageCache.ProjectName, registryId: 7)], held);

        plan.GiveAuthority.Should().BeFalse();
        plan.IsConnected.Should().BeTrue();
    }

    [Fact]
    public void A_Harbor_whose_chart_no_longer_points_at_the_secret_is_handed_it_again()
    {
        // The certificate is still in the vault, but somebody removed the setting that makes
        // Harbor read it. Holding it and using it are different things.
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            PrivateCache, Connected, [Project(HarborImageCache.ProjectName, registryId: 7)],
            new HarborTrust(BundleSecretName: null, AuthorityPem));

        plan.GiveAuthority.Should().BeTrue();
    }

    [Fact]
    public void A_renewed_authority_replaces_the_one_Harbor_holds()
    {
        HarborTrust old = new(HarborImageCache.AuthoritySecretName("harbor"), AuthorityPem.Replace("site", "old"));

        HarborImageCachePlan plan = HarborImageCachePlan.For(
            PrivateCache, Connected, [Project(HarborImageCache.ProjectName, registryId: 7)], old);

        plan.GiveAuthority.Should().BeTrue();
    }

    [Fact]
    public void A_Harbor_that_takes_its_authorities_from_somewhere_of_its_own_is_left_alone()
    {
        // Harbor reads its extra authorities from one named secret. An operator who already
        // pointed it at their own would lose every authority in it if we pointed it at ours.
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            PrivateCache, registries: [], projects: [], new HarborTrust("corp-ca-bundle", AuthorityPem: null));

        plan.Refusal.Should().Contain("corp-ca-bundle").And.Contain("ca.crt");
        plan.GiveAuthority.Should().BeFalse();
        plan.CreateRegistry.Should().BeFalse();
    }

    [Fact]
    public void A_cache_with_a_certificate_everyone_trusts_hands_nothing_over()
    {
        HarborImageCachePlan plan = HarborImageCachePlan.For(
            Cache, registries: [], projects: [], new HarborTrust("corp-ca-bundle", AuthorityPem: null));

        plan.Refusal.Should().BeNull();
        plan.GiveAuthority.Should().BeFalse();
    }

    [Fact]
    public void Until_Harbor_is_applied_again_the_card_says_the_authority_is_not_in_use_yet()
    {
        // Harbor reads its authorities when its pods start. Handing one over changes nothing
        // until the component is applied — and the endpoint stays unhealthy until then.
        HarborRegistryInfo[] unhealthy =
            [new() { Id = 7, Name = HarborImageCache.RegistryName, Url = "https://images.example.com", Status = "unhealthy" }];
        HarborTrust held = new(HarborImageCache.AuthoritySecretName("harbor"), AuthorityPem);

        HarborImageCachePlan waiting = HarborImageCachePlan.For(
            PrivateCache, unhealthy, [Project(HarborImageCache.ProjectName, registryId: 7)], held);

        HarborImageCachePlan working = HarborImageCachePlan.For(
            PrivateCache, Connected, [Project(HarborImageCache.ProjectName, registryId: 7)], held);

        waiting.IsConnected.Should().BeTrue();
        waiting.AuthorityAwaitsApply.Should().BeTrue();
        working.AuthorityAwaitsApply.Should().BeFalse();

        // Straight after the authority is handed over there is no endpoint yet to judge by. The
        // card still has to say that Harbor must be applied before Connect can finish.
        HarborImageCachePlan justHanded = HarborImageCachePlan.For(PrivateCache, registries: [], projects: [], held);
        justHanded.GiveAuthority.Should().BeFalse();
        justHanded.CreateRegistry.Should().BeTrue();
        justHanded.AuthorityAwaitsApply.Should().BeTrue();

        // A cache with no authority of its own has nothing waiting, healthy or not.
        HarborImageCachePlan.For(Cache, unhealthy, [Project(HarborImageCache.ProjectName, registryId: 7)])
            .AuthorityAwaitsApply.Should().BeFalse();
    }

    [Fact]
    public void The_secret_that_carries_the_authority_is_named_after_the_Harbor_release()
    {
        HarborImageCache.AuthoritySecretName("harbor").Should().Be("harbor-image-cache-ca");
        HarborImageCache.AuthorityKey.Should().Be("ca.crt", "that is the one name Harbor's chart reads");
    }

    // ── Harbor's answer to a new endpoint ────────────────────────────────────────────────────────

    [Fact]
    public void An_endpoint_Harbor_created_without_saying_anything_back_counts_as_created()
    {
        // Harbor 2.15 answers 201 with an empty body. Treating that as unreadable made a successful
        // connection look like a failed one, with the endpoint sitting there all the same.
        HarborRegistryInfo created = HarborService.ReadCreatedRegistry(
            body: "", HarborImageCache.RegistryName, "docker-registry", "https://images.example.com");

        created.Name.Should().Be(HarborImageCache.RegistryName);
        created.Url.Should().Be("https://images.example.com");
        created.Id.Should().Be(0, "the number is not in the answer and has to be looked up by name");
    }

    [Fact]
    public void An_endpoint_Harbor_does_describe_is_read_as_described()
    {
        HarborRegistryInfo created = HarborService.ReadCreatedRegistry(
            """{"id":7,"name":"entkube-image-cache","status":"healthy"}""",
            HarborImageCache.RegistryName, "docker-registry", "https://images.example.com");

        created.Id.Should().Be(7);
        created.Status.Should().Be("healthy");
    }

    // ── Saying where an image is now ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("nginx", "harbor.example.com/cache/docker.io/library/nginx")]
    [InlineData("nginx:1.27", "harbor.example.com/cache/docker.io/library/nginx:1.27")]
    [InlineData("bitnami/redis:7", "harbor.example.com/cache/docker.io/bitnami/redis:7")]
    [InlineData("docker.io/library/nginx:1.27", "harbor.example.com/cache/docker.io/library/nginx:1.27")]
    [InlineData("index.docker.io/bitnami/redis", "harbor.example.com/cache/docker.io/bitnami/redis")]
    [InlineData("ghcr.io/project-zot/zot:v2.1.23", "harbor.example.com/cache/ghcr.io/project-zot/zot:v2.1.23")]
    [InlineData("registry.k8s.io/pause:3.10", "harbor.example.com/cache/registry.k8s.io/pause:3.10")]
    [InlineData("quay.io/prometheus/node-exporter@sha256:abc", "harbor.example.com/cache/quay.io/prometheus/node-exporter@sha256:abc")]
    public void An_image_keeps_its_full_name_behind_the_cache(string image, string expected)
    {
        // "nginx" is shorthand that only Docker Hub understands. Behind the cache the registry has to
        // be spelled out, because the cache files each image under the registry it came from.
        HarborImageCache.PullAddress("https://harbor.example.com/", image).Should().Be(expected);
    }
}
