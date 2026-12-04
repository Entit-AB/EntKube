using System.Text.Json;
using EntKube.Installer;

namespace EntKube.Web.Tests;

/// <summary>
/// Covers the bundled image cache: a small registry beside the management plane that clusters pull
/// their images through, so that one host is the only thing that needs to reach the internet — or,
/// for an air-gapped site, the only thing that needs to be loaded with images.
///
/// The parts worth pinning are the ones that fail quietly:
///
///   The path a cluster pulls from is a contract. An image is cached under the name of the registry
///   it came from, and every cluster is configured against that layout. Changing it here would not
///   break the installer — it would break every pull, on every cluster, later.
///
///   The pull password is handed out to clusters. Regenerating it on a re-run would leave the cache
///   working and every cluster locked out of it.
///
///   The account clusters use must not be able to write. A cache that any cluster can push to is a
///   way for one cluster to replace the images another one runs.
/// </summary>
public class InstallerImageCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "entkube-installer-tests", Guid.NewGuid().ToString("N"));

    public InstallerImageCacheTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private Answers Tls() => new()
    {
        Directory = _dir,
        Exposure = Exposure.PublicTls,
        Domain = "entkube.example.com",
        AcmeEmail = "ops@example.com",
        Database = Database.Bundled,
        PostgresPassword = "pg-password",
        VaultRootKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
    };

    private Answers WithCache(ImageCache mode = ImageCache.PullThrough)
    {
        Answers a = Tls();
        a.ImageCache = mode;
        a.ImageCacheDomain = "images.example.com";
        a.ImageCachePullPassword = "pull-password";
        a.ImageCachePushPassword = "push-password";
        return a;
    }

    private static Renderer.GeneratedFile File(Answers answers, string name) =>
        new Renderer(answers).Files(new EnvFile()).Single(f => f.Name == name);

    private static JsonElement CacheConfig(Answers answers) =>
        JsonDocument.Parse(File(answers, "image-cache.json").Content).RootElement;

    // ── What gets deployed ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Without_a_cache_nothing_about_one_is_deployed()
    {
        Answers a = Tls();

        IReadOnlyList<Renderer.GeneratedFile> files = new Renderer(a).Files(new EnvFile());

        Assert.DoesNotContain(files, f => f.Name.StartsWith("image-cache", StringComparison.Ordinal));
        Assert.DoesNotContain("image-cache", File(a, "docker-compose.yml").Content);
        Assert.DoesNotContain("IMAGE_CACHE", File(a, "Caddyfile").Content);
        Assert.DoesNotContain("image-cache", a.Services);
    }

    [Fact]
    public void A_cache_brings_its_registry_its_volume_and_its_two_files()
    {
        Answers a = WithCache();

        string compose = File(a, "docker-compose.yml").Content;

        Assert.Contains("  image-cache:", compose);
        Assert.Contains("ghcr.io/project-zot/zot:", compose);
        Assert.Contains("./image-cache.json:/etc/zot/config.json:ro", compose);
        Assert.Contains("./image-cache.htpasswd:/etc/zot/htpasswd:ro", compose);
        Assert.Contains("image-cache-data:/var/lib/registry", compose);
        Assert.Contains("\n  image-cache-data:", compose);
        Assert.Contains("image-cache", a.Services);
    }

    [Fact]
    public void The_registry_is_never_published_on_a_host_port_of_its_own()
    {
        // It is reached through Caddy, which is what gives it a certificate. A published 5000 would
        // be the same registry over plain HTTP, with the same passwords travelling in the clear.
        string compose = File(WithCache(), "docker-compose.yml").Content;

        Assert.DoesNotContain("5000:5000", compose);
    }

    // ── How it is reached ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Caddy_serves_the_cache_on_its_own_hostname_after_the_main_site()
    {
        // A registry has to sit at the root of a hostname — clients do not accept one under a path.
        // And the main site stays first: the installer reads the domain back from the first block.
        Answers a = WithCache();

        string caddyfile = File(a, "Caddyfile").Content;

        int mainSite = caddyfile.IndexOf("{env.DOMAIN} {", StringComparison.Ordinal);
        int cacheSite = caddyfile.IndexOf("{env.IMAGE_CACHE_DOMAIN} {", StringComparison.Ordinal);

        Assert.True(mainSite >= 0 && cacheSite > mainSite);
        Assert.Contains("reverse_proxy image-cache:5000", caddyfile);
        Assert.Contains("IMAGE_CACHE_DOMAIN: \"${IMAGE_CACHE_DOMAIN}\"", File(a, "docker-compose.yml").Content);
    }

    [Fact]
    public void EntKube_is_told_where_the_cache_is_and_how_clusters_sign_in_to_it()
    {
        // This is what lets EntKube connect a cluster's Harbor to the cache without anybody copying
        // a password out of .env by hand. Only the read-only account is handed over.
        string compose = File(WithCache(), "docker-compose.yml").Content;

        Assert.Contains("ImageCache__Url: \"https://${IMAGE_CACHE_DOMAIN}\"", compose);
        Assert.Contains($"ImageCache__PullUsername: \"{Renderer.ImageCachePullUser}\"", compose);
        Assert.Contains("ImageCache__PullPassword: \"${IMAGE_CACHE_PULL_PASSWORD}\"", compose);
        Assert.DoesNotContain("IMAGE_CACHE_PUSH_PASSWORD", compose);
        Assert.DoesNotContain("ImageCache__", File(Tls(), "docker-compose.yml").Content);
    }

    // ── What it mirrors ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://registry-1.docker.io", "/docker.io")]
    [InlineData("https://ghcr.io", "/ghcr.io")]
    [InlineData("https://quay.io", "/quay.io")]
    [InlineData("https://registry.k8s.io", "/registry.k8s.io")]
    [InlineData("https://entit.azurecr.io", "/entit.azurecr.io")]
    public void Each_upstream_is_cached_on_demand_under_its_own_registry_name(string url, string destination)
    {
        // images.example.com/docker.io/library/nginx is docker.io/library/nginx. Clusters are
        // configured against exactly this layout.
        JsonElement registries = CacheConfig(WithCache())
            .GetProperty("extensions").GetProperty("sync").GetProperty("registries");

        JsonElement upstream = registries.EnumerateArray()
            .Single(r => r.GetProperty("urls")[0].GetString() == url);

        Assert.True(upstream.GetProperty("onDemand").GetBoolean());
        Assert.True(upstream.GetProperty("tlsVerify").GetBoolean());
        Assert.Equal("**", upstream.GetProperty("content")[0].GetProperty("prefix").GetString());
        Assert.Equal(destination, upstream.GetProperty("content")[0].GetProperty("destination").GetString());
    }

    [Fact]
    public void The_registry_EntKube_itself_is_installed_from_is_mirrored_too()
    {
        Answers a = WithCache();
        a.Registry = "registry.internal.example.com";

        string config = File(a, "image-cache.json").Content;

        Assert.Contains("\"https://registry.internal.example.com\"", config);
        Assert.Contains("\"/registry.internal.example.com\"", config);
        Assert.DoesNotContain("entit.azurecr.io", config);
    }

    [Fact]
    public void Docker_format_images_are_accepted_as_they_are()
    {
        // Most of Docker Hub is still in Docker's own manifest format. Without this the registry
        // refuses them, and the refusal surfaces on a cluster as an image that does not exist.
        JsonElement compat = CacheConfig(WithCache()).GetProperty("http").GetProperty("compat");

        Assert.Equal("docker2s2", compat[0].GetString());
    }

    [Fact]
    public void An_offline_cache_reaches_out_to_nothing()
    {
        // An air-gapped site has no upstream. Leaving the mirrors configured would make every pull
        // of an image that was never loaded wait on a connection that cannot succeed.
        Answers a = WithCache(ImageCache.Offline);

        Assert.False(CacheConfig(a).TryGetProperty("extensions", out _));
        Assert.Contains("  image-cache:", File(a, "docker-compose.yml").Content);
    }

    // ── Who may do what ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Nobody_reaches_the_cache_without_a_password()
    {
        JsonElement http = CacheConfig(WithCache()).GetProperty("http");

        Assert.Equal("/etc/zot/htpasswd",
            http.GetProperty("auth").GetProperty("htpasswd").GetProperty("path").GetString());
        Assert.DoesNotContain("anonymousPolicy", File(WithCache(), "image-cache.json").Content);
    }

    [Fact]
    public void The_account_clusters_use_can_read_and_nothing_else()
    {
        JsonElement policy = CacheConfig(WithCache())
            .GetProperty("http").GetProperty("accessControl")
            .GetProperty("repositories").GetProperty("**").GetProperty("policies")[0];

        Assert.Equal([Renderer.ImageCachePullUser],
            policy.GetProperty("users").EnumerateArray().Select(u => u.GetString()!).ToArray());
        Assert.Equal(["read"],
            policy.GetProperty("actions").EnumerateArray().Select(u => u.GetString()!).ToArray());
    }

    [Fact]
    public void Only_the_push_account_may_load_images()
    {
        JsonElement admin = CacheConfig(WithCache())
            .GetProperty("http").GetProperty("accessControl").GetProperty("adminPolicy");

        Assert.Equal([Renderer.ImageCachePushUser],
            admin.GetProperty("users").EnumerateArray().Select(u => u.GetString()!).ToArray());
        Assert.Contains("create", admin.GetProperty("actions").EnumerateArray().Select(u => u.GetString()!));
    }

    [Fact]
    public void The_password_file_holds_hashes_that_match_the_two_passwords_and_is_kept_private()
    {
        Renderer.GeneratedFile htpasswd = File(WithCache(), "image-cache.htpasswd");

        Dictionary<string, string> entries = htpasswd.Content
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(':', 2))
            .ToDictionary(parts => parts[0], parts => parts[1]);

        Assert.True(htpasswd.Secret);
        Assert.DoesNotContain("pull-password", htpasswd.Content);
        Assert.True(BCrypt.Net.BCrypt.Verify("pull-password", entries[Renderer.ImageCachePullUser]));
        Assert.True(BCrypt.Net.BCrypt.Verify("push-password", entries[Renderer.ImageCachePushUser]));
        Assert.False(BCrypt.Net.BCrypt.Verify("pull-password", entries[Renderer.ImageCachePushUser]));
    }

    // ── Re-runs ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_choice_is_written_down_so_a_rerun_offers_it_back()
    {
        EnvFile env = new();
        new Renderer(WithCache(ImageCache.Offline)).Files(env);

        Assert.Equal("offline", env.Get("IMAGE_CACHE"));
        Assert.Equal("images.example.com", env.Get("IMAGE_CACHE_DOMAIN"));
        Assert.Equal("pull-password", env.Get("IMAGE_CACHE_PULL_PASSWORD"));
    }

    [Fact]
    public void Turning_the_cache_off_and_on_again_keeps_the_password_clusters_were_given()
    {
        EnvFile env = new();
        new Renderer(WithCache()).Files(env);

        new Renderer(Tls()).Files(env);

        Assert.Equal("none", env.Get("IMAGE_CACHE"));
        Assert.Equal("pull-password", env.Get("IMAGE_CACHE_PULL_PASSWORD"));
        Assert.Equal("push-password", env.Get("IMAGE_CACHE_PUSH_PASSWORD"));
    }

    // ── Asking for it ────────────────────────────────────────────────────────────────────────────

    private Answers RunWizard(EnvFile env, params string[] flags) =>
        new Wizard(new Prompt(interactive: false), env, Options.Parse(flags)).Run(_dir, isUpgrade: false);

    private static readonly string[] TlsFlags = ["--domain", "entkube.example.com", "--acme-email", "ops@example.com"];

    [Fact]
    public void An_unknown_kind_of_cache_is_rejected_by_name()
    {
        InstallAbortedException ex = Assert.Throws<InstallAbortedException>(
            () => Options.Parse(["--image-cache", "sideways"]));

        Assert.Contains("sideways", ex.Message);
    }

    [Fact]
    public void A_scripted_install_gets_no_cache_unless_it_asks_for_one()
    {
        Answers a = RunWizard(new EnvFile(), TlsFlags);

        Assert.Equal(ImageCache.None, a.ImageCache);
    }

    [Fact]
    public void Asking_for_a_cache_generates_two_different_passwords()
    {
        Answers a = RunWizard(new EnvFile(),
            [.. TlsFlags, "--image-cache", "pull-through", "--image-cache-domain", "images.example.com"]);

        Assert.Equal(ImageCache.PullThrough, a.ImageCache);
        Assert.Equal("images.example.com", a.ImageCacheDomain);
        Assert.Equal(32, a.ImageCachePullPassword!.Length);
        Assert.Equal(32, a.ImageCachePushPassword!.Length);
        Assert.NotEqual(a.ImageCachePullPassword, a.ImageCachePushPassword);
    }

    [Fact]
    public void A_rerun_reuses_the_passwords_and_the_choice_it_finds()
    {
        EnvFile env = new();
        env.Set("IMAGE_CACHE", "offline");
        env.Set("IMAGE_CACHE_DOMAIN", "images.example.com");
        env.Set("IMAGE_CACHE_PULL_PASSWORD", "already-handed-out");
        env.Set("IMAGE_CACHE_PUSH_PASSWORD", "already-in-a-pipeline");

        Answers a = RunWizard(env, TlsFlags);

        Assert.Equal(ImageCache.Offline, a.ImageCache);
        Assert.Equal("already-handed-out", a.ImageCachePullPassword);
        Assert.Equal("already-in-a-pipeline", a.ImageCachePushPassword);
    }

    [Fact]
    public void A_cache_needs_a_hostname_of_its_own()
    {
        // Sharing the main domain would hand the registry's root path to the app, or the app's to
        // the registry. Guessing a name would order a certificate for a host that may not exist.
        Assert.Throws<InstallAbortedException>(
            () => RunWizard(new EnvFile(), [.. TlsFlags, "--image-cache", "pull-through"]));

        InstallAbortedException same = Assert.Throws<InstallAbortedException>(
            () => RunWizard(new EnvFile(),
                [.. TlsFlags, "--image-cache", "pull-through", "--image-cache-domain", "entkube.example.com"]));

        Assert.Contains("entkube.example.com", same.Message);
    }

    [Fact]
    public void A_cache_is_refused_when_there_is_no_TLS_to_put_it_behind()
    {
        // Clusters refuse a registry over plain HTTP unless every node is reconfigured to allow it,
        // and the passwords would cross the network in the clear.
        InstallAbortedException ex = Assert.Throws<InstallAbortedException>(
            () => RunWizard(new EnvFile(), ["--expose", "local", "--image-cache", "pull-through"]));

        Assert.Contains("--expose tls", ex.Message);
    }
}
