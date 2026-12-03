using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EntKube.Installer;
using EntKube.Installer.Gui.Services;
using EntKube.Installer.Gui.ViewModels;

namespace EntKube.Web.Tests;

/// <summary>
/// The GUI's own logic, which is almost entirely the mapping from a form to an
/// <see cref="Answers"/>.
///
/// That mapping is the whole reason a GUI install and a console install produce the same deployment:
/// everything past it is shared code. A defect here would not show up as a broken window — it would
/// show up as a server configured slightly differently from the one the console installer builds,
/// which is far harder to notice.
///
/// Nothing here constructs an Avalonia control, so no UI thread or application instance is needed.
/// </summary>
public class InstallerGuiTests
{
    private static ConfigurationViewModel Seeded(EnvFile existing, bool isUpgrade = true)
    {
        ConfigurationViewModel vm = new();
        vm.SeedFrom(existing, isUpgrade);
        return vm;
    }

    // ── The values that must never be regenerated ────────────────────────────────────────────────

    [Fact]
    public void An_existing_vault_key_is_carried_through_untouched()
    {
        // The same rule the console installer follows, and for the same reason: a new key does not
        // fail loudly — the app starts and every stored secret decrypts to nothing.
        EnvFile existing = new();
        existing.Set("VAULT__ROOTKEY", "an-existing-key");
        existing.Set("POSTGRES_PASSWORD", "an-existing-password");
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("ACME_EMAIL", "ops@example.com");

        Answers answers = Seeded(existing).ToAnswers("/opt/entkube", isUpgrade: true);

        Assert.Equal("an-existing-key", answers.VaultRootKey);
        Assert.Equal("an-existing-password", answers.PostgresPassword);
    }

    [Fact]
    public void An_image_cache_set_up_from_the_console_survives_a_run_from_the_window()
    {
        // The form starts from what is installed. Without this, opening an install that has a
        // cache and pressing Install would quietly remove the registry every cluster pulls from.
        EnvFile existing = new();
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("ACME_EMAIL", "ops@example.com");
        existing.Set("IMAGE_CACHE", "offline");
        existing.Set("IMAGE_CACHE_DOMAIN", "images.example.com");
        existing.Set("IMAGE_CACHE_PULL_PASSWORD", "already-handed-out");
        existing.Set("IMAGE_CACHE_PUSH_PASSWORD", "already-in-a-pipeline");

        Answers answers = Seeded(existing).ToAnswers("/opt/entkube", isUpgrade: true);

        Assert.Equal(ImageCache.Offline, answers.ImageCache);
        Assert.Equal("images.example.com", answers.ImageCacheDomain);
        Assert.Equal("already-handed-out", answers.ImageCachePullPassword);
        Assert.Equal("already-in-a-pipeline", answers.ImageCachePushPassword);
    }

    [Fact]
    public void A_fresh_install_generates_a_valid_vault_key()
    {
        Answers answers = Seeded(new EnvFile(), isUpgrade: false).ToAnswers("/opt/entkube", false);

        Assert.Equal(32, Convert.FromBase64String(answers.VaultRootKey).Length);
    }

    [Fact]
    public void The_placeholder_key_from_the_sample_env_is_replaced()
    {
        EnvFile existing = new();
        existing.Set("VAULT__ROOTKEY", "REPLACE_WITH_BASE64_32_BYTE_KEY");

        Answers answers = Seeded(existing).ToAnswers("/opt/entkube", true);

        Assert.NotEqual("REPLACE_WITH_BASE64_32_BYTE_KEY", answers.VaultRootKey);
        Assert.Equal(32, Convert.FromBase64String(answers.VaultRootKey).Length);
    }

    // ── Structural modes are read, not inferred ──────────────────────────────────────────────────

    [Theory]
    [InlineData("bundled", Database.Bundled)]
    [InlineData("external", Database.ExternalPostgres)]
    [InlineData("sqlite", Database.Sqlite)]
    public void The_database_mode_is_read_back_from_what_the_last_run_recorded(string mode, Database expected)
    {
        // DATABASE_MODE, not the connection string: a bundled install writes one that looks exactly
        // like an external install's, and inferring from it once made a re-run drop the postgres
        // service and point the app at a host that no longer existed.
        EnvFile existing = new();
        existing.Set("DATABASE_MODE", mode);
        existing.Set("DATABASE_CONNECTION", "Host=postgres;Port=5432;Database=entkube;Username=entkube;Password=x");
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("ACME_EMAIL", "ops@example.com");

        Assert.Equal(expected, Seeded(existing).ToAnswers("/opt/entkube", true).Database);
    }

