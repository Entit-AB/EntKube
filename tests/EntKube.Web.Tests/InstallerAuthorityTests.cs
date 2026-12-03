using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EntKube.Installer;

namespace EntKube.Web.Tests;

/// <summary>
/// Covers handing the installer the certificate of the authority that issued the site's own.
///
/// A site that brings its own certificate has it from an authority nobody outside the site has
/// heard of. Browsers on the site already trust it. A cluster's registry does not: it checks the
/// image cache's certificate, cannot tell who vouches for it, and refuses to pull. So the
/// authority's certificate is handed to EntKube at install time, and EntKube passes it on to each
/// registry it connects to the cache.
///
/// The parts worth pinning:
///
///   An authority certificate that did not issue the server's certificate is worse than none. It
///   would be passed on, look like trust had been arranged, and every pull would still fail.
///
///   A certificate file that already carries its authority needs no second file.
///
///   A later run that brings nothing new keeps the authority that is installed.
/// </summary>
public class InstallerAuthorityTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static readonly string[] Names = ["entkube.example.com", "images.example.com"];

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "entkube-installer-tests", Guid.NewGuid().ToString("N"));

    public InstallerAuthorityTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>A site's own authority: something that can issue certificates, and its own certificate.</summary>
    private sealed class Authority : IDisposable
    {
        private readonly RSA _key = RSA.Create(2048);
        private readonly X509Certificate2 _certificate;

        public Authority(string name)
        {
            CertificateRequest request = new($"CN={name}", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            _certificate = request.CreateSelfSigned(Now.AddDays(-2), Now.AddDays(730));
        }

        public string Pem => _certificate.ExportCertificatePem() + "\n";

        /// <summary>Issues a server certificate for these names, with its key.</summary>
        public (string Cert, string Key) Issue(params string[] names)
        {
            using RSA key = RSA.Create(2048);
            CertificateRequest request = new($"CN={names[0]}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            SubjectAlternativeNameBuilder alternatives = new();

            foreach (string name in names)
            {
                alternatives.AddDnsName(name);
            }

            request.CertificateExtensions.Add(alternatives.Build());

            using X509Certificate2 issued = request.Create(
                _certificate, Now.AddDays(-1), Now.AddDays(365), RandomNumberGenerator.GetBytes(8));

            return (issued.ExportCertificatePem() + "\n", key.ExportPkcs8PrivateKeyPem() + "\n");
        }

        public void Dispose()
        {
            _certificate.Dispose();
            _key.Dispose();
        }
    }

    private readonly Authority _site = new("Example Site Authority");
    private readonly Authority _stranger = new("Some Other Authority");

    private Answers Provided((string Cert, string Key)? files, string? authority, bool withCache = true)
    {
        Answers a = new()
        {
            Directory = _dir,
            Exposure = Exposure.PublicTls,
            Domain = "entkube.example.com",
            Certificate = Certificate.Provided,
            CertificatePem = files?.Cert,
            CertificateKeyPem = files?.Key,
            CertificateAuthorityPem = authority,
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

    // ── Is this the authority behind the certificate ─────────────────────────────────────────────

    [Fact]
    public void The_authority_that_issued_the_certificate_is_accepted()
    {
        (string cert, _) = _site.Issue(Names);

        Assert.Null(ProvidedCertificate.AuthorityProblem(cert, _site.Pem));
    }

    [Fact]
    public void An_authority_that_did_not_issue_the_certificate_is_refused()
    {
        (string cert, _) = _site.Issue(Names);

        string? problem = ProvidedCertificate.AuthorityProblem(cert, _stranger.Pem);

        Assert.Contains("did not issue", problem);
    }

    [Fact]
    public void A_file_of_several_authorities_is_accepted_when_the_right_one_is_among_them()
    {
        (string cert, _) = _site.Issue(Names);

        Assert.Null(ProvidedCertificate.AuthorityProblem(cert, _stranger.Pem + _site.Pem));
    }

    [Fact]
    public void A_file_that_is_not_a_certificate_is_refused_as_an_authority()
    {
        (string cert, _) = _site.Issue(Names);

        Assert.Contains("BEGIN CERTIFICATE", ProvidedCertificate.AuthorityProblem(cert, "not a certificate"));
    }

    [Fact]
    public void A_certificate_file_that_carries_its_authority_needs_no_second_file()
    {
        (string cert, _) = _site.Issue(Names);

        // The usual shape of a "full chain" file: the server's certificate, then who issued it.
        Assert.Equal(_site.Pem.Trim(), ProvidedCertificate.AuthorityFrom(cert + _site.Pem)?.Trim());

        // On its own, the server's certificate does not say who to trust.
        Assert.Null(ProvidedCertificate.AuthorityFrom(cert));
    }

    [Fact]
    public void A_certificate_that_vouches_for_itself_is_its_own_authority()
    {
        // Self-signed: there is nobody behind it, so trusting it means trusting it directly.
        Assert.Equal(_site.Pem.Trim(), ProvidedCertificate.AuthorityFrom(_site.Pem)?.Trim());
    }

    // ── What gets installed ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_authority_is_installed_beside_the_certificate_and_handed_to_the_app()
    {
        Renderer renderer = new(Provided(_site.Issue(Names), _site.Pem));
        EnvFile env = new();
        IReadOnlyList<Renderer.GeneratedFile> files = renderer.Files(env);

        Renderer.GeneratedFile authority = files.Single(file => file.Name == "tls-ca.crt");
        Assert.Equal(_site.Pem, authority.Content);

        // An authority's certificate is public. It is the key that is secret, and this is not one.
        Assert.False(authority.Secret);

        string compose = files.Single(file => file.Name == "docker-compose.yml").Content;
        Assert.Contains("./tls-ca.crt:/etc/entkube/image-cache-ca.crt:ro", compose);
        Assert.Contains("ImageCache__CaFile: \"/etc/entkube/image-cache-ca.crt\"", compose);

        Assert.Equal(ProvidedCertificate.Fingerprint(_site.Pem), env.Get("TLS_CA_FINGERPRINT"));
    }

    [Fact]
    public void Without_an_authority_the_app_is_handed_none()
    {
        // A certificate from an authority the whole world knows needs no introduction.

        IReadOnlyList<Renderer.GeneratedFile> files = new Renderer(Provided(_site.Issue(Names), authority: null)).Files(new EnvFile());

        Assert.DoesNotContain(files, file => file.Name == "tls-ca.crt");
        Assert.DoesNotContain("ImageCache__CaFile", files.Single(file => file.Name == "docker-compose.yml").Content);
    }

    [Fact]
    public void Without_an_image_cache_nothing_needs_the_authority()
    {
        IReadOnlyList<Renderer.GeneratedFile> files = new Renderer(
            Provided(_site.Issue("entkube.example.com"), _site.Pem, withCache: false)).Files(new EnvFile());

        Assert.DoesNotContain("ImageCache__CaFile", files.Single(file => file.Name == "docker-compose.yml").Content);
        Assert.DoesNotContain("tls-ca.crt", files.Single(file => file.Name == "docker-compose.yml").Content);
    }

    [Fact]
    public void An_install_on_lets_encrypt_records_no_authority()
    {
        Answers answers = Provided(null, null);
        answers.Certificate = Certificate.LetsEncrypt;
        answers.AcmeEmail = "ops@example.com";

        EnvFile env = new();
        env.Set("TLS_CA_FINGERPRINT", "left-over");
        IReadOnlyList<Renderer.GeneratedFile> files = new Renderer(answers).Files(env);

        Assert.Null(env.Get("TLS_CA_FINGERPRINT"));
        Assert.DoesNotContain("ImageCache__CaFile", files.Single(file => file.Name == "docker-compose.yml").Content);
    }

    [Fact]
    public void An_authority_that_did_not_issue_the_certificate_stops_the_install_before_anything_is_written()
    {
        using LocalExecutor target = new(_dir);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new Renderer(Provided(_site.Issue(Names), _stranger.Pem)).Write(target, new EnvFile()));

        Assert.Contains("did not issue", refused.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Running_again_with_nothing_new_keeps_the_authority_that_is_installed()
    {
        using LocalExecutor target = new(_dir);
        EnvFile env = new();
        new Renderer(Provided(_site.Issue(Names), _site.Pem)).Write(target, env);

        string fingerprint = env.Get("TLS_CA_FINGERPRINT")!;

        // The second run names no files at all. The wizard knows an authority is installed from
        // the fingerprint the first run recorded.
        Answers again = Provided(null, null);
        again.CertificateAuthorityInstalled = true;

        EnvFile second = EnvFile.Load(Path.Combine(_dir, ".env"));
        IReadOnlyList<string> written = new Renderer(again).Write(target, second);

        Assert.DoesNotContain(written, path => path.EndsWith("tls-ca.crt", StringComparison.Ordinal));
        Assert.Equal(_site.Pem, File.ReadAllText(Path.Combine(_dir, "tls-ca.crt")));
        Assert.Equal(fingerprint, second.Get("TLS_CA_FINGERPRINT"));
        Assert.Contains("ImageCache__CaFile", File.ReadAllText(Path.Combine(_dir, "docker-compose.yml")));
    }

    [Fact]
    public void A_new_certificate_from_a_different_authority_is_refused_until_that_authority_is_named()
    {
        using LocalExecutor target = new(_dir);
        new Renderer(Provided(_site.Issue(Names), _site.Pem)).Write(target, new EnvFile());

        // The site changes authority and brings only the new certificate. Keeping the old
        // authority would hand registries a certificate that no longer vouches for anything here.

        Answers renewed = Provided(_stranger.Issue(Names), null);
        renewed.CertificateAuthorityInstalled = true;

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(
            () => new Renderer(renewed).Write(target, EnvFile.Load(Path.Combine(_dir, ".env"))));

        Assert.Contains("--tls-ca", refused.Message);

        // Named, it goes through, and replaces the old one.

        Answers named = Provided(_stranger.Issue(Names), _stranger.Pem);
        named.CertificateAuthorityInstalled = true;
        new Renderer(named).Write(target, EnvFile.Load(Path.Combine(_dir, ".env")));

        Assert.Equal(_stranger.Pem, File.ReadAllText(Path.Combine(_dir, "tls-ca.crt")));
    }

    // ── Asking for it ────────────────────────────────────────────────────────────────────────────

    private string FileWith(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);

        return path;
    }

    private Answers Wizarded(EnvFile existing, params string[] flags) =>
        new Wizard(new Prompt(interactive: false), existing, Options.Parse(
            ["--non-interactive", "--domain", "entkube.example.com", "--database", "sqlite", .. flags]))
            .Run(Path.Combine(_dir, "install"), isUpgrade: false);

    [Fact]
    public void The_authority_is_named_with_its_own_flag()
    {
        (string cert, string key) = _site.Issue(Names);

        Answers answers = Wizarded(new EnvFile(),
            "--tls-cert", FileWith("site.crt", cert),
            "--tls-key", FileWith("site.key", key),
            "--tls-ca", FileWith("authority.crt", _site.Pem));

        Assert.Equal(Certificate.Provided, answers.Certificate);
        Assert.Equal(_site.Pem, answers.CertificateAuthorityPem);
    }

    [Fact]
    public void An_authority_inside_the_certificate_file_is_used_when_none_is_named()
    {
        (string cert, string key) = _site.Issue(Names);

        Answers answers = Wizarded(new EnvFile(),
            "--tls-cert", FileWith("fullchain.crt", cert + _site.Pem),
            "--tls-key", FileWith("site.key", key));

        Assert.Equal(_site.Pem.Trim(), answers.CertificateAuthorityPem?.Trim());
    }

    [Fact]
    public void A_later_run_knows_an_authority_is_already_installed()
    {
        EnvFile existing = new();
        existing.Set("TLS_MODE", "provided");
        existing.Set("TLS_CA_FINGERPRINT", "abc123");

        Answers answers = Wizarded(existing);

        Assert.True(answers.CertificateAuthorityInstalled);
        Assert.Null(answers.CertificateAuthorityPem);
    }

    [Fact]
    public void An_authority_file_that_is_not_there_is_said_so()
    {
        (string cert, string key) = _site.Issue(Names);

        InstallAbortedException refused = Assert.Throws<InstallAbortedException>(() => Wizarded(new EnvFile(),
            "--tls-cert", FileWith("site.crt", cert),
            "--tls-key", FileWith("site.key", key),
            "--tls-ca", Path.Combine(_dir, "nowhere.crt")));

        Assert.Contains("nowhere.crt", refused.Message);
    }

    // ── Loading images into the cache from the server itself ─────────────────────────────────────
    //
    // `images load` talks to the cache over HTTPS at its own hostname. On the server that was just
    // installed, the cache's certificate comes from the site's authority — and the server's own
    // list of trusted authorities may well not have it. The installer was handed that authority a
    // moment ago, so the loader trusts it too. But only it, and only for who vouches: a certificate
    // for some other hostname is refused as it always was.

    private static X509Certificate2 Served((string Cert, string Key) issued) =>
        X509Certificate2.CreateFromPem(issued.Cert);

    [Fact]
    public void The_loader_accepts_a_cache_certificate_from_the_authority_that_was_installed()
    {
        using X509Certificate2 served = Served(_site.Issue(Names));

        bool accepted = ProvidedCertificate.Accepts(
            SslPolicyErrors.RemoteCertificateChainErrors, served, sentAlong: null, _site.Pem);

        Assert.True(accepted);
    }

    [Fact]
    public void The_loader_refuses_a_certificate_from_any_other_authority()
    {
        using Authority stranger = new("Someone Else");
        using X509Certificate2 served = Served(stranger.Issue(Names));

        bool accepted = ProvidedCertificate.Accepts(
            SslPolicyErrors.RemoteCertificateChainErrors, served, sentAlong: null, _site.Pem);

        Assert.False(accepted);
    }

    [Fact]
    public void The_loader_refuses_the_right_authority_on_the_wrong_hostname()
    {
        using X509Certificate2 served = Served(_site.Issue("somewhere-else.example.com"));

        bool accepted = ProvidedCertificate.Accepts(
            SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch,
            served, sentAlong: null, _site.Pem);

        Assert.False(accepted);
    }

    [Fact]
    public void Without_an_installed_authority_an_unknown_certificate_stays_refused()
    {
        using X509Certificate2 served = Served(_site.Issue(Names));

        Assert.False(ProvidedCertificate.Accepts(
            SslPolicyErrors.RemoteCertificateChainErrors, served, sentAlong: null, authorityPem: null));
    }

    [Fact]
    public void A_certificate_this_machine_already_trusts_needs_no_authority()
    {
        using X509Certificate2 served = Served(_site.Issue(Names));

        Assert.True(ProvidedCertificate.Accepts(SslPolicyErrors.None, served, sentAlong: null, authorityPem: null));
    }

    [Fact]
    public async Task A_certificate_nobody_vouches_for_is_named_as_the_problem_with_the_way_out()
    {
        // What .NET says when it will not accept a certificate is "The SSL connection could not be
        // established, see inner exception" — which sends nobody anywhere.

        using HttpClient http = new(new Untrusting());
        RegistryClient cache = new(http)
        {
            UntrustedCertificateAdvice = "Pass --skip-tls-verify on a network you trust.",
        };

        InstallAbortedException refused = await Assert.ThrowsAsync<InstallAbortedException>(() =>
            cache.HasBlobAsync(new Uri("https://images.example.com"), "docker.io/library/nginx", "sha256:abc", default));

        Assert.Contains("images.example.com", refused.Message);
        Assert.Contains("certificate", refused.Message);
        Assert.Contains("does not trust", refused.Message);
        Assert.Contains("Pass --skip-tls-verify on a network you trust.", refused.Message);
        Assert.DoesNotContain("see inner exception", refused.Message);
    }

    private sealed class Untrusting : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new AuthenticationException("The remote certificate is invalid because of errors in the certificate chain: PartialChain"));
    }
}
