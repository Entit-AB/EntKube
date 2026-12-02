using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using EntKube.Installer;

namespace EntKube.Web.Tests;

/// <summary>
/// Covers carrying images across an air gap: saving them into a folder on a machine that can reach
/// the internet, and loading that folder into the image cache on a site that cannot.
///
/// The parts worth pinning are the ones that only show up later, on the far side of the gap, where
/// nothing can be fetched to put them right:
///
///   An image has to arrive under the same name the cache would have given it had it fetched the
///   image itself. Clusters are configured against that name, so an image loaded under any other
///   is an image no cluster can find.
///
///   Every fingerprint has to survive the trip. A workload pinned to an exact image must get that
///   exact image, and a download that was cut short must not be carried over as if it were whole.
///
///   The pieces have to go in in the right order. A registry refuses an image whose layers it has
///   not been given yet, and a tag that points at something half loaded is worse than no tag.
/// </summary>
public class InstallerImageBundleTests : IDisposable
{
    private const string OciIndex = "application/vnd.oci.image.index.v1+json";
    private const string OciManifest = "application/vnd.oci.image.manifest.v1+json";

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "entkube-installer-tests", Guid.NewGuid().ToString("N"));

    private readonly FakeRegistries _net = new();

    public InstallerImageBundleTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private RegistryClient Client(Func<string, RegistryLogin?>? logins = null) =>
        new(new HttpClient(_net), logins);

    private static readonly Uri Cache = new("https://images.example.com");

    // ── Naming an image ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("nginx", "docker.io", "library/nginx", "latest", "docker.io/library/nginx:latest")]
    [InlineData("nginx:1.27", "docker.io", "library/nginx", "1.27", "docker.io/library/nginx:1.27")]
    [InlineData("bitnami/redis:7", "docker.io", "bitnami/redis", "7", "docker.io/bitnami/redis:7")]
    [InlineData("index.docker.io/library/nginx:1.27", "docker.io", "library/nginx", "1.27", "docker.io/library/nginx:1.27")]
    [InlineData("ghcr.io/project-zot/zot:v2.1.23", "ghcr.io", "project-zot/zot", "v2.1.23", "ghcr.io/project-zot/zot:v2.1.23")]
    [InlineData("localhost:5000/team/app:dev", "localhost:5000", "team/app", "dev", "localhost:5000/team/app:dev")]
    public void An_image_is_known_by_its_full_name(
        string written, string registry, string repository, string tag, string name)
    {
        ImageReference image = ImageReference.Parse(written);

        Assert.Equal(registry, image.Registry);
        Assert.Equal(repository, image.Repository);
        Assert.Equal(tag, image.Tag);
        Assert.Null(image.Digest);
        Assert.Equal(name, image.Name);

        // The cache files an image under the registry it came from. This is the name clusters use.
        Assert.Equal($"{registry}/{repository}", image.CacheRepository);
    }

    [Fact]
    public void An_image_pinned_to_a_fingerprint_keeps_it()
    {
        string digest = "sha256:" + new string('a', 64);

        ImageReference pinned = ImageReference.Parse($"quay.io/prometheus/node-exporter@{digest}");
        ImageReference both = ImageReference.Parse($"nginx:1.27@{digest}");

        Assert.Equal(digest, pinned.Digest);
        Assert.Null(pinned.Tag);
        Assert.Equal($"quay.io/prometheus/node-exporter@{digest}", pinned.Name);

        Assert.Equal("1.27", both.Tag);
        Assert.Equal(digest, both.Digest);
        Assert.Equal($"docker.io/library/nginx:1.27@{digest}", both.Name);
    }

    [Fact]
    public void Docker_Hub_is_asked_at_the_address_it_actually_answers_on()
    {
        Assert.Equal("registry-1.docker.io", ImageReference.Parse("nginx").UpstreamHost);
        Assert.Equal("ghcr.io", ImageReference.Parse("ghcr.io/a/b").UpstreamHost);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Nginx")]
    [InlineData("nginx:")]
    [InlineData("nginx@sha256:short")]
    [InlineData("ghcr.io/")]
    [InlineData("has space/app")]
    public void Something_that_is_not_an_image_name_is_refused(string written)
    {
        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => ImageReference.Parse(written));

        Assert.Contains("image", refused.Message);
    }

    [Fact]
    public void An_image_list_is_one_image_per_line_with_notes_allowed()
    {
        IReadOnlyList<ImageReference> images = ImageList.Parse(
            """
            # What the monitoring stack needs
            nginx:1.27

            quay.io/prometheus/node-exporter:v1.8.2   # the node agent
            docker.io/library/nginx:1.27
            """);

        // The same image written two ways is one image.
        Assert.Equal(
            ["docker.io/library/nginx:1.27", "quay.io/prometheus/node-exporter:v1.8.2"],
            images.Select(i => i.Name));
    }

    [Fact]
    public void A_bad_line_in_an_image_list_says_which_line()
    {
        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => ImageList.Parse("nginx:1.27\nNot An Image\n"));

        Assert.Contains("line 2", refused.Message);
    }

    // ── Saving ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_saved_image_is_a_folder_any_registry_tool_can_read()
    {
        FakeImage nginx = _net.At("registry-1.docker.io").AddImage("library/nginx", "1.27", "config", "layer-one", "layer-two");

        ImageBundle bundle = new(_dir);
        ImageBundleReport report = await bundle.SaveAsync(
            Client(), [ImageReference.Parse("nginx:1.27")], platforms: [], log: null, CancellationToken.None);

        Assert.Equal(1, report.Images);
        Assert.Equal(3, report.BlobsCopied);

        // The standard layout: a marker file, an index of what is inside, and every piece filed
        // under its fingerprint.
        Assert.Contains("1.0.0", File.ReadAllText(Path.Combine(_dir, "oci-layout")));

        JsonNode index = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "index.json")))!;
        JsonNode entry = Assert.Single(index["manifests"]!.AsArray())!;

        Assert.Equal(nginx.ManifestDigest, entry["digest"]!.GetValue<string>());
        Assert.Equal(OciManifest, entry["mediaType"]!.GetValue<string>());
        Assert.Equal(
            "docker.io/library/nginx:1.27",
            entry["annotations"]!["org.opencontainers.image.ref.name"]!.GetValue<string>());

        foreach (string digest in nginx.BlobDigests.Append(nginx.ManifestDigest))
        {
            string file = Path.Combine(_dir, "blobs", "sha256", digest["sha256:".Length..]);
            Assert.Equal(digest, FakeRegistries.DigestOf(File.ReadAllBytes(file)));
        }
    }

    [Fact]
    public async Task An_image_built_for_several_machines_is_saved_for_all_of_them()
    {
        FakeImage multi = _net.At("registry-1.docker.io").AddMultiPlatformImage(
            "library/nginx", "1.27", "linux/amd64", "linux/arm64", "linux/s390x");

        ImageBundle bundle = new(_dir);
        await bundle.SaveAsync(Client(), [ImageReference.Parse("nginx:1.27")], [], null, CancellationToken.None);

        // Untouched, so the fingerprint a workload may be pinned to still names the same thing.
        JsonNode index = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "index.json")))!;
        Assert.Equal(multi.ManifestDigest, index["manifests"]![0]!["digest"]!.GetValue<string>());

        foreach (string digest in multi.ChildDigests.Concat(multi.BlobDigests))
        {
            Assert.True(File.Exists(Path.Combine(_dir, "blobs", "sha256", digest["sha256:".Length..])));
        }
    }

    [Fact]
    public async Task Asking_for_one_kind_of_machine_leaves_the_others_behind()
    {
        FakeImage multi = _net.At("registry-1.docker.io").AddMultiPlatformImage(
            "library/nginx", "1.27", "linux/amd64", "linux/arm64", "linux/s390x");

        ImageBundle bundle = new(_dir);
        await bundle.SaveAsync(
            Client(), [ImageReference.Parse("nginx:1.27")], ["linux/arm64"], null, CancellationToken.None);

        JsonNode index = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "index.json")))!;
        string saved = index["manifests"]![0]!["digest"]!.GetValue<string>();

        // A list of one is a different list, and so has a different fingerprint. What it lists is
        // the untouched arm64 image.
        Assert.NotEqual(multi.ManifestDigest, saved);

        JsonNode narrowed = JsonNode.Parse(
            File.ReadAllText(Path.Combine(_dir, "blobs", "sha256", saved["sha256:".Length..])))!;
        JsonNode only = Assert.Single(narrowed["manifests"]!.AsArray())!;

        Assert.Equal(multi.ChildDigests[1], only["digest"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(_dir, "blobs", "sha256", multi.ChildDigests[0]["sha256:".Length..])));
    }

    [Fact]
    public async Task Asking_for_a_machine_the_image_was_never_built_for_is_refused()
    {
        _net.At("registry-1.docker.io").AddMultiPlatformImage("library/nginx", "1.27", "linux/amd64");

        InstallAbortedException refused = await Assert.ThrowsAsync<InstallAbortedException>(
            () => new ImageBundle(_dir).SaveAsync(
                Client(), [ImageReference.Parse("nginx:1.27")], ["linux/riscv64"], null, CancellationToken.None));

        Assert.Contains("linux/riscv64", refused.Message);
        Assert.Contains("linux/amd64", refused.Message);
    }

    [Fact]
    public async Task A_piece_that_arrives_damaged_is_not_kept()
    {
        FakeRegistry hub = _net.At("registry-1.docker.io");
        FakeImage nginx = hub.AddImage("library/nginx", "1.27", "config", "layer-one");
        hub.Corrupt("library/nginx", nginx.BlobDigests[1]);

        InstallAbortedException refused = await Assert.ThrowsAsync<InstallAbortedException>(
            () => new ImageBundle(_dir).SaveAsync(
                Client(), [ImageReference.Parse("nginx:1.27")], [], null, CancellationToken.None));

        Assert.Contains(nginx.BlobDigests[1], refused.Message);

        // Nothing under the damaged piece's name, and the image is not listed as saved.
        Assert.False(File.Exists(Path.Combine(_dir, "blobs", "sha256", nginx.BlobDigests[1]["sha256:".Length..])));
        Assert.False(File.Exists(Path.Combine(_dir, "index.json"))
            && File.ReadAllText(Path.Combine(_dir, "index.json")).Contains("nginx"));
    }

    [Fact]
    public async Task Saving_again_fetches_only_what_is_missing()
    {
        FakeRegistry hub = _net.At("registry-1.docker.io");
        hub.AddImage("library/nginx", "1.27", "config", "shared-layer");
        hub.AddImage("library/httpd", "2.4", "other-config", "shared-layer");

        ImageBundle bundle = new(_dir);
        await bundle.SaveAsync(Client(), [ImageReference.Parse("nginx:1.27")], [], null, CancellationToken.None);

        _net.Requests.Clear();

        ImageBundleReport second = await bundle.SaveAsync(
            Client(),
            [ImageReference.Parse("nginx:1.27"), ImageReference.Parse("httpd:2.4")],
            [], null, CancellationToken.None);

        // Three pieces were already there: nginx's two, one of which httpd shares.
        Assert.Equal(1, second.BlobsCopied);
        Assert.Equal(3, second.BlobsSkipped);
        Assert.Single(_net.Requests, r => r.StartsWith("GET") && r.Contains("/blobs/"));

        // Both images are listed, the first one once.
        JsonNode index = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "index.json")))!;
        Assert.Equal(2, index["manifests"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_registry_that_wants_a_pass_first_is_given_one()
    {
        FakeRegistry hub = _net.At("registry-1.docker.io");
        hub.AddImage("library/nginx", "1.27", "config", "layer-one");
        hub.TokenRealm = "https://auth.docker.io/token";

        ImageBundleReport report = await new ImageBundle(_dir).SaveAsync(
            Client(), [ImageReference.Parse("nginx:1.27")], [], null, CancellationToken.None);

        Assert.Equal(1, report.Images);
        Assert.Contains(_net.Requests, r => r.StartsWith("GET https://auth.docker.io/token")
            && r.Contains("scope=repository%3Alibrary%2Fnginx%3Apull"));
    }

    [Fact]
    public async Task A_private_registry_is_signed_in_to_with_the_login_Docker_already_has()
    {
        FakeRegistry mine = _net.At("registry.example.com");
        mine.AddImage("team/app", "1.0", "config", "layer-one");
        mine.BasicLogin = new RegistryLogin("robot", "s3cret");

        string dockerConfig = Path.Combine(_dir, "docker-config.json");
        string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("robot:s3cret"));
        File.WriteAllText(dockerConfig, "{\"auths\":{\"registry.example.com\":{\"auth\":\"" + auth + "\"}}}");

        string target = Path.Combine(_dir, "bundle");
        ImageBundleReport report = await new ImageBundle(target).SaveAsync(
            Client(RegistryLogin.FromDockerConfig(dockerConfig)),
            [ImageReference.Parse("registry.example.com/team/app:1.0")], [], null, CancellationToken.None);

        Assert.Equal(1, report.Images);
    }

    [Fact]
    public void Docker_Hub_logins_are_found_under_the_old_address_Docker_files_them_by()
    {
        string dockerConfig = Path.Combine(_dir, "docker-config.json");
        string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("me:token"));
        File.WriteAllText(dockerConfig, "{\"auths\":{\"https://index.docker.io/v1/\":{\"auth\":\"" + auth + "\"}}}");

        Func<string, RegistryLogin?> logins = RegistryLogin.FromDockerConfig(dockerConfig);

        Assert.Equal(new RegistryLogin("me", "token"), logins("registry-1.docker.io"));
        Assert.Null(logins("ghcr.io"));
        Assert.Null(RegistryLogin.FromDockerConfig(Path.Combine(_dir, "absent.json"))("ghcr.io"));
    }

    // ── Loading ──────────────────────────────────────────────────────────────────────────────────

    private async Task<FakeImage> SaveNginxAsync()
    {
        FakeImage nginx = _net.At("registry-1.docker.io").AddMultiPlatformImage(
            "library/nginx", "1.27", "linux/amd64", "linux/arm64");

        await new ImageBundle(_dir).SaveAsync(
            Client(), [ImageReference.Parse("nginx:1.27")], [], null, CancellationToken.None);

        _net.Requests.Clear();
        return nginx;
    }

    [Fact]
    public async Task A_loaded_image_answers_to_the_name_the_cache_would_have_given_it()
    {
        FakeImage nginx = await SaveNginxAsync();
        FakeRegistry cache = _net.At("images.example.com");

        ImageBundleReport report = await new ImageBundle(_dir).LoadAsync(Client(), Cache, null, CancellationToken.None);

        Assert.Equal(1, report.Images);

        // Same name, same tag, same fingerprint as on the far side.
        (string mediaType, byte[] bytes) = cache.Manifest("docker.io/library/nginx", "1.27");
        Assert.Equal(OciIndex, mediaType);
        Assert.Equal(nginx.ManifestDigest, FakeRegistries.DigestOf(bytes));

        foreach (string digest in nginx.BlobDigests)
        {
            Assert.True(cache.HasBlob("docker.io/library/nginx", digest));
        }
    }

    [Fact]
    public async Task The_pieces_go_in_before_the_image_and_the_tag_goes_in_last()
    {
        await SaveNginxAsync();

        // This registry refuses an image whose pieces it has not been given, as real ones do.
        _net.At("images.example.com").RefuseIncompleteManifests = true;

        await new ImageBundle(_dir).LoadAsync(Client(), Cache, null, CancellationToken.None);

        List<string> manifestPuts = _net.Requests.Where(r => r.StartsWith("PUT") && r.Contains("/manifests/")).ToList();

        Assert.Equal(3, manifestPuts.Count);
        Assert.EndsWith("/manifests/1.27", manifestPuts[^1]);
    }

    [Fact]
    public async Task Loading_again_sends_nothing_the_cache_already_has()
    {
        await SaveNginxAsync();

        await new ImageBundle(_dir).LoadAsync(Client(), Cache, null, CancellationToken.None);
        _net.Requests.Clear();

        ImageBundleReport second = await new ImageBundle(_dir).LoadAsync(Client(), Cache, null, CancellationToken.None);

        Assert.Equal(0, second.BlobsCopied);
        Assert.DoesNotContain(_net.Requests, r => r.StartsWith("POST"));
    }

    [Fact]
    public async Task The_cache_is_signed_in_to_as_the_account_that_may_write()
    {
        await SaveNginxAsync();
        FakeRegistry cache = _net.At("images.example.com");
        cache.BasicLogin = new RegistryLogin("entkube-push", "push-password");

        RegistryClient client = Client(_ => new RegistryLogin("entkube-push", "push-password"));
        ImageBundleReport report = await new ImageBundle(_dir).LoadAsync(client, Cache, null, CancellationToken.None);

        Assert.Equal(1, report.Images);
    }

    [Fact]
    public async Task A_cache_that_turns_the_login_away_says_so_plainly()
    {
        await SaveNginxAsync();
        _net.At("images.example.com").BasicLogin = new RegistryLogin("entkube-push", "push-password");

        RegistryClient client = Client(_ => new RegistryLogin("entkube-push", "wrong"));

        InstallAbortedException refused = await Assert.ThrowsAsync<InstallAbortedException>(
            () => new ImageBundle(_dir).LoadAsync(client, Cache, null, CancellationToken.None));

        Assert.Contains("images.example.com", refused.Message);
        Assert.Contains("sign", refused.Message);
    }

    [Fact]
    public async Task A_folder_that_is_not_a_saved_set_of_images_is_refused()
    {
        InstallAbortedException refused = await Assert.ThrowsAsync<InstallAbortedException>(
            () => new ImageBundle(_dir).LoadAsync(Client(), Cache, null, CancellationToken.None));

        Assert.Contains(_dir, refused.Message);
        Assert.Contains("images save", refused.Message);
    }

    [Fact]
    public async Task A_set_with_a_piece_missing_is_refused_before_anything_is_tagged()
    {
        FakeImage nginx = await SaveNginxAsync();
        File.Delete(Path.Combine(_dir, "blobs", "sha256", nginx.BlobDigests[^1]["sha256:".Length..]));

        InstallAbortedException refused = await Assert.ThrowsAsync<InstallAbortedException>(
            () => new ImageBundle(_dir).LoadAsync(Client(), Cache, null, CancellationToken.None));

        Assert.Contains(nginx.BlobDigests[^1], refused.Message);
        Assert.DoesNotContain(_net.Requests, r => r.EndsWith("/manifests/1.27"));
    }

    // ── The commands ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Saving_needs_a_list_and_somewhere_to_put_it()
    {
        ImageCommand save = ImageCommand.Parse(
            ["save", "--images", "list.txt", "--output", "bundle", "--platform", "linux/amd64,linux/arm64"]);

        Assert.Equal(ImageCommandKind.Save, save.Kind);
        Assert.Equal("list.txt", save.ImagesFile);
        Assert.Equal(Path.GetFullPath("bundle"), save.Bundle);
        Assert.Equal(["linux/amd64", "linux/arm64"], save.Platforms);

        Assert.Contains("--images", Assert.Throws<InstallAbortedException>(
            () => ImageCommand.Parse(["save", "--output", "bundle"])).Message);
        Assert.Contains("--output", Assert.Throws<InstallAbortedException>(
            () => ImageCommand.Parse(["save", "--images", "list.txt"])).Message);
    }

    [Fact]
    public void Loading_finds_the_cache_and_its_writing_account_in_the_install()
    {
        File.WriteAllText(
            Path.Combine(_dir, ".env"),
            "IMAGE_CACHE=offline\nIMAGE_CACHE_DOMAIN=images.example.com\nIMAGE_CACHE_PUSH_PASSWORD=push-password\n");

        ImageCommand load = ImageCommand.Parse(["load", "--bundle", "bundle", "--directory", _dir]);
        ImageCacheTarget target = load.ResolveCache(EnvFile.Load(Path.Combine(_dir, ".env")));

        Assert.Equal(new Uri("https://images.example.com"), target.Url);
        Assert.Equal(new RegistryLogin(Renderer.ImageCachePushUser, "push-password"), target.Login);
    }

    [Fact]
    public void Loading_can_be_pointed_at_the_cache_by_another_address()
    {
        // Inside an air gap the cache's public name may not resolve from where the loader runs.
        EnvFile env = EnvFile.Parse(
            "IMAGE_CACHE=offline\nIMAGE_CACHE_DOMAIN=images.example.com\nIMAGE_CACHE_PUSH_PASSWORD=push-password\n");

        ImageCommand load = ImageCommand.Parse(
            ["load", "--bundle", "bundle", "--cache-url", "https://10.0.0.5/", "--skip-tls-verify"]);

        Assert.Equal(new Uri("https://10.0.0.5/"), load.ResolveCache(env).Url);
        Assert.True(load.SkipTlsVerify);
    }

    [Fact]
    public void Loading_into_an_install_with_no_cache_is_refused()
    {
        ImageCommand load = ImageCommand.Parse(["load", "--bundle", "bundle"]);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => load.ResolveCache(EnvFile.Parse("IMAGE_CACHE=none\n")));

        Assert.Contains("--image-cache", refused.Message);
    }

    [Fact]
    public void An_unknown_image_command_is_refused()
    {
        Assert.Throws<InstallAbortedException>(() => ImageCommand.Parse([]));
        Assert.Throws<InstallAbortedException>(() => ImageCommand.Parse(["push"]));
        Assert.Throws<InstallAbortedException>(() => ImageCommand.Parse(["load", "--bundle", "b", "--nope"]));
    }

    // ── A registry to talk to ────────────────────────────────────────────────────────────────────

    public sealed record FakeImage(
        string ManifestDigest, IReadOnlyList<string> ChildDigests, IReadOnlyList<string> BlobDigests);

    /// <summary>The network, as far as these tests go: a registry per hostname, and a list of what was asked.</summary>
    public sealed class FakeRegistries : HttpMessageHandler
    {
        private readonly Dictionary<string, FakeRegistry> _registries = [];

        public List<string> Requests { get; } = [];

        public FakeRegistry At(string host)
        {
            if (!_registries.TryGetValue(host, out FakeRegistry? registry))
            {
                registry = new FakeRegistry(host);
                _registries[host] = registry;
            }

            return registry;
        }

        public static string DigestOf(byte[] bytes) =>
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uri uri = request.RequestUri!;

            lock (Requests)
            {
                Requests.Add($"{request.Method} {uri.AbsoluteUri}");
            }

            // The pass desk: hands a pass to anyone who asks.
            if (uri.AbsolutePath == "/token")
            {
                return Json(HttpStatusCode.OK, """{"token":"a-pass"}""");
            }

            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);

            return At(uri.Host).Answer(request, body);
        }

        internal static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    public sealed class FakeRegistry(string host)
    {
        private readonly Dictionary<string, byte[]> _blobs = [];
        private readonly Dictionary<string, (string MediaType, byte[] Bytes)> _manifests = [];
        private readonly HashSet<string> _corrupt = [];
        private readonly HashSet<string> _uploads = [];

        /// <summary>When set, nothing is answered without a pass from this desk.</summary>
        public string? TokenRealm { get; set; }

        /// <summary>When set, nothing is answered without this name and password.</summary>
        public RegistryLogin? BasicLogin { get; set; }

        public bool RefuseIncompleteManifests { get; set; }

        public bool HasBlob(string repository, string digest) => _blobs.ContainsKey($"{repository}@{digest}");

        public (string MediaType, byte[] Bytes) Manifest(string repository, string reference) =>
            _manifests[$"{repository}@{reference}"];

        public void Corrupt(string repository, string digest) => _corrupt.Add($"{repository}@{digest}");

        public FakeImage AddImage(string repository, string tag, params string[] pieces)
        {
            (string digest, List<string> blobs) = AddSingle(repository, pieces);
            _manifests[$"{repository}@{tag}"] = _manifests[$"{repository}@{digest}"];

            return new FakeImage(digest, [], blobs);
        }

        public FakeImage AddMultiPlatformImage(string repository, string tag, params string[] platforms)
        {
            List<string> children = [];
            List<string> blobs = [];
            JsonArray entries = [];

            foreach (string platform in platforms)
            {
                (string digest, List<string> own) = AddSingle(repository, [$"config-{platform}", $"layer-{platform}"]);
                children.Add(digest);
                blobs.AddRange(own);

                string[] parts = platform.Split('/');
                entries.Add(new JsonObject
                {
                    ["mediaType"] = OciManifest,
                    ["digest"] = digest,
                    ["size"] = _manifests[$"{repository}@{digest}"].Bytes.Length,
                    ["platform"] = new JsonObject { ["os"] = parts[0], ["architecture"] = parts[1] },
                });
            }

            byte[] index = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["mediaType"] = OciIndex,
                ["manifests"] = entries,
            }.ToJsonString());

            string indexDigest = FakeRegistries.DigestOf(index);
            _manifests[$"{repository}@{indexDigest}"] = (OciIndex, index);
            _manifests[$"{repository}@{tag}"] = (OciIndex, index);

            return new FakeImage(indexDigest, children, blobs);
        }

        private (string Digest, List<string> Blobs) AddSingle(string repository, string[] pieces)
        {
            List<string> digests = [];
            JsonArray layers = [];
            JsonObject? config = null;

            foreach (string piece in pieces)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(piece);
                string digest = FakeRegistries.DigestOf(bytes);
                _blobs[$"{repository}@{digest}"] = bytes;
                digests.Add(digest);

                JsonObject descriptor = new()
                {
                    ["mediaType"] = "application/octet-stream",
                    ["digest"] = digest,
                    ["size"] = bytes.Length,
                };

                if (config is null)
                {
                    config = descriptor;
                }
                else
                {
                    layers.Add(descriptor);
                }
            }

            byte[] manifest = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["mediaType"] = OciManifest,
                ["config"] = config,
                ["layers"] = layers,
            }.ToJsonString());

            string manifestDigest = FakeRegistries.DigestOf(manifest);
            _manifests[$"{repository}@{manifestDigest}"] = (OciManifest, manifest);

            return (manifestDigest, digests);
        }

        internal HttpResponseMessage Answer(HttpRequestMessage request, byte[] body)
        {
            // Whoever is at the door has to be let in first.

            AuthenticationHeaderValue? given = request.Headers.Authorization;

            if (TokenRealm is not null && given is not { Scheme: "Bearer", Parameter: "a-pass" })
            {
                string repositoryAsked = request.RequestUri!.AbsolutePath.Split("/manifests/")[0].Split("/blobs/")[0]["/v2/".Length..];
                HttpResponseMessage challenge = new(HttpStatusCode.Unauthorized);
                challenge.Headers.TryAddWithoutValidation(
                    "WWW-Authenticate",
                    $"Bearer realm=\"{TokenRealm}\",service=\"{host}\",scope=\"repository:{repositoryAsked}:pull\"");
                return challenge;
            }

            if (BasicLogin is not null)
            {
                string expected = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{BasicLogin.Username}:{BasicLogin.Password}"));

                if (given is not { Scheme: "Basic" } || given.Parameter != expected)
                {
                    HttpResponseMessage challenge = new(HttpStatusCode.Unauthorized);
                    challenge.Headers.TryAddWithoutValidation("WWW-Authenticate", "Basic realm=\"registry\"");
                    return challenge;
                }
            }

            string path = request.RequestUri!.AbsolutePath;
            string method = request.Method.Method;

            // A finished upload: the bytes arrive with the fingerprint they claim to have.

            if (method == "PUT" && path.Contains("/blobs/uploads/"))
            {
                string repository = path["/v2/".Length..path.IndexOf("/blobs/uploads/", StringComparison.Ordinal)];
                string claimed = Uri.UnescapeDataString(
                    request.RequestUri.Query.Split("digest=")[1].Split('&')[0]);

                if (!_uploads.Contains(path) || FakeRegistries.DigestOf(body) != claimed)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }

                _blobs[$"{repository}@{claimed}"] = body;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (method == "POST" && path.EndsWith("/blobs/uploads/", StringComparison.Ordinal))
            {
                string session = path + Guid.NewGuid().ToString("N");
                _uploads.Add(session);

                HttpResponseMessage accepted = new(HttpStatusCode.Accepted);
                accepted.Headers.TryAddWithoutValidation("Location", session + "?state=abc");
                return accepted;
            }

            if (path.Contains("/blobs/"))
            {
                string repository = path["/v2/".Length..path.IndexOf("/blobs/", StringComparison.Ordinal)];
                string digest = path[(path.IndexOf("/blobs/", StringComparison.Ordinal) + "/blobs/".Length)..];
                string key = $"{repository}@{digest}";

                if (!_blobs.TryGetValue(key, out byte[]? bytes))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (method == "HEAD")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                byte[] served = _corrupt.Contains(key) ? Encoding.UTF8.GetBytes("damaged in transit") : bytes;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served) };
            }

            if (path.Contains("/manifests/"))
            {
                string repository = path["/v2/".Length..path.IndexOf("/manifests/", StringComparison.Ordinal)];
                string reference = path[(path.IndexOf("/manifests/", StringComparison.Ordinal) + "/manifests/".Length)..];

                if (method == "PUT")
                {
                    string mediaType = request.Content!.Headers.ContentType!.MediaType!;

                    if (RefuseIncompleteManifests && !IsComplete(repository, body))
                    {
                        return new HttpResponseMessage(HttpStatusCode.BadRequest);
                    }

                    _manifests[$"{repository}@{reference}"] = (mediaType, body);
                    _manifests[$"{repository}@{FakeRegistries.DigestOf(body)}"] = (mediaType, body);
                    return new HttpResponseMessage(HttpStatusCode.Created);
                }

                if (!_manifests.TryGetValue($"{repository}@{reference}", out (string MediaType, byte[] Bytes) found))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                // A real registry only hands over a kind of manifest the caller said it can read.

                if (!request.Headers.Accept.Any(a => a.MediaType == found.MediaType))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                HttpResponseMessage ok = new(HttpStatusCode.OK) { Content = new ByteArrayContent(found.Bytes) };
                ok.Content.Headers.ContentType = new MediaTypeHeaderValue(found.MediaType);
                return ok;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private bool IsComplete(string repository, byte[] manifest)
        {
            JsonNode node = JsonNode.Parse(manifest)!;

            IEnumerable<string> children = node["manifests"]?.AsArray()
                .Select(m => m!["digest"]!.GetValue<string>()) ?? [];

            IEnumerable<string> pieces = (node["layers"]?.AsArray().Select(l => l!["digest"]!.GetValue<string>()) ?? [])
                .Concat(node["config"] is JsonNode config ? [config["digest"]!.GetValue<string>()] : []);

            return children.All(c => _manifests.ContainsKey($"{repository}@{c}"))
                && pieces.All(p => _blobs.ContainsKey($"{repository}@{p}"));
        }
    }
}