    [Fact]
    public void A_local_port_deployment_is_remembered_as_one()
    {
        EnvFile existing = new();
        existing.Set("EXPOSE_MODE", "local");
        existing.Set("LOCAL_PORT", "9000");

        Answers answers = Seeded(existing).ToAnswers("/opt/entkube", true);

        Assert.Equal(Exposure.LocalPort, answers.Exposure);
        Assert.Equal(9000, answers.LocalPort);
        Assert.Equal("http://localhost:9000", answers.PublicUrl);
    }

    [Fact]
    public void A_fresh_install_defaults_to_the_production_shape()
    {
        // Defaulting to the untrusted one would quietly stand up a plaintext deployment for someone
        // who accepted the defaults.
        Assert.True(Seeded(new EnvFile(), isUpgrade: false).PublicTls);
    }

    // ── Validation ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_public_deployment_will_not_proceed_without_a_domain_and_an_email()
    {
        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);

        Assert.False(vm.IsValid);
        Assert.Contains("domain", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);

        vm.Domain = "entkube.example.com";
        Assert.Contains("email", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);

        vm.AcmeEmail = "ops@example.com";
        Assert.True(vm.IsValid);
    }

    [Theory]
    [InlineData("not a hostname")]
    [InlineData("https://entkube.example.com")]
    [InlineData("localhost")]
    public void An_implausible_domain_is_rejected_before_a_certificate_is_ever_ordered(string domain)
    {
        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);
        vm.Domain = domain;
        vm.AcmeEmail = "ops@example.com";

        Assert.False(vm.IsValid);
    }

    [Fact]
    public void An_external_database_will_not_proceed_without_a_connection_string()
    {
        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);
        vm.Domain = "entkube.example.com";
        vm.AcmeEmail = "ops@example.com";
        vm.IsExternalDatabase = true;

        Assert.False(vm.IsValid);

        vm.ConnectionString = "Host=db.example.com;Database=entkube;Username=u;Password=p";
        Assert.True(vm.IsValid);
    }

    [Fact]
    public void Selecting_one_radio_option_deselects_the_others()
    {
        // The radio buttons bind two-way to these, so a setter that failed to notify the siblings
        // would leave two options visibly selected at once.
        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);

        vm.IsSqlite = true;

        Assert.True(vm.IsSqlite);
        Assert.False(vm.IsBundledDatabase);
        Assert.False(vm.IsExternalDatabase);
    }

    // ── Round trip ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_form_produces_the_same_deployment_the_console_installer_would()
    {
        // The point of the whole exercise: what the GUI hands to the shared renderer is an Answers
        // like any other, so the generated compose file is identical.
        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);
        vm.Domain = "entkube.example.com";
        vm.AcmeEmail = "ops@example.com";
        vm.IsBundledSeaweedFs = true;
        vm.SeedAdminEmail = "ops@example.com";

        Answers answers = vm.ToAnswers("/opt/entkube", false);
        string compose = new Renderer(answers).RenderCompose();

        Assert.Contains("postgres:17", compose);
        Assert.Contains(InstallerImages.SeaweedFs, compose);
        Assert.Contains("caddy:2", compose);
        Assert.Contains("Seed__AdminEmail", compose);
        Assert.Equal("https://entkube.example.com", answers.PublicUrl);
    }

    // ── The site's own certificate ───────────────────────────────────────────────────────────────
    //
    // The window runs on an operator's desk and installs onto a server somewhere else. The
    // certificate files are on the desk. So the form reads them here and hands their contents on,
    // and everything the console installer would have refused, the form refuses before the
    // Install button can be pressed.

    private static readonly string Scratch = Path.Combine(
        Path.GetTempPath(), "entkube-installer-gui-tests", Guid.NewGuid().ToString("N"));

    private static string FileWith(string name, string content)
    {
        Directory.CreateDirectory(Scratch);
        string path = Path.Combine(Scratch, Guid.NewGuid().ToString("N") + "-" + name);
        File.WriteAllText(path, content);

        return path;
    }

    /// <summary>A certificate that vouches for itself, for these names, with its key.</summary>
    private static (string Cert, string Key) CertificateFor(params string[] names)
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new($"CN={names[0]}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder alternatives = new();

        foreach (string name in names)
        {
            alternatives.AddDnsName(name);
        }

        request.CertificateExtensions.Add(alternatives.Build());

        using X509Certificate2 issued = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));

        return (issued.ExportCertificatePem() + "\n", key.ExportPkcs8PrivateKeyPem() + "\n");
    }

    private static ConfigurationViewModel FreshWithOwnCertificate(params string[] names)
    {
        (string cert, string key) = CertificateFor(names);

        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);
        vm.Domain = "entkube.example.com";
        vm.IsOwnCertificate = true;
        vm.CertificateFile = FileWith("site.crt", cert);
        vm.CertificateKeyFile = FileWith("site.key", key);

        return vm;
    }

    [Fact]
    public void A_certificate_chosen_in_the_window_is_handed_on_as_the_console_would_hand_it()
    {
        ConfigurationViewModel vm = FreshWithOwnCertificate("entkube.example.com");

        Assert.Null(vm.ValidationMessage);

        Answers answers = vm.ToAnswers("/opt/entkube", isUpgrade: false);

        Assert.Equal(Certificate.Provided, answers.Certificate);
        Assert.Equal(File.ReadAllText(vm.CertificateFile), answers.CertificatePem);
        Assert.Equal(File.ReadAllText(vm.CertificateKeyFile), answers.CertificateKeyPem);

        // No Let's Encrypt account is asked for, and none is recorded.
        Assert.Null(answers.AcmeEmail);

        // This certificate vouches for itself, so it is its own authority — the same reading the
        // console installer makes of a file that needs no second one.
        Assert.Equal(answers.CertificatePem!.Trim(), answers.CertificateAuthorityPem!.Trim());
    }

    [Fact]
    public void A_first_install_with_its_own_certificate_needs_both_files()
    {
        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);
        vm.Domain = "entkube.example.com";
        vm.IsOwnCertificate = true;

        Assert.Contains("certificate file", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);

        vm.CertificateFile = FileWith("site.crt", CertificateFor("entkube.example.com").Cert);

        Assert.Contains("key", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);

        vm.CertificateFile = Path.Combine(Scratch, "nowhere.crt");

        Assert.Contains("nowhere.crt", vm.ValidationMessage!);
    }

    [Fact]
    public void A_key_that_belongs_to_another_certificate_is_refused_in_the_form()
    {
        ConfigurationViewModel vm = FreshWithOwnCertificate("entkube.example.com");
        vm.CertificateKeyFile = FileWith("other.key", CertificateFor("entkube.example.com").Key);

        Assert.False(vm.IsValid);
        Assert.Contains("key", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_certificate_that_leaves_out_the_image_cache_is_refused_in_the_form()
    {
        // One certificate answers for every hostname. Choosing a cache adds a hostname, and a
        // certificate that was fine a moment ago no longer is.
        ConfigurationViewModel vm = FreshWithOwnCertificate("entkube.example.com");
        Assert.True(vm.IsValid);

        vm.IsPullThroughCache = true;
        vm.ImageCacheDomain = "images.example.com";

        Assert.False(vm.IsValid);
        Assert.Contains("images.example.com", vm.ValidationMessage!);
    }

    [Fact]
    public void An_authority_that_did_not_issue_the_certificate_is_refused_in_the_form()
    {
        ConfigurationViewModel vm = FreshWithOwnCertificate("entkube.example.com");
        vm.CertificateAuthorityFile = FileWith("stranger.crt", CertificateFor("Someone Else").Cert);

        Assert.False(vm.IsValid);
        Assert.Contains("authority", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_installed_certificate_is_kept_when_no_new_files_are_named()
    {
        EnvFile existing = new();
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("TLS_MODE", "provided");
        existing.Set("TLS_CA_FINGERPRINT", "abc123");

        ConfigurationViewModel vm = Seeded(existing);

        Assert.True(vm.IsOwnCertificate);
        Assert.True(vm.IsValid);

        Answers answers = vm.ToAnswers("/opt/entkube", isUpgrade: true);

        Assert.Equal(Certificate.Provided, answers.Certificate);
        Assert.Null(answers.CertificatePem);
        Assert.True(answers.CertificateAuthorityInstalled);
    }

    [Fact]
    public void Moving_back_to_Lets_Encrypt_is_a_choice_and_asks_for_its_email()
    {
        EnvFile existing = new();
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("TLS_MODE", "provided");

        ConfigurationViewModel vm = Seeded(existing);
        vm.IsLetsEncrypt = true;

        Assert.False(vm.IsOwnCertificate);
        Assert.Contains("email", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);

        vm.AcmeEmail = "ops@example.com";

        Assert.Equal(Certificate.LetsEncrypt, vm.ToAnswers("/opt/entkube", isUpgrade: true).Certificate);
    }

    // ── The image cache ──────────────────────────────────────────────────────────────────────────

    private static ConfigurationViewModel FreshOnLetsEncrypt()
    {
        ConfigurationViewModel vm = Seeded(new EnvFile(), isUpgrade: false);
        vm.Domain = "entkube.example.com";
        vm.AcmeEmail = "ops@example.com";

        return vm;
    }

    [Fact]
    public void An_image_cache_chosen_in_the_window_gets_its_hostname_and_two_passwords()
    {
        ConfigurationViewModel vm = FreshOnLetsEncrypt();
        vm.IsPullThroughCache = true;
        vm.ImageCacheDomain = "images.example.com";

        Assert.Null(vm.ValidationMessage);

        Answers answers = vm.ToAnswers("/opt/entkube", isUpgrade: false);

        Assert.Equal(ImageCache.PullThrough, answers.ImageCache);
        Assert.Equal("images.example.com", answers.ImageCacheDomain);
        Assert.False(string.IsNullOrEmpty(answers.ImageCachePullPassword));
        Assert.False(string.IsNullOrEmpty(answers.ImageCachePushPassword));
        Assert.NotEqual(answers.ImageCachePullPassword, answers.ImageCachePushPassword);

        // Asked twice, the form gives the same passwords: the review and the install must agree.
        Assert.Equal(answers.ImageCachePullPassword, vm.ToAnswers("/opt/entkube", false).ImageCachePullPassword);

        Assert.Contains("image-cache:", new Renderer(answers).RenderCompose());
    }

    [Fact]
    public void An_image_cache_needs_a_hostname_of_its_own()
    {
        ConfigurationViewModel vm = FreshOnLetsEncrypt();
        vm.IsOfflineCache = true;

        Assert.Contains("image cache", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);

        vm.ImageCacheDomain = "ENTKUBE.example.com";

        Assert.Contains("different", vm.ValidationMessage!, StringComparison.OrdinalIgnoreCase);

        vm.ImageCacheDomain = "images.example.com";

        Assert.True(vm.IsValid);
    }

    [Fact]
    public void Turning_the_image_cache_off_takes_it_out_of_the_install()
    {
        EnvFile existing = new();
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("ACME_EMAIL", "ops@example.com");
        existing.Set("IMAGE_CACHE", "pull-through");
        existing.Set("IMAGE_CACHE_DOMAIN", "images.example.com");
        existing.Set("IMAGE_CACHE_PULL_PASSWORD", "p");
        existing.Set("IMAGE_CACHE_PUSH_PASSWORD", "q");

        ConfigurationViewModel vm = Seeded(existing);
        Assert.True(vm.IsPullThroughCache);

        vm.IsNoImageCache = true;

        Assert.False(vm.IsPullThroughCache);
        Assert.Equal(ImageCache.None, vm.ToAnswers("/opt/entkube", true).ImageCache);
    }

    [Fact]
    public void An_image_cache_does_not_follow_the_install_to_a_plain_local_port()
    {
        ConfigurationViewModel vm = FreshOnLetsEncrypt();
        vm.IsPullThroughCache = true;
        vm.ImageCacheDomain = "images.example.com";
        vm.LocalOnly = true;

        Assert.True(vm.IsValid);
        Assert.Equal(ImageCache.None, vm.ToAnswers("/opt/entkube", false).ImageCache);
    }

    // ── Images carried in a folder ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_server_that_was_installed_from_a_folder_is_not_made_to_pull_by_the_window()
    {
        // Such a server has no way out. Pulling would fail, and with it the whole re-run.
        EnvFile existing = new();
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("ACME_EMAIL", "ops@example.com");
        existing.Set("IMAGE_SOURCE", "bundle");

        Answers answers = Seeded(existing).ToAnswers("/opt/entkube", isUpgrade: true);

        Assert.Equal(ImageSource.Bundle, answers.ImageSource);
        Assert.Null(answers.ImageBundlePath);
    }

    [Fact]
    public void A_folder_of_images_can_be_named_when_the_window_installs_onto_its_own_machine()
    {
        string folder = Path.Combine(Scratch, "bundle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.json"), "{}");

        ConfigurationViewModel vm = FreshOnLetsEncrypt();
        vm.TargetIsLocal = true;
        vm.ImagesFromFolder = true;
        vm.ImageBundleFolder = folder;

        Assert.Null(vm.ValidationMessage);

        Answers answers = vm.ToAnswers("/opt/entkube", false);

        Assert.Equal(ImageSource.Bundle, answers.ImageSource);
        Assert.Equal(folder, answers.ImageBundlePath);

        vm.ImageBundleFolder = Path.Combine(Scratch, "not-a-bundle");

        Assert.Contains("not-a-bundle", vm.ValidationMessage!);
    }

    [Fact]
    public void A_folder_on_this_desk_is_never_offered_to_a_server_somewhere_else()
    {
        // The folder is read by Docker on the machine being installed. Over SSH that machine
        // cannot see this one's disk, and the installer refuses the combination outright.
        ConfigurationViewModel vm = FreshOnLetsEncrypt();
        vm.TargetIsLocal = true;
        vm.ImagesFromFolder = true;
        vm.ImageBundleFolder = Scratch;
        vm.TargetIsLocal = false;

        Answers answers = vm.ToAnswers("/opt/entkube", false);

        Assert.Null(answers.ImageBundlePath);
    }

    // ── Client tools ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_client_tool_has_a_platform_correct_file_name()
    {
        foreach (ClientTool tool in ToolBundle.All)
        {
            Assert.Equal(OperatingSystem.IsWindows(), tool.PlatformFileName.EndsWith(".exe"));
        }
    }

    [Fact]
    public void A_directory_that_is_not_on_PATH_is_detected()
    {
        // Tools install correctly into a directory off PATH and then appear not to exist, which is
        // confusing enough to be worth warning about up front.
        Assert.False(ClientToolInstaller.IsOnPath(
            Path.Combine(Path.GetTempPath(), "entkube-definitely-not-on-path")));
    }

    [Fact]
    public void A_directory_that_is_on_PATH_is_recognised()
    {
        string? first = Environment.GetEnvironmentVariable("PATH")
            ?.Split(OperatingSystem.IsWindows() ? ';' : ':', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(p => Directory.Exists(p));

        // A machine with no usable PATH entry has nothing to assert against; that is an environment
        // fact, not a failure of the code under test.
        if (first is null)
        {
            return;
        }

        Assert.True(ClientToolInstaller.IsOnPath(first));
    }

    [Fact]
    public void A_tool_that_was_not_bundled_reports_how_to_build_it_rather_than_failing()
    {
        ClientToolInstaller installer = new();
        string destination = Path.Combine(Path.GetTempPath(), "entkube-tools-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            IReadOnlyList<ClientToolInstaller.Result> results =
                installer.Install(ToolBundle.All, destination, "https://entkube.example.com");

            // Whether the binaries exist depends on whether this checkout has been built, so the
            // assertion is about the shape of the answer, not about which branch it took.
            foreach (ClientToolInstaller.Result result in results)
            {
                if (!result.Installed)
                {
                    Assert.Contains("scripts/release.sh", result.Message);
                }
            }
        }
        finally
        {
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }
        }
    }
}
