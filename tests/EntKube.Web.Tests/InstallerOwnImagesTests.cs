using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using EntKube.Installer;
using FakeImage = EntKube.Web.Tests.InstallerImageBundleTests.FakeImage;
using FakeRegistries = EntKube.Web.Tests.InstallerImageBundleTests.FakeRegistries;
using FakeRegistry = EntKube.Web.Tests.InstallerImageBundleTests.FakeRegistry;

namespace EntKube.Web.Tests;

/// <summary>
/// Covers installing EntKube itself on a server with no internet.
///
/// The image cache carries the images clusters run. But the management plane is containers too —
/// the app, its database, Caddy, the cache itself — and an installer that fetches those from the
/// internet stops at its first step on a site that has none. So they are carried over in the same
/// folder as everything else, and on the far side the installer hands them to Docker instead of
/// asking Docker to fetch them.
///
/// The parts worth pinning:
///
///   The list of images to carry must be the list the generated compose file actually runs. One
///   that drifts is found out on the far side of the air gap, where nothing can be fetched.
///
///   A server that is missing an image must be told so before a single file is replaced — not
///   after its configuration has been rewritten for containers that cannot start.
///
///   Running the installer again without the folder must not go back to pulling.
/// </summary>
public class InstallerOwnImagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "entkube-installer-tests", Guid.NewGuid().ToString("N"));

    private readonly string _bundle;
    private readonly FakeRegistries _net = new();

    public InstallerOwnImagesTests()
    {
        _bundle = Path.Combine(_dir, "bundle");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>An install with every optional part switched on, so every image is in play.</summary>
    private Answers Everything() => new()
    {
        Directory = Path.Combine(_dir, "install"),
        Exposure = Exposure.PublicTls,
        Domain = "entkube.example.com",
        AcmeEmail = "ops@example.com",
        Database = Database.Bundled,
        PostgresPassword = "pg-password",
        VaultRootKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        TelemetryStorage = TelemetryStorage.BundledMinio,
        MinioUser = "minio",
        MinioPassword = "minio-password",
        ImageCache = ImageCache.Offline,
        ImageCacheDomain = "images.example.com",
        ImageCachePullPassword = "pull-password",
        ImageCachePushPassword = "push-password",
        Registry = "registry.example.com",
        ImageTag = "1.4.0",
    };

    /// <summary>The smallest install there is: the app on a local port, with nothing beside it.</summary>
    private Answers Smallest() => new()
    {
        Directory = Path.Combine(_dir, "install"),
        Exposure = Exposure.LocalPort,
        Database = Database.Sqlite,
        VaultRootKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        Registry = "registry.example.com",
        ImageTag = "1.4.0",
    };

    // ── Which images an install runs ─────────────────────────────────────────────────────────────

    [Fact]
    public void The_images_to_carry_are_exactly_the_ones_the_compose_file_runs()
    {
        Answers answers = Everything();
        string compose = new Renderer(answers).RenderCompose();

        // Read the image out of every service in the generated file, filling in the two blanks the
        // .env fills in on a real install.

        List<string> inCompose = compose.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("image:", StringComparison.Ordinal))
            .Select(line => line["image:".Length..].Trim()
                .Replace("${REGISTRY}", answers.Registry)
                .Replace("${IMAGE_TAG}", answers.ImageTag))
            .Select(written => ImageReference.Parse(written).Name)
            .Order()
            .ToList();

        List<string> toCarry = InstallerImages.For(answers).Select(image => image.Name).Order().ToList();

        Assert.Equal(inCompose, toCarry);
        Assert.Contains("registry.example.com/entkube:1.4.0", toCarry);
        Assert.Equal(6, toCarry.Count);
    }

    [Fact]
    public void An_install_with_nothing_beside_the_app_needs_only_the_app()
    {
        Assert.Equal(
            ["registry.example.com/entkube:1.4.0"],
            InstallerImages.For(Smallest()).Select(image => image.Name));
    }

    [Fact]
    public void A_database_that_was_already_there_keeps_the_image_it_runs_on()
    {
        Answers answers = Smallest();
        answers.Database = Database.Bundled;
        answers.PostgresPassword = "pg-password";
        answers.AdoptedDatabase = new AdoptedDatabase("db", "postgres:15.4", "pgdata", "/var/lib/postgresql/data", false, "entkube", "entkube");

        List<string> images = InstallerImages.For(answers).Select(image => image.Name).ToList();

        Assert.Contains("docker.io/library/postgres:15.4", images);
        Assert.DoesNotContain(images, name => name.EndsWith("postgres:17", StringComparison.Ordinal));
    }

    [Fact]
    public void Saving_for_an_install_takes_everything_any_install_could_run()
    {
        // Whoever saves the images is not the one answering the installer's questions, and does
        // not know which optional parts the site will switch on. So the save takes them all.

        List<string> saved = InstallerImages.Everything("registry.example.com", "1.4.0")
            .Select(image => image.Name).ToList();

        Answers answers = Everything();
        answers.TelemetryStorage = TelemetryStorage.LocalDisk;

        foreach (ImageReference needed in InstallerImages.For(answers))
        {
            Assert.Contains(needed.Name, saved);
        }
    }

    [Fact]
    public void Images_that_can_no_longer_be_fetched_from_anywhere_are_not_asked_for_when_saving()
    {
        // MinIO withdrew its images from Docker Hub. A save that asked for them would stop there,
        // and take the images that do exist down with it.

        List<string> saved = InstallerImages.Everything("registry.example.com", "1.4.0")
            .Select(image => image.Name).ToList();

        Assert.DoesNotContain(saved, name => name.Contains("minio", StringComparison.Ordinal));
    }

    [Fact]
    public void The_install_directory_is_made_before_docker_is_asked_anything()
    {
        // Commands are run from inside the install directory. On a first install it does not
        // exist yet, and a command started from a directory that is not there fails in a way that
        // looks exactly like Docker not being installed.

        FakeHost host = new();
        new InstallRunner(host, new Log()).CheckHost(Path.Combine(_dir, "fresh"));

        Assert.StartsWith("make directory", host.Calls[0]);
        Assert.Contains(host.Calls, call => call.StartsWith("docker version", StringComparison.Ordinal));
    }

    // ── Turning the folder into something Docker can load ────────────────────────────────────────

    private RegistryClient Client() => new(new HttpClient(_net), null);

    private async Task SaveAsync(params string[] images) =>
        await new ImageBundle(_bundle).SaveAsync(
            Client(), images.Select(ImageReference.Parse).ToList(), [], null, CancellationToken.None);

    private static Dictionary<string, byte[]> ReadArchive(string path)
    {
        Dictionary<string, byte[]> entries = [];

        using FileStream file = File.OpenRead(path);
        using TarReader reader = new(file);

        while (reader.GetNextEntry() is TarEntry entry)
        {
            using MemoryStream bytes = new();
            entry.DataStream?.CopyTo(bytes);
            entries[entry.Name] = bytes.ToArray();
        }

        return entries;
    }

    private static string Hex(string digest) => digest["sha256:".Length..];

    [Fact]
    public async Task The_archive_holds_each_image_under_its_name_built_for_this_kind_of_machine()
    {
        FakeRegistry hub = _net.At("registry-1.docker.io");
        FakeImage caddy = hub.AddMultiPlatformImage("library/caddy", "2", "linux/amd64", "linux/arm64");
        FakeImage app = _net.At("registry.example.com").AddImage("entkube", "1.4.0", "app-config", "app-layer-1", "app-layer-2");
        await SaveAsync("caddy:2", "registry.example.com/entkube:1.4.0");

        string archive = Path.Combine(_dir, "images.tar");
        new ImageBundle(_bundle).WriteDockerArchive(
            archive,
            [ImageReference.Parse("caddy:2"), ImageReference.Parse("registry.example.com/entkube:1.4.0")],
            "linux/arm64");

        Dictionary<string, byte[]> entries = ReadArchive(archive);

        // Docker reads one of two tables of contents, depending on how it stores images. Both are
        // there, and both name the images the way compose will ask for them.

        JsonArray table = JsonNode.Parse(entries["manifest.json"])!.AsArray();
        JsonNode caddyRow = table.Single(row => row!["RepoTags"]![0]!.GetValue<string>() == "docker.io/library/caddy:2")!;
        JsonNode appRow = table.Single(row => row!["RepoTags"]![0]!.GetValue<string>() == "registry.example.com/entkube:1.4.0")!;

        // Caddy is built for two kinds of machine. Only the arm64 one is in the archive: its
        // settings and its layer are the second pair the registry was given.

        Assert.Equal($"blobs/sha256/{Hex(caddy.BlobDigests[2])}", caddyRow["Config"]!.GetValue<string>());
        Assert.Equal($"blobs/sha256/{Hex(caddy.BlobDigests[3])}", caddyRow["Layers"]![0]!.GetValue<string>());
        Assert.DoesNotContain($"blobs/sha256/{Hex(caddy.BlobDigests[0])}", entries.Keys);
        Assert.DoesNotContain($"blobs/sha256/{Hex(caddy.BlobDigests[1])}", entries.Keys);

        // The app's layers are listed in the order they stack.

        Assert.Equal($"blobs/sha256/{Hex(app.BlobDigests[0])}", appRow["Config"]!.GetValue<string>());
        Assert.Equal(
            [$"blobs/sha256/{Hex(app.BlobDigests[1])}", $"blobs/sha256/{Hex(app.BlobDigests[2])}"],
            appRow["Layers"]!.AsArray().Select(layer => layer!.GetValue<string>()));
        Assert.Equal("app-layer-2", Encoding.UTF8.GetString(entries[$"blobs/sha256/{Hex(app.BlobDigests[2])}"]));

        // The second table of contents points at each image's own description, by name.

        Assert.Contains("oci-layout", entries.Keys);
        JsonArray listed = JsonNode.Parse(entries["index.json"])!["manifests"]!.AsArray();
        JsonNode caddyEntry = listed.Single(entry =>
            entry!["annotations"]!["io.containerd.image.name"]!.GetValue<string>() == "docker.io/library/caddy:2")!;

        Assert.Equal(caddy.ChildDigests[1], caddyEntry["digest"]!.GetValue<string>());
        Assert.Equal("2", caddyEntry["annotations"]!["org.opencontainers.image.ref.name"]!.GetValue<string>());
        Assert.Contains($"blobs/sha256/{Hex(caddy.ChildDigests[1])}", entries.Keys);
        Assert.Contains($"blobs/sha256/{Hex(app.ManifestDigest)}", entries.Keys);
    }

    [Fact]
    public async Task An_image_that_was_not_saved_for_this_kind_of_machine_is_refused_by_name()
    {
        _net.At("registry-1.docker.io").AddMultiPlatformImage("library/caddy", "2", "linux/amd64");
        await SaveAsync("caddy:2");

        string archive = Path.Combine(_dir, "images.tar");

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new ImageBundle(_bundle).WriteDockerArchive(archive, [ImageReference.Parse("caddy:2")], "linux/arm64"));

        Assert.Contains("docker.io/library/caddy:2", refused.Message);
        Assert.Contains("linux/arm64", refused.Message);
        Assert.Contains("linux/amd64", refused.Message);
        Assert.False(File.Exists(archive));
    }

    [Fact]
    public async Task A_folder_says_which_images_it_holds()
    {
        _net.At("registry-1.docker.io").AddImage("library/caddy", "2", "config", "layer");
        await SaveAsync("caddy:2");

        Assert.Equal(["docker.io/library/caddy:2"], new ImageBundle(_bundle).Listed());

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new ImageBundle(Path.Combine(_dir, "not-a-bundle")).Listed());

        Assert.Contains("images save", refused.Message);
    }

    // ── The install itself ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A server whose Docker answers from a script. It remembers every command it was given, and
    /// which images it has been told it holds.
    /// </summary>
    private sealed class FakeHost : IExecutor
    {
        public List<string> Calls { get; } = [];

        public List<string> Written { get; } = [];

        public HashSet<string> ImagesPresent { get; } = [];

        /// <summary>Whether the archive was really on disk at the moment Docker was asked to load it.</summary>
        public bool? ArchiveExistedWhenLoaded { get; private set; }

        public string? LoadedArchive { get; private set; }

        public bool FailLoad { get; set; }

        public string Target => "test-host";

        public bool IsLocal { get; init; } = true;

        public bool ElevationInUse => false;

        public ExecResult Run(
            string file, IReadOnlyList<string> args, TimeSpan? timeout = null, Action<string>? onLine = null)
        {
            string command = string.Join(' ', [file, .. args]);
            Calls.Add(command);

            if (command.StartsWith("docker version --format {{.Server.Os}}", StringComparison.Ordinal))
            {
                return new ExecResult(0, "linux/amd64\n", string.Empty);
            }

            if (command.StartsWith("docker version", StringComparison.Ordinal))
            {
                return new ExecResult(0, "29.1.0\n", string.Empty);
            }

            if (command == "docker compose version --short")
            {
                return new ExecResult(0, "2.40.0\n", string.Empty);
            }

            if (command.StartsWith("docker image inspect", StringComparison.Ordinal))
            {
                return ImagesPresent.Contains(args[^1])
                    ? new ExecResult(0, "sha256:abc\n", string.Empty)
                    : new ExecResult(1, string.Empty, "No such image");
            }

            if (command.StartsWith("docker load", StringComparison.Ordinal))
            {
                LoadedArchive = args[^1];
                ArchiveExistedWhenLoaded = File.Exists(args[^1]);

                return FailLoad
                    ? new ExecResult(1, string.Empty, "archive is damaged")
                    : new ExecResult(0, "Loaded image\n", string.Empty);
            }

            return new ExecResult(0, string.Empty, string.Empty);
        }

        public ExecResult RunUnelevated(string file, IReadOnlyList<string> args, TimeSpan? timeout = null) =>
            Run(file, args, timeout);

        public void WriteFile(string path, string content, bool secret = false) => Written.Add(path);

        public string? ReadFile(string path) => null;

        public bool FileExists(string path) => false;

        public void EnsureWritableDirectory(string path)
        {
            Calls.Add($"make directory {path}");
            Directory.CreateDirectory(path);
        }

        public bool IsPortFree(int port) => true;

        public int? ProbeHttp(string url) => 200;

        public void Dispose() { }
    }

    private sealed class Log : IInstallLog
    {
        public List<string> Lines { get; } = [];

        public void Step(string label, string outcome) => Lines.Add($"{label}: {outcome}");

        public void Warn(string message) => Lines.Add(message);

        public void Detail(string message) => Lines.Add(message);
    }

    private (InstallRunner Runner, Log Log) RunnerOn(FakeHost host, Answers answers)
    {
        Log log = new();
        InstallRunner runner = new(host, log);
        runner.CheckHost(answers.Directory);

        return (runner, log);
    }

    private async Task<Answers> SmallestFromBundleAsync()
    {
        _net.At("registry.example.com").AddImage("entkube", "1.4.0", "app-config", "app-layer");
        await SaveAsync("registry.example.com/entkube:1.4.0");

        Answers answers = Smallest();
        answers.ImageSource = ImageSource.Bundle;
        answers.ImageBundlePath = _bundle;

        return answers;
    }

    [Fact]
    public void An_ordinary_install_still_pulls_its_images()
    {
        FakeHost host = new();
        Answers answers = Smallest();
        (InstallRunner runner, _) = RunnerOn(host, answers);

        Assert.True(runner.Apply(answers, new EnvFile()));

        Assert.Contains(host.Calls, call => call.StartsWith("docker compose pull", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("docker load", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_a_folder_of_images_the_install_loads_them_and_pulls_nothing()
    {
        FakeHost host = new();
        Answers answers = await SmallestFromBundleAsync();
        (InstallRunner runner, _) = RunnerOn(host, answers);

        Assert.True(runner.Apply(answers, new EnvFile()));

        // Docker was handed a real archive, and never asked to fetch anything.

        Assert.True(host.ArchiveExistedWhenLoaded);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("docker compose pull", StringComparison.Ordinal));
        Assert.Contains(host.Calls, call => call.StartsWith("docker compose up", StringComparison.Ordinal));

        // The archive was only a means of handing the images over. It is not left behind, taking
        // up the room of every image a second time.

        Assert.False(File.Exists(host.LoadedArchive));

        // And the loading comes before the starting.

        Assert.True(
            host.Calls.FindIndex(call => call.StartsWith("docker load", StringComparison.Ordinal))
            < host.Calls.FindIndex(call => call.StartsWith("docker compose up", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_image_that_is_neither_in_the_folder_nor_on_the_server_stops_the_install_before_anything_is_written()
    {
        FakeHost host = new();
        Answers answers = await SmallestFromBundleAsync();

        // The site switches on HTTPS, which needs Caddy — and nobody saved Caddy.
        answers.Exposure = Exposure.PublicTls;
        answers.Domain = "entkube.example.com";
        answers.AcmeEmail = "ops@example.com";

        (InstallRunner runner, _) = RunnerOn(host, answers);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => runner.Apply(answers, new EnvFile()));

        Assert.Contains("docker.io/library/caddy:2", refused.Message);
        Assert.DoesNotContain("registry.example.com/entkube:1.4.0", refused.Message);
        Assert.Contains("images save --installer", refused.Message);
        Assert.Empty(host.Written);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("docker load", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_image_the_server_already_has_need_not_be_in_the_folder()
    {
        FakeHost host = new();
        host.ImagesPresent.Add("docker.io/library/caddy:2");

        Answers answers = await SmallestFromBundleAsync();
        answers.Exposure = Exposure.PublicTls;
        answers.Domain = "entkube.example.com";
        answers.AcmeEmail = "ops@example.com";

        (InstallRunner runner, _) = RunnerOn(host, answers);

        Assert.True(runner.Apply(answers, new EnvFile()));
    }

    [Fact]
    public void Running_again_without_the_folder_uses_what_was_loaded_and_still_does_not_pull()
    {
        FakeHost host = new();
        host.ImagesPresent.Add("registry.example.com/entkube:1.4.0");

        Answers answers = Smallest();
        answers.ImageSource = ImageSource.Bundle;

        (InstallRunner runner, _) = RunnerOn(host, answers);

        Assert.True(runner.Apply(answers, new EnvFile()));

        Assert.DoesNotContain(host.Calls, call => call.StartsWith("docker compose pull", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("docker load", StringComparison.Ordinal));
        Assert.Contains(host.Calls, call => call.StartsWith("docker compose up", StringComparison.Ordinal));
    }

    [Fact]
    public void Running_again_for_a_version_that_was_never_loaded_is_refused_before_anything_is_written()
    {
        FakeHost host = new();
        host.ImagesPresent.Add("registry.example.com/entkube:1.4.0");

        Answers answers = Smallest();
        answers.ImageSource = ImageSource.Bundle;
        answers.ImageTag = "1.5.0";

        (InstallRunner runner, _) = RunnerOn(host, answers);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => runner.Apply(answers, new EnvFile()));

        Assert.Contains("registry.example.com/entkube:1.5.0", refused.Message);
        Assert.Contains("--image-bundle", refused.Message);
        Assert.Empty(host.Written);
    }

    [Fact]
    public async Task A_folder_on_this_machine_cannot_feed_a_server_somewhere_else()
    {
        // The folder is read from the machine the installer runs on, and Docker loads from its
        // own disk. Across an SSH connection those are two different machines.

        FakeHost host = new() { IsLocal = false };
        Answers answers = await SmallestFromBundleAsync();
        (InstallRunner runner, _) = RunnerOn(host, answers);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => runner.Apply(answers, new EnvFile()));

        Assert.Contains("on the server itself", refused.Message);
        Assert.Empty(host.Written);
    }

    [Fact]
    public async Task When_docker_cannot_load_the_archive_the_install_stops_and_cleans_up()
    {
        FakeHost host = new() { FailLoad = true };
        Answers answers = await SmallestFromBundleAsync();
        (InstallRunner runner, Log log) = RunnerOn(host, answers);

        Assert.False(runner.Apply(answers, new EnvFile()));

        Assert.Contains(log.Lines, line => line.Contains("archive is damaged"));
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("docker compose up", StringComparison.Ordinal));
        Assert.False(File.Exists(host.LoadedArchive));
    }

    [Fact]
    public async Task A_dry_run_asks_docker_nothing_about_images()
    {
        // A dry run only renders files, and is allowed on a machine with no Docker at all.

        FakeHost host = new();
        Answers answers = await SmallestFromBundleAsync();
        InstallRunner runner = new(host, new Log());

        Assert.True(runner.Apply(answers, new EnvFile(), skipStart: true));
        Assert.Empty(host.Calls);
    }

    // ── Remembering the choice ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Where_the_images_come_from_is_written_down()
    {
        Answers answers = Smallest();
        answers.ImageSource = ImageSource.Bundle;

        EnvFile env = new();
        new Renderer(answers).Files(env);
        Assert.Equal("bundle", env.Get("IMAGE_SOURCE"));

        answers.ImageSource = ImageSource.Registry;
        new Renderer(answers).Files(env);
        Assert.Equal("registry", env.Get("IMAGE_SOURCE"));
    }

    private Answers Wizarded(EnvFile existing, params string[] flags) =>
        new Wizard(new Prompt(interactive: false), existing, Options.Parse(
            ["--non-interactive", "--expose", "local", "--database", "sqlite", .. flags]))
            .Run(_dir, isUpgrade: false);

    [Fact]
    public void Naming_a_folder_of_images_is_enough_to_install_from_it()
    {
        Answers answers = Wizarded(new EnvFile(), "--image-bundle", _bundle);

        Assert.Equal(ImageSource.Bundle, answers.ImageSource);
        Assert.Equal(Path.GetFullPath(_bundle), answers.ImageBundlePath);
    }

    [Fact]
    public void An_install_is_from_the_registry_unless_told_otherwise()
    {
        Answers answers = Wizarded(new EnvFile());

        Assert.Equal(ImageSource.Registry, answers.ImageSource);
        Assert.Null(answers.ImageBundlePath);
    }

    [Fact]
    public void A_site_that_installed_from_a_folder_stays_that_way_on_a_later_run()
    {
        EnvFile existing = new();
        existing.Set("IMAGE_SOURCE", "bundle");

        Assert.Equal(ImageSource.Bundle, Wizarded(existing).ImageSource);

        // Until it is told, in so many words, that it can reach a registry again.
        Assert.Equal(ImageSource.Registry, Wizarded(existing, "--image-source", "registry").ImageSource);
    }

    [Fact]
    public void Contradictory_or_unknown_image_sources_are_refused()
    {
        Assert.Throws<InstallAbortedException>(() => Options.Parse(["--image-source", "floppy"]));

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => Wizarded(new EnvFile(), "--image-source", "registry", "--image-bundle", _bundle));

        Assert.Contains("--image-bundle", refused.Message);
    }

    // ── Saving them ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Saving_for_the_installer_needs_no_list_of_its_own()
    {
        ImageCommand save = ImageCommand.Parse(
            ["save", "--installer", "--registry", "registry.example.com", "--image-tag", "1.4.0", "--output", "bundle"]);

        List<string> images = save.ImagesToSave(listText: null).Select(image => image.Name).ToList();

        Assert.Contains("registry.example.com/entkube:1.4.0", images);
        Assert.Contains("docker.io/library/caddy:2", images);
        Assert.Contains(ImageReference.Parse(Renderer.ImageCacheImage).Name, images);
    }

    [Fact]
    public void Saving_for_the_installer_defaults_to_the_published_image()
    {
        ImageCommand save = ImageCommand.Parse(["save", "--installer", "--output", "bundle"]);

        Assert.Contains(
            "entit.azurecr.io/entkube:latest",
            save.ImagesToSave(listText: null).Select(image => image.Name));
    }

    [Fact]
    public void The_installers_images_and_a_list_of_cluster_images_go_into_one_folder()
    {
        ImageCommand save = ImageCommand.Parse(
            ["save", "--installer", "--images", "list.txt", "--output", "bundle"]);

        List<string> images = save.ImagesToSave(listText: "nginx:1.27\ncaddy:2\n").Select(image => image.Name).ToList();

        Assert.Contains("docker.io/library/nginx:1.27", images);
        Assert.Contains("entit.azurecr.io/entkube:latest", images);

        // Caddy is on both lists, and is one image.
        Assert.Single(images, name => name == "docker.io/library/caddy:2");
    }

    [Fact]
    public void A_save_with_neither_a_list_nor_the_installer_has_nothing_to_save()
    {
        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => ImageCommand.Parse(["save", "--output", "bundle"]));

        Assert.Contains("--images", refused.Message);
        Assert.Contains("--installer", refused.Message);
    }
}
