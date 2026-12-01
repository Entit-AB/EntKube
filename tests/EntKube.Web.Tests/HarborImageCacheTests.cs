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
