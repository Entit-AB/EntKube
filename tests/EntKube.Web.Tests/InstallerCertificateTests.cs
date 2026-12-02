using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EntKube.Installer;
using EntKube.Installer.Gui.ViewModels;

namespace EntKube.Web.Tests;

/// <summary>
/// Covers installing with a certificate the site brings itself, instead of one from Let's Encrypt.
///
/// Let's Encrypt has to reach the server from the internet to issue anything. A site with no way
/// out — the very site the offline image cache is for — can never get one, and a server that is
/// asked to try simply never answers on HTTPS. So such a site hands over a certificate from its
/// own authority, and the installer serves that.
///
/// The parts worth pinning are the ones that would otherwise be found out by a browser warning, or
/// by a cluster that cannot pull:
///
///   The certificate has to be for the names this server answers to — both of them, when there is
///   an image cache. One that covers only the main name leaves the cache unreachable.
///
///   The key has to be the one that goes with the certificate, and must never be written anywhere
///   a stranger on the server can read it.
///
///   Running the installer again without naming the files must keep the certificate that is there,
///   not fall back to asking Let's Encrypt for one.
/// </summary>
public class InstallerCertificateTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "entkube-installer-tests", Guid.NewGuid().ToString("N"));

    public InstallerCertificateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Makes a certificate and its key, the way a site's own authority would hand them over.</summary>
    private static (string Cert, string Key) Issue(
        string[] names, DateTimeOffset? from = null, DateTimeOffset? until = null)
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new($"CN={names[0]}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        SubjectAlternativeNameBuilder alternatives = new();

        foreach (string name in names)
        {
            alternatives.AddDnsName(name);
        }

        request.CertificateExtensions.Add(alternatives.Build());

        using X509Certificate2 certificate = request.CreateSelfSigned(
            from ?? Now.AddDays(-1), until ?? Now.AddDays(365));

        return (certificate.ExportCertificatePem() + "\n", key.ExportPkcs8PrivateKeyPem() + "\n");
    }

    private static readonly (string Cert, string Key) Both = Issue(["entkube.example.com", "images.example.com"]);

    private Answers Provided((string Cert, string Key)? files, bool withCache = false)
    {
        Answers a = new()
        {
            Directory = _dir,
            Exposure = Exposure.PublicTls,
            Domain = "entkube.example.com",
            Certificate = Certificate.Provided,
            CertificatePem = files?.Cert,
            CertificateKeyPem = files?.Key,
            Database = Database.Bundled,
            PostgresPassword = "pg-password",
            VaultRootKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        };

        if (withCache)
        {
            a.ImageCache = ImageCache.Offline;
            a.ImageCacheDomain = "images.example.com";
            a.ImageCachePullPassword = "pull-password";
            a.ImageCachePushPassword = "push-password";
        }

        return a;
    }

    // ── Is this certificate any good here ────────────────────────────────────────────────────────

    [Fact]
    public void A_certificate_for_the_right_names_with_its_own_key_is_accepted()
    {
        Assert.Null(ProvidedCertificate.Problem(
            Both.Cert, Both.Key, ["entkube.example.com", "images.example.com"], Now));
    }

    [Fact]
    public void A_certificate_for_every_name_under_a_domain_covers_both()
    {
        (string cert, string key) = Issue(["*.example.com"]);

        Assert.Null(ProvidedCertificate.Problem(cert, key, ["entkube.example.com", "images.example.com"], Now));
    }

    [Fact]
    public void A_certificate_that_leaves_the_image_cache_out_is_refused()
    {
        (string cert, string key) = Issue(["entkube.example.com"]);

        string? problem = ProvidedCertificate.Problem(cert, key, ["entkube.example.com", "images.example.com"], Now);

        Assert.Contains("images.example.com", problem);
        Assert.DoesNotContain("entkube.example.com,", problem);
    }

    [Fact]
    public void A_key_that_belongs_to_another_certificate_is_refused()
    {
        (_, string otherKey) = Issue(["entkube.example.com"]);

        string? problem = ProvidedCertificate.Problem(Both.Cert, otherKey, ["entkube.example.com"], Now);

        Assert.Contains("key", problem);
    }

    [Fact]
    public void A_certificate_that_has_run_out_or_not_yet_begun_is_refused()
    {
        (string expired, string expiredKey) = Issue(["entkube.example.com"], Now.AddDays(-30), Now.AddDays(-1));
        (string early, string earlyKey) = Issue(["entkube.example.com"], Now.AddDays(5), Now.AddDays(30));

        Assert.Contains("expired", ProvidedCertificate.Problem(expired, expiredKey, ["entkube.example.com"], Now));
        Assert.Contains("not valid until", ProvidedCertificate.Problem(early, earlyKey, ["entkube.example.com"], Now));
    }

    [Fact]
    public void A_file_that_is_not_a_certificate_is_refused()
    {
        Assert.Contains("certificate", ProvidedCertificate.Problem("hello", Both.Key, ["entkube.example.com"], Now));
        Assert.Contains("key", ProvidedCertificate.Problem(Both.Cert, "hello", ["entkube.example.com"], Now));
    }

    // ── What gets written ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_certificate_and_its_key_are_installed_beside_the_compose_file()
    {
        IReadOnlyList<Renderer.GeneratedFile> files = new Renderer(Provided(Both)).Files(new EnvFile());

        Renderer.GeneratedFile cert = Assert.Single(files, f => f.Name == "tls.crt");
        Renderer.GeneratedFile key = Assert.Single(files, f => f.Name == "tls.key");

        Assert.Equal(Both.Cert, cert.Content);
        Assert.Equal(Both.Key, key.Content);

        // The key is what proves this server is who it says it is. Nobody else on the box reads it.
        Assert.True(key.Secret);
    }

    [Fact]
    public void Caddy_serves_the_certificate_it_was_given_and_asks_nobody_for_one()
    {
        string caddyfile = Renderer.RenderCaddyfile(withImageCache: true, providedCertificate: true);

        // Once for the app and once for the image cache.
        Assert.Equal(2, caddyfile.Split("tls /etc/caddy/tls/tls.crt /etc/caddy/tls/tls.key").Length - 1);

        // No account with Let's Encrypt is set up, because nothing will ever be ordered from it.
        Assert.DoesNotContain("email", caddyfile);

        // The main name still comes first — the installer reads it back from the first site.
        Assert.True(caddyfile.IndexOf("{$DOMAIN}", StringComparison.Ordinal)
            < caddyfile.IndexOf("{$IMAGE_CACHE_DOMAIN}", StringComparison.Ordinal));

        // The names are filled in as Caddy reads the file. Filled in any later, Caddy refuses to
        // start: it will not pair a certificate with an address it cannot read yet.
        Assert.DoesNotContain("{env.", caddyfile);
    }

    [Fact]
    public void A_Lets_Encrypt_install_is_rendered_exactly_as_before()
    {
        Assert.Equal(Renderer.RenderCaddyfile(withImageCache: true), Renderer.RenderCaddyfile(true, providedCertificate: false));
        Assert.DoesNotContain("tls ", Renderer.RenderCaddyfile(withImageCache: true));
    }

    [Fact]
    public void Caddy_is_handed_the_certificate_files()
    {
        string compose = new Renderer(Provided(Both)).RenderCompose();

        Assert.Contains("./tls.crt:/etc/caddy/tls/tls.crt:ro", compose);
        Assert.Contains("./tls.key:/etc/caddy/tls/tls.key:ro", compose);
        Assert.DoesNotContain("ACME_EMAIL", compose);
    }

    [Fact]
    public void A_renewed_certificate_makes_Caddy_start_again()
    {
        // Caddy reads the files once, when it starts. Replacing them on disk changes nothing until
        // it is restarted, and compose only restarts a service whose definition changed. So the
        // certificate's fingerprint is part of the definition.
        EnvFile first = new();
        new Renderer(Provided(Both)).Files(first);

        EnvFile renewed = new();
        renewed.Set("TLS_CERT_FINGERPRINT", first.Get("TLS_CERT_FINGERPRINT"));
        new Renderer(Provided(Issue(["entkube.example.com", "images.example.com"]))).Files(renewed);

        Assert.Contains("TLS_CERT_FINGERPRINT", new Renderer(Provided(Both)).RenderCompose());
        Assert.NotNull(first.Get("TLS_CERT_FINGERPRINT"));
        Assert.NotEqual(first.Get("TLS_CERT_FINGERPRINT"), renewed.Get("TLS_CERT_FINGERPRINT"));
    }

    [Fact]
    public void The_choice_is_written_down_and_Lets_Encrypt_is_left_out_of_it()
    {
        EnvFile env = new();
        env.Set("ACME_EMAIL", "ops@example.com");

        new Renderer(Provided(Both)).Files(env);

        Assert.Equal("provided", env.Get("TLS_MODE"));
        Assert.Null(env.Get("ACME_EMAIL"));
    }

    // ── Running again ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Running_again_without_naming_the_files_keeps_the_certificate_that_is_there()
    {
        using LocalExecutor target = new(_dir);
        EnvFile env = new();
        new Renderer(Provided(Both)).Write(target, env);

        // The second run has no new files to offer.
        EnvFile again = EnvFile.Load(Path.Combine(_dir, ".env"));
        IReadOnlyList<string> written = new Renderer(Provided(null)).Write(target, again);

        Assert.DoesNotContain(written, path => path.EndsWith("tls.crt") || path.EndsWith("tls.key"));
        Assert.Equal(Both.Cert, File.ReadAllText(Path.Combine(_dir, "tls.crt")));
        Assert.Equal(env.Get("TLS_CERT_FINGERPRINT"), again.Get("TLS_CERT_FINGERPRINT"));
    }

    [Fact]
    public void Adding_an_image_cache_later_checks_the_certificate_already_installed_covers_it()
    {
        using LocalExecutor target = new(_dir);
        new Renderer(Provided(Issue(["entkube.example.com"]))).Write(target, new EnvFile());

        string composeBefore = File.ReadAllText(Path.Combine(_dir, "docker-compose.yml"));

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new Renderer(Provided(null, withCache: true)).Write(target, EnvFile.Load(Path.Combine(_dir, ".env"))));

        Assert.Contains("images.example.com", refused.Message);

        // Refused before anything was touched: the running install is as it was.
        Assert.Equal(composeBefore, File.ReadAllText(Path.Combine(_dir, "docker-compose.yml")));
    }

    [Fact]
    public void Choosing_your_own_certificate_with_none_to_install_is_refused()
    {
        using LocalExecutor target = new(_dir);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new Renderer(Provided(null)).Write(target, new EnvFile()));

        Assert.Contains("--tls-cert", refused.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "docker-compose.yml")));
    }

    [Fact]
    public void A_bad_certificate_is_refused_before_anything_is_written()
    {
        using LocalExecutor target = new(_dir);
        (string Cert, string Key) elsewhere = Issue(["somewhere-else.example.com"]);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new Renderer(Provided(elsewhere)).Write(target, new EnvFile()));

        Assert.Contains("entkube.example.com", refused.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    // ── Asking for it ────────────────────────────────────────────────────────────────────────────

    private (string CertPath, string KeyPath) OnDisk((string Cert, string Key) files)
    {
        string certPath = Path.Combine(_dir, "site.crt");
        string keyPath = Path.Combine(_dir, "site.key");
        File.WriteAllText(certPath, files.Cert);
        File.WriteAllText(keyPath, files.Key);
        return (certPath, keyPath);
    }

    [Fact]
    public void Naming_the_files_on_the_command_line_is_all_it_takes()
    {
        (string certPath, string keyPath) = OnDisk(Both);

        // No --acme-email: there is no Let's Encrypt account to have one for.
        Answers answers = new Wizard(new Prompt(interactive: false), new EnvFile(), Options.Parse(
            ["--non-interactive", "--domain", "entkube.example.com", "--tls-cert", certPath, "--tls-key", keyPath,
             "--image-cache", "offline", "--image-cache-domain", "images.example.com"]))
            .Run(_dir, isUpgrade: false);

        Assert.Equal(Certificate.Provided, answers.Certificate);
        Assert.Equal(Both.Cert, answers.CertificatePem);
        Assert.Equal(Both.Key, answers.CertificateKeyPem);
        Assert.Null(answers.AcmeEmail);
        Assert.Equal(ImageCache.Offline, answers.ImageCache);
    }

    [Fact]
    public void A_certificate_that_does_not_cover_the_image_cache_is_refused_while_still_asking()
    {
        (string certPath, string keyPath) = OnDisk(Issue(["entkube.example.com"]));

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new Wizard(new Prompt(interactive: false), new EnvFile(), Options.Parse(
                ["--non-interactive", "--domain", "entkube.example.com", "--tls-cert", certPath, "--tls-key", keyPath,
                 "--image-cache", "offline", "--image-cache-domain", "images.example.com"]))
                .Run(_dir, isUpgrade: false));

        Assert.Contains("images.example.com", refused.Message);
    }

    [Fact]
    public void A_certificate_without_its_key_is_refused()
    {
        (string certPath, _) = OnDisk(Both);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new Wizard(new Prompt(interactive: false), new EnvFile(), Options.Parse(
                ["--non-interactive", "--domain", "entkube.example.com", "--tls-cert", certPath]))
                .Run(_dir, isUpgrade: false));

        Assert.Contains("--tls-key", refused.Message);
    }

    [Fact]
    public void A_later_run_stays_on_your_own_certificate_without_being_told_again()
    {
        EnvFile existing = new();
        existing.Set("EXPOSE_MODE", "tls");
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("TLS_MODE", "provided");

        Answers answers = new Wizard(new Prompt(interactive: false), existing, Options.Parse(["--non-interactive"]))
            .Run(_dir, isUpgrade: true);

        Assert.Equal(Certificate.Provided, answers.Certificate);
        Assert.Null(answers.CertificatePem);
    }

    [Fact]
    public void Going_back_to_Lets_Encrypt_is_a_choice_that_has_to_be_made()
    {
        EnvFile existing = new();
        existing.Set("EXPOSE_MODE", "tls");
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("TLS_MODE", "provided");

        Answers answers = new Wizard(new Prompt(interactive: false), existing, Options.Parse(
            ["--non-interactive", "--tls", "letsencrypt", "--acme-email", "ops@example.com"]))
            .Run(_dir, isUpgrade: true);

        Assert.Equal(Certificate.LetsEncrypt, answers.Certificate);
        Assert.Equal("ops@example.com", answers.AcmeEmail);

        Assert.Throws<InstallAbortedException>(() => Options.Parse(["--tls", "selfsigned"]));
    }

    [Fact]
    public void An_install_from_before_this_choice_existed_is_a_Lets_Encrypt_install()
    {
        EnvFile existing = new();
        existing.Set("EXPOSE_MODE", "tls");
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("ACME_EMAIL", "ops@example.com");

        Answers answers = new Wizard(new Prompt(interactive: false), existing, Options.Parse(["--non-interactive"]))
            .Run(_dir, isUpgrade: true);

        Assert.Equal(Certificate.LetsEncrypt, answers.Certificate);

        EnvFile env = new();
        new Renderer(answers).Files(env);
        Assert.Equal("letsencrypt", env.Get("TLS_MODE"));
        Assert.Null(env.Get("TLS_CERT_FINGERPRINT"));
    }

    [Fact]
    public void Your_own_certificate_survives_a_run_from_the_window()
    {
        // The window has no certificate page yet. Without this, opening such an install and
        // pressing Install would switch it to Let's Encrypt, which this site cannot reach.
        EnvFile existing = new();
        existing.Set("DOMAIN", "entkube.example.com");
        existing.Set("TLS_MODE", "provided");

        ConfigurationViewModel window = new();
        window.SeedFrom(existing, isUpgrade: true);

        Assert.Null(window.ValidationMessage);

        Answers answers = window.ToAnswers("/opt/entkube", isUpgrade: true);

        Assert.Equal(Certificate.Provided, answers.Certificate);
        Assert.Null(answers.AcmeEmail);
    }
}
