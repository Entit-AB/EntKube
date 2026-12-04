using EntKube.Installer;
using EntKube.Installer.Gui.ViewModels;

namespace EntKube.Web.Tests;

/// <summary>
/// Covers the object storage the installer can run on the same host for telemetry.
///
/// That used to be MinIO. Its publisher then withdrew the images, so a new install that chose it
/// failed at the pull, with nothing wrong on the operator's side. SeaweedFS does the job now.
///
/// Two kinds of server have to be looked after:
///
///   A new install gets SeaweedFS, and cannot be given MinIO — offering something that cannot be
///   fetched is how the fault was met in the first place.
///
///   A server that already runs MinIO has the image on its disk and its telemetry inside it.
///   Nothing about that server changes unless its operator chooses otherwise.
/// </summary>
public class InstallerObjectStorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "entkube-installer-tests", Guid.NewGuid().ToString("N"));

    public InstallerObjectStorageTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private static Answers WithSeaweedFs() => new()
    {
        Directory = "/opt/entkube",
        Exposure = Exposure.PublicTls,
        Domain = "entkube.example.com",
        AcmeEmail = "ops@example.com",
        VaultRootKey = "key",
        PostgresPassword = "pg",
        TelemetryStorage = TelemetryStorage.BundledSeaweedFs,
        S3Bucket = "entkube-telemetry",
        ObjectStoreAccessKey = "entkube",
        ObjectStoreSecretKey = "the-secret",
    };

    private Answers Wizarded(EnvFile existing, params string[] flags) =>
        new Wizard(new Prompt(interactive: false), existing, Options.Parse(
            ["--non-interactive", "--domain", "entkube.example.com", "--acme-email", "ops@example.com",
             "--database", "sqlite", .. flags]))
            .Run(Path.Combine(_dir, "install"), isUpgrade: false);

    // ── What gets installed ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Bundled_object_storage_is_one_SeaweedFS_service_with_its_bucket_made_for_it()
    {
        Answers answers = WithSeaweedFs();
        string compose = new Renderer(answers).RenderCompose();

        // One image does both jobs: serving, and making the bucket once.
        Assert.Contains($"image: {InstallerImages.SeaweedFs}", compose);
        Assert.Contains("  seaweedfs:", compose);
        Assert.Contains("  seaweedfs-init:", compose);
        Assert.Contains("s3.bucket.create", compose);
        Assert.Contains("seaweedfs-data:", compose);
        Assert.DoesNotContain("minio", compose, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(["entkube", "postgres", "caddy", "seaweedfs", "seaweedfs-init"], answers.Services);
    }

    [Fact]
    public void The_app_is_pointed_at_it_with_the_same_key_it_was_started_with()
    {
        string compose = new Renderer(WithSeaweedFs()).RenderCompose();

        // The storage takes its one key from these two; the app signs with the same two. Neither
        // is written into the compose file itself.
        Assert.Contains("AWS_ACCESS_KEY_ID: \"${OBJECT_STORE_ACCESS_KEY}\"", compose);
        Assert.Contains("AWS_SECRET_ACCESS_KEY: \"${OBJECT_STORE_SECRET_KEY}\"", compose);
        Assert.Contains("Telemetry__ObjectStorage__Endpoint: \"http://seaweedfs:8333\"", compose);
        Assert.Contains("Telemetry__ObjectStorage__AccessKey: \"${OBJECT_STORE_ACCESS_KEY}\"", compose);
        Assert.Contains("Telemetry__ObjectStorage__SecretKey: \"${OBJECT_STORE_SECRET_KEY}\"", compose);
        Assert.Contains("Telemetry__ObjectStorage__ForcePathStyle: \"true\"", compose);
        Assert.DoesNotContain("the-secret", compose);
    }

    [Fact]
    public void Nothing_but_the_app_can_reach_it()
    {
        // Only the S3 door asks for a key. The other doors SeaweedFS opens — its master, its filer —
        // do not, so none of them may be published on the host.
        string compose = new Renderer(WithSeaweedFs()).RenderCompose();
        int from = compose.IndexOf("  seaweedfs:", StringComparison.Ordinal);
        int to = compose.IndexOf("  entkube:", from, StringComparison.Ordinal);

        Assert.DoesNotContain("ports:", compose[from..to]);
    }

    [Fact]
    public void Its_key_is_recorded_and_survives_a_round_trip_through_another_choice()
    {
        // The key is baked into nothing, but the app and the storage must always agree on it, and
        // an operator who tries local disk for a week and comes back should find the same one.
        EnvFile env = new();
        _ = new Renderer(WithSeaweedFs()).Files(env);

        Assert.Equal("seaweedfs", env.Get("TELEMETRY_STORAGE"));
        Assert.Equal("the-secret", env.Get("OBJECT_STORE_SECRET_KEY"));

        Answers disk = WithSeaweedFs();
        disk.TelemetryStorage = TelemetryStorage.LocalDisk;
        _ = new Renderer(disk).Files(env);

        Assert.Equal("disk", env.Get("TELEMETRY_STORAGE"));
        Assert.Equal("the-secret", env.Get("OBJECT_STORE_SECRET_KEY"));
    }

    // ── What has to be carried to a site with no internet ───────────────────────────────────────

    [Fact]
    public void The_image_is_among_those_saved_for_a_site_with_no_internet()
    {
        List<string> saved = InstallerImages.Everything("registry.example.com", "1.4.0")
            .Select(image => image.Name).ToList();

        Assert.Contains(saved, name => name.Contains("seaweedfs", StringComparison.Ordinal));
        Assert.Contains(InstallerImages.For(WithSeaweedFs()), image => image.Name.Contains("seaweedfs", StringComparison.Ordinal));
        Assert.Single(InstallerImages.For(WithSeaweedFs()), image => image.Name.Contains("seaweedfs", StringComparison.Ordinal));
    }

    // ── Choosing it ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Asking_for_bundled_storage_gets_SeaweedFS_and_a_generated_key()
    {
        Answers answers = Wizarded(new EnvFile(), "--telemetry-storage", "seaweedfs");

        Assert.Equal(TelemetryStorage.BundledSeaweedFs, answers.TelemetryStorage);
        Assert.Equal("entkube-telemetry", answers.S3Bucket);
        Assert.Equal("entkube", answers.ObjectStoreAccessKey);
        Assert.True(answers.ObjectStoreSecretKey!.Length >= 16);
    }

    [Fact]
    public void A_later_run_keeps_the_key_it_finds()
    {
        EnvFile existing = new();
        existing.Set("TELEMETRY_STORAGE", "seaweedfs");
        existing.Set("OBJECT_STORE_ACCESS_KEY", "entkube");
        existing.Set("OBJECT_STORE_SECRET_KEY", "already-in-use");

        Answers answers = Wizarded(existing);

        Assert.Equal(TelemetryStorage.BundledSeaweedFs, answers.TelemetryStorage);
        Assert.Equal("already-in-use", answers.ObjectStoreSecretKey);
    }

    [Fact]
    public void A_new_install_cannot_be_given_MinIO()
    {
        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => Wizarded(new EnvFile(), "--telemetry-storage", "minio"));

        Assert.Contains("no longer published", refused.Message);
        Assert.Contains("seaweedfs", refused.Message);
    }

    [Fact]
    public void A_server_that_already_runs_MinIO_keeps_it()
    {
        EnvFile existing = new();
        existing.Set("TELEMETRY_STORAGE", "minio");
        existing.Set("MINIO_ROOT_USER", "entkube");
        existing.Set("MINIO_ROOT_PASSWORD", "baked-into-the-volume");

        Answers answers = Wizarded(existing);

        Assert.Equal(TelemetryStorage.BundledMinio, answers.TelemetryStorage);
        Assert.Equal("baked-into-the-volume", answers.MinioPassword);
        Assert.Contains("minio", answers.Services);
    }

    // ── The window ───────────────────────────────────────────────────────────────────────────────

    private static ConfigurationViewModel Form(EnvFile existing, bool isUpgrade)
    {
        ConfigurationViewModel vm = new();
        vm.SeedFrom(existing, isUpgrade);
        vm.Domain = "entkube.example.com";
        vm.AcmeEmail = "ops@example.com";

        return vm;
    }

    [Fact]
    public void The_window_offers_SeaweedFS_and_hands_on_a_key_that_does_not_change()
    {
        ConfigurationViewModel vm = Form(new EnvFile(), isUpgrade: false);
        vm.IsBundledSeaweedFs = true;

        Assert.True(vm.IsValid);

        Answers answers = vm.ToAnswers("/opt/entkube", false);

        Assert.Equal(TelemetryStorage.BundledSeaweedFs, answers.TelemetryStorage);
        Assert.False(string.IsNullOrEmpty(answers.ObjectStoreSecretKey));
        Assert.Equal(answers.ObjectStoreSecretKey, vm.ToAnswers("/opt/entkube", false).ObjectStoreSecretKey);
        Assert.Contains(InstallerImages.SeaweedFs, new Renderer(answers).RenderCompose());
    }

    [Fact]
    public void The_window_offers_MinIO_only_to_a_server_that_already_runs_it()
    {
        Assert.False(Form(new EnvFile(), isUpgrade: false).CanKeepMinio);

        EnvFile existing = new();
        existing.Set("TELEMETRY_STORAGE", "minio");

        ConfigurationViewModel running = Form(existing, isUpgrade: true);

        Assert.True(running.CanKeepMinio);
        Assert.True(running.IsBundledMinio);
        Assert.True(running.IsValid);
    }

    [Fact]
    public void The_window_will_not_install_MinIO_where_there_is_none()
    {
        ConfigurationViewModel vm = Form(new EnvFile(), isUpgrade: false);
        vm.TelemetryStorage = "minio";

        Assert.False(vm.IsValid);
        Assert.Contains("MinIO", vm.ValidationMessage!);
    }
}
