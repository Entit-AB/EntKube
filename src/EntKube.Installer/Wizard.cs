using System.Text.RegularExpressions;

namespace EntKube.Installer;

/// <summary>
/// The question flow.
///
/// Ordered by what an operator can answer without looking anything up, and kept as short as it can
/// honestly be. Two categories are deliberately *not* asked about:
///
///   SMTP     is optional and has an in-app answer that takes priority — a provider configured
///            under Tenants → Notification providers wins over the Smtp__* configuration keys,
///            which remain as a fallback. Neither is needed to install, and choosing between them
///            is a decision about how the deployment is run rather than how it is installed.
///   OIDC     has eight interdependent values and a provider-side registration step, which is a
///            documented procedure (docs/sso.md) rather than an install question. Existing OIDC
///            settings in an .env are preserved untouched.
///
/// Every answer defaults to the existing value when one is present, so re-running against an
/// installed directory is a safe way to change one thing.
/// </summary>
public sealed partial class Wizard(
    Prompt prompt,
    EnvFile existing,
    Options options,
    DetectedDeployment? detected = null)
{
    private readonly Prompt _prompt = prompt;
    private readonly EnvFile _existing = existing;
    private readonly Options _options = options;

    // What is actually deployed at the target. Used only where the .env does not already record an
    // answer — see the mode defaults below. An install this installer did not create has none of
    // those records, and defaulting instead of looking would drop whatever it does not know about.
    private readonly DetectedDeployment _detected = detected ?? DetectedDeployment.Nothing;

    public Answers Run(string directory, bool isUpgrade)
    {
        Answers answers = new()
        {
            Directory = directory,
            IsUpgrade = isUpgrade,

            // Carried regardless of the answers below: compose labels a network with the key it was
            // declared under and refuses a file that uses a different one, so this is not something
            // the wizard gets to have an opinion about.
            AdoptedNetwork = _detected.AdoptedNetwork,
        };

        // Flags become defaults rather than a separate input path. An interactive run then shows
        // them pre-filled and a non-interactive one simply takes them, so the two paths cannot
        // diverge in what a flag means. Done here rather than by the caller so that driving the
        // wizard from options is self-contained — a caller that forgot the step would silently get
        // a wizard that ignored every flag.
        foreach ((string key, string value) in _options.Seeded)
        {
            _existing.Set(key, value);
        }

        if (_detected.IsAdoption)
        {
            _prompt.Section("Existing deployment found");
            _prompt.Guidance(
                "This deployment was not created by this installer, so there are no recorded answers "
                + "to reuse. The defaults below were read from the deployment itself — its compose "
                + "file and its running containers — rather than assumed.");

            foreach (string finding in _detected.Findings)
            {
                _prompt.Note("- " + finding);
            }

            _prompt.Blank();
            _prompt.Warn("Installing replaces docker-compose.yml and Caddyfile (the old ones are kept as .bak).");
            _prompt.Note(
                "Hand edits to those files will not survive — move them to a docker-compose.override.yml, "
                + "which the installer never touches. Your .env is merged rather than replaced.");
        }
        else if (isUpgrade)
        {
            _prompt.Section("Existing install found");
            _prompt.Guidance(
                "A .env is already present in this directory, so its values are offered back as the "
                + "defaults below. Press Enter through anything you do not want to change. The vault "
                + "root key and the database password are reused as-is and are never regenerated.");
        }

        AskExposure(answers);
        AskDatabase(answers);
        AskVaultKey(answers);
        AskTelemetry(answers);
        AskImage(answers);
        AskImageCache(answers);
        AskAdmin(answers);
        CheckCertificate(answers);

        return answers;
    }

    // ── How it is reached ────────────────────────────────────────────────────────────────────────

    private void AskExposure(Answers a)
    {
        _prompt.Section("How will this be reached?");

        string mode = _prompt.Choice(
            "Serve over HTTPS on a public domain, or on a local port?",
            [
                new Prompt.Option("tls", "A domain name with HTTPS",
                    "Caddy binds 80 and 443 and serves a certificate — from Let's Encrypt, or one "
                    + "you supply. Needs a DNS record already pointing at this host."),
                new Prompt.Option("local", "Local port, no TLS",
                    "Publishes the app's own port with no reverse proxy. For evaluation, or behind "
                    + "a proxy you already run. Do not expose this to the internet — sessions and "
                    + "credentials would travel in clear text."),
            ],
            @default: _options.Exposure switch
            {
                Exposure.LocalPort => "local",
                Exposure.PublicTls => "tls",
                // No flag: whatever the last run recorded, falling back to the production shape.
                // Defaulting a fresh install to "local" would quietly stand up an untrusted
                // deployment for someone who pressed Enter through the wizard.
                _ => (_existing.Get("EXPOSE_MODE") ?? DetectedExposure()) == "local" ? "local" : "tls",
            });

        if (mode == "local")
        {
            a.Exposure = Exposure.LocalPort;
            a.LocalPort = int.Parse(_prompt.Text(
                "Port to publish on this host",
                @default: _existing.Get("LOCAL_PORT") ?? "8080",
                validate: v => int.TryParse(v, out int p) && p is > 0 and < 65536
                    ? null
                    : "Enter a port number between 1 and 65535."));
            return;
        }

        a.Exposure = Exposure.PublicTls;

        a.Domain = _prompt.Text(
            "Public domain for this server",
            @default: _existing.Get("DOMAIN") ?? _detected.Domain,
            note: "The name operators and clusters will use. A DNS A/AAAA record for it must already "
                + "resolve to this host.",
            validate: v => DomainPattern().IsMatch(v)
                ? null
                : "That does not look like a hostname. Enter something like entkube.example.com.");

        AskCertificate(a);
    }

    /// <summary>
    /// Asks where the HTTPS certificate comes from: Let's Encrypt, or the site itself.
    ///
    /// Let's Encrypt is the default because it needs nothing from the operator. It does need to
    /// reach this server from the internet, though, so a site with no way out has to bring a
    /// certificate from its own authority instead.
    /// </summary>
    private void AskCertificate(Answers a)
    {
        // A flag decides; naming certificate files is itself a way of deciding. Otherwise whatever
        // the last run recorded stands, so a site that brought its own certificate is not quietly
        // moved back to an authority it cannot reach.
        bool filesNamed = _options.CertificateFile is not null || _options.CertificateKeyFile is not null
            || _options.CertificateAuthorityFile is not null;
        bool alreadyProvided = _existing.Get("TLS_MODE") == "provided";

        string source = _prompt.Choice(
            "Where does the HTTPS certificate come from?",
            [
                new Prompt.Option("letsencrypt", "Let's Encrypt, automatically",
                    "Caddy orders and renews it. Needs this server to be reachable from the internet "
                    + "on ports 80 and 443."),
                new Prompt.Option("provided", "Your own certificate",
                    "You supply a certificate and key from your own authority. The choice for a site "
                    + "with no internet access. Renewing it is re-running this installer with the new files."),
            ],
            @default: _options.Certificate switch
            {
                Certificate.LetsEncrypt => "letsencrypt",
                Certificate.Provided => "provided",
                _ => filesNamed || alreadyProvided ? "provided" : "letsencrypt",
            });

        if (source == "letsencrypt")
        {
            a.Certificate = Certificate.LetsEncrypt;
            a.AcmeEmail = _prompt.Text(
                "Email for the Let's Encrypt account",
                @default: _existing.Get("ACME_EMAIL") ?? _detected.AcmeEmail,
                note: "Used for the ACME registration and expiry warnings. Not shown to users.",
                validate: v => v.Contains('@') && v.Length > 3 ? null : "Enter an email address.");
            return;
        }

        a.Certificate = Certificate.Provided;

        // The authority behind the certificate, when the site hands that over too. It is asked
        // for on its own because it can be added on its own: a site that installed without one
        // and later connects a cluster's registry to the image cache needs only this.
        a.CertificateAuthorityInstalled = alreadyProvided && _existing.Get("TLS_CA_FINGERPRINT") is not null;

        string? authorityFile = _prompt.OptionalText(
            a.CertificateAuthorityInstalled
                ? "Certificate of the authority that issued it (PEM), or blank to keep the one installed"
                : "Certificate of the authority that issued it (PEM), or blank for none",
            @default: _options.CertificateAuthorityFile,
            note: "Public, not a key. EntKube hands it to cluster registries so they trust the image "
                + "cache. Not needed when the certificate file already ends with it, or comes from an "
                + "authority every machine already trusts.");

        if (authorityFile is not null)
        {
            if (!File.Exists(authorityFile))
            {
                throw new InstallAbortedException($"There is no authority certificate file at {authorityFile}.");
            }

            a.CertificateAuthorityPem = File.ReadAllText(authorityFile);
        }

        // An install that already has a certificate may keep it: leaving the question blank means
        // "the one that is there". A first install has nothing to keep, so there it must be answered.
        string? certificateFile = alreadyProvided
            ? _prompt.OptionalText(
                "Certificate file (PEM), or blank to keep the one installed",
                @default: _options.CertificateFile,
                note: "The server's certificate first, then any intermediates. It must cover every "
                    + "hostname this server answers to — including the image cache's, if you run one.")
            : _prompt.Text(
                "Certificate file (PEM)",
                @default: _options.CertificateFile,
                note: "The server's certificate first, then any intermediates. It must cover every "
                    + "hostname this server answers to — including the image cache's, if you run one.",
                validate: v => File.Exists(v) ? null : "There is no file at that path.");

        if (certificateFile is null)
        {
            if (_options.CertificateKeyFile is not null)
            {
                throw new InstallAbortedException("--tls-key was given without --tls-cert. A key is only used with its certificate.");
            }

            return;
        }

        if (!_prompt.Interactive && _options.CertificateKeyFile is null)
        {
            throw new InstallAbortedException("--tls-cert needs --tls-key: the private key that goes with the certificate.");
        }

        string keyFile = _prompt.Text(
            "Private key file (PEM, no passphrase)",
            @default: _options.CertificateKeyFile,
            note: "Installed readable only by the account that runs the deployment.",
            validate: v => File.Exists(v) ? null : "There is no file at that path.");

        if (!File.Exists(certificateFile))
        {
            throw new InstallAbortedException($"There is no certificate file at {certificateFile}.");
        }

        a.CertificatePem = File.ReadAllText(certificateFile);
        a.CertificateKeyPem = File.ReadAllText(keyFile);

        // A certificate file that ends with its authority has already answered the question.
        a.CertificateAuthorityPem ??= ProvidedCertificate.AuthorityFrom(a.CertificatePem);
    }

    /// <summary>
    /// Checks a certificate that was just handed in against every name the answers gave this
    /// server. Done once all the questions are answered, because the image cache's hostname is
    /// asked for after the certificate is — and before anything is confirmed or written.
    /// </summary>
    private static void CheckCertificate(Answers a)
    {
        if (a.Certificate != Certificate.Provided || a.CertificatePem is null)
        {
            return;
        }

        List<string> hostnames = [a.Domain!];

        if (a.ImageCache != ImageCache.None)
        {
            hostnames.Add(a.ImageCacheDomain!);
        }

        string? problem = ProvidedCertificate.Problem(
            a.CertificatePem, a.CertificateKeyPem, hostnames, DateTimeOffset.UtcNow);

        if (problem is not null)
        {
            throw new InstallAbortedException(problem);
        }
    }

    // ── Where state lives ────────────────────────────────────────────────────────────────────────

    private void AskDatabase(Answers a)
    {
        _prompt.Section("Database");

        // DATABASE_MODE, not DATABASE_PROVIDER: "Postgres" is true of both the bundled and the
        // external answer, and telling them apart from the connection string alone is guesswork.
        string existingDefault = _existing.Get("DATABASE_MODE") ?? DetectedDatabase() ?? "bundled";

        string choice = _prompt.Choice(
            "Which database?",
            [
                new Prompt.Option("bundled", "Bundled PostgreSQL",
                    "A postgres:17 container on a named volume, managed by this compose file. The "
                    + "right answer unless you already run Postgres."),
                new Prompt.Option("external", "External PostgreSQL",
                    "A Postgres you manage — a cloud service, or an existing server. You supply the "
                    + "connection string; nothing about it is created here."),
                new Prompt.Option("sqlite", "SQLite",
                    "A file on the app's data volume. No second container, but single-node only and "
                    + "not suitable for anything you would page someone about. Evaluation only."),
            ],
            @default: _options.Database switch
            {
                Database.Bundled => "bundled",
                Database.ExternalPostgres => "external",
                Database.Sqlite => "sqlite",
                _ => existingDefault,
            });

        switch (choice)
        {
            case "sqlite":
                a.Database = Database.Sqlite;
                _prompt.Warn("SQLite is for evaluation. Moving to Postgres later means migrating the data by hand.");
                break;

            case "external":
                a.Database = Database.ExternalPostgres;
                a.ExternalConnectionString = _prompt.Text(
                    "Npgsql connection string",
                    @default: _existing.Get("DATABASE_CONNECTION"),
                    note: "For example: Host=db.example.com;Port=5432;Database=entkube;Username=entkube;"
                        + "Password=… — the database must already exist; EntKube creates its own schema "
                        + "on first start but not the database itself.",
                    validate: v => v.Contains("Host=", StringComparison.OrdinalIgnoreCase)
                        ? null
                        : "That does not look like an Npgsql connection string; it needs at least Host=.");
                break;

            default:
                a.Database = Database.Bundled;

                // Carried over exactly as found, so the generated service points at the same data
                // directory rather than at this installer's default one.
                a.AdoptedDatabase = _detected.AdoptedDatabase;

                // Only generated on a first install. Postgres applies POSTGRES_PASSWORD when the data
                // directory is initialised and never again, so a fresh password on an existing volume
                // leaves the server on the old one and the app unable to connect — with an
                // authentication error that points at neither.
                a.PostgresPassword = _existing.Get("POSTGRES_PASSWORD") ?? Secrets.Password();
                break;
        }
    }

    private void AskVaultKey(Answers a)
    {
        string? current = _existing.Get("VAULT__ROOTKEY");

        // Not a question. There is no good answer an operator can type, and the only dangerous
        // action — replacing an existing key — must not be reachable by pressing Enter at a prompt.
        if (current is not null && current != "REPLACE_WITH_BASE64_32_BYTE_KEY")
        {
            a.VaultRootKey = current;
            return;
        }

        a.VaultRootKey = Secrets.VaultRootKey();
    }

    // ── Telemetry ────────────────────────────────────────────────────────────────────────────────

    private void AskTelemetry(Answers a)
    {
        _prompt.Section("Telemetry storage");
        _prompt.Guidance(
            "EntKube's own logs, traces and RUM are indexed into segments that are sealed and moved "
            + "to object storage. The production answer is usually none of the below: register an S3 "
            + "StorageLink in the app afterwards and point telemetry at it, so its credentials live "
            + "in the vault rather than in a file on this host.");

        string existingDefault = _existing.Get("TELEMETRY_STORAGE") ?? DetectedTelemetry() ?? "disk";

        // MinIO's publisher withdrew its images, so it cannot be installed anywhere new: the pull
        // would fail with nothing wrong on the operator's side. A server that already runs it has
        // the image on its own disk and its telemetry inside it, and may go on as it is.
        bool runsMinio = existingDefault == "minio";

        if (_options.TelemetryStorage == TelemetryStorage.BundledMinio && !runsMinio)
        {
            throw new InstallAbortedException(
                "--telemetry-storage minio cannot be installed: MinIO's images are no longer published. "
                + "Use --telemetry-storage seaweedfs for object storage on this same host.");
        }

        List<Prompt.Option> offered =
        [
            new Prompt.Option("disk", "Local disk",
                "Under the app's data volume. Works immediately, single-node only, and bounded "
                + "by this host's disk. Switchable later without losing anything."),
            new Prompt.Option("seaweedfs", "Bundled SeaweedFS",
                "Starts a SeaweedFS beside the app and creates the bucket. Self-hosted object "
                + "storage on this same host — better than local disk, still one machine."),
            new Prompt.Option("s3", "External S3-compatible bucket",
                "An existing bucket, configured here. Credentials land in .env in clear text — "
                + "a StorageLink in the app keeps them in the vault instead."),
        ];

        if (runsMinio)
        {
            offered.Insert(1, new Prompt.Option("minio", "Keep the bundled MinIO that is here",
                "It goes on running from the image already on this server. MinIO can no longer be "
                + "downloaded, so this is not offered to a new install. Moving to SeaweedFS starts "
                + "with an empty bucket: sealed telemetry still in MinIO is left in its volume, unread."));
        }

        string choice = _prompt.Choice(
            "Where should sealed segments go for now?",
            offered,
            @default: _options.TelemetryStorage switch
            {
                TelemetryStorage.LocalDisk => "disk",
                TelemetryStorage.BundledSeaweedFs => "seaweedfs",
                TelemetryStorage.BundledMinio => "minio",
                TelemetryStorage.ExternalS3 => "s3",
                _ => existingDefault,
            });

        a.TelemetryRetentionDays = int.Parse(_prompt.Text(
            "Days of telemetry to retain",
            @default: _existing.Get("TELEMETRY_RETENTION_DAYS") ?? "14",
            note: "Sealed segments older than this are dropped.",
            validate: v => int.TryParse(v, out int d) && d is > 0 and <= 3650
                ? null
                : "Enter a number of days between 1 and 3650."));

        switch (choice)
        {
            case "seaweedfs":
                a.TelemetryStorage = TelemetryStorage.BundledSeaweedFs;
                a.ObjectStoreAccessKey = _existing.Get("OBJECT_STORE_ACCESS_KEY") ?? "entkube";
                a.ObjectStoreSecretKey = _existing.Get("OBJECT_STORE_SECRET_KEY") ?? Secrets.Password();
                a.S3Bucket = _existing.Get("TELEMETRY_BUCKET") ?? "entkube-telemetry";
                break;

            case "minio":
                a.TelemetryStorage = TelemetryStorage.BundledMinio;
                a.MinioUser = _existing.Get("MINIO_ROOT_USER") ?? "entkube";
                a.MinioPassword = _existing.Get("MINIO_ROOT_PASSWORD") ?? Secrets.Password();
                a.S3Bucket = _existing.Get("TELEMETRY_BUCKET") ?? "entkube-telemetry";
                break;

            case "s3":
                a.TelemetryStorage = TelemetryStorage.ExternalS3;
                a.S3Endpoint = _prompt.Text("S3 endpoint URL",
                    @default: _existing.Get("TELEMETRY_S3_ENDPOINT"),
                    note: "For example https://s3.eu-north-1.amazonaws.com, or your provider's endpoint.");
                a.S3Bucket = _prompt.Text("Bucket name", @default: _existing.Get("TELEMETRY_BUCKET"));
                a.S3Region = _prompt.Text("Region", @default: _existing.Get("TELEMETRY_S3_REGION") ?? "us-east-1");
                a.S3AccessKey = _prompt.Text("Access key", @default: _existing.Get("TELEMETRY_S3_ACCESS_KEY"));
                a.S3SecretKey = _existing.Get("TELEMETRY_S3_SECRET_KEY")
                    ?? _prompt.Secret("Secret key");
                break;

            default:
                a.TelemetryStorage = TelemetryStorage.LocalDisk;
                break;
        }
    }

    // ── Image ────────────────────────────────────────────────────────────────────────────────────

    private void AskImage(Answers a)
    {
        a.Registry = _existing.Get("REGISTRY") ?? "entit.azurecr.io";
        a.ImageTag = _existing.Get("IMAGE_TAG") ?? "latest";
        a.RegistryUsername = _existing.Get("REGISTRY_USERNAME");
        a.RegistryPassword = _existing.Get("REGISTRY_PASSWORD");

        // Whether the images are pulled or were carried here in a folder. Not a question: a site
        // with no internet says so by naming the folder, and stays that way on later runs until
        // it is told it can reach a registry again.

        if (_options.ImageBundle is not null && _options.ImageSource == ImageSource.Registry)
        {
            throw new InstallAbortedException(
                "--image-bundle loads images from a folder, and --image-source registry pulls them. Give one or the other.");
        }

        a.ImageBundlePath = _options.ImageBundle;
        a.ImageSource = _options.ImageSource
            ?? (_options.ImageBundle is not null || _existing.Get("IMAGE_SOURCE") == "bundle"
                ? ImageSource.Bundle
                : ImageSource.Registry);

        // entit.azurecr.io is public, so the common case needs nothing here and is not worth a
        // question. Only offered when the operator has already moved off the default registry, or
        // asks for it.
        if (a.Registry == "entit.azurecr.io" && a.RegistryUsername is null && !_prompt.Interactive)
        {
            return;
        }

        _prompt.Section("Image registry");

        if (!_prompt.YesNo("Change the image registry or its credentials?", @default: a.RegistryUsername is not null,
                note: "The default registry (entit.azurecr.io) is public — pulls need no login. Answer "
                    + "yes only if you mirror the images yourself, or you have been given credentials "
                    + "for EntKube-published cluster components."))
        {
            return;
        }

        a.Registry = _prompt.Text("Registry host", @default: a.Registry);
        a.ImageTag = _prompt.Text("Image tag", @default: a.ImageTag,
            note: "'latest' tracks the newest build. Pin a short commit SHA to hold a known version.");

        a.RegistryUsername = _prompt.OptionalText("Registry username", @default: a.RegistryUsername,
            note: "Leave empty for an anonymous pull. Enter '-' to clear an existing value.");

        if (a.RegistryUsername is not null)
        {
            a.RegistryPassword = a.RegistryPassword is not null
                && _prompt.YesNo("Keep the existing registry password?", @default: true)
                    ? a.RegistryPassword
                    : _prompt.Secret("Registry password");
        }
        else
        {
            a.RegistryPassword = null;
        }
    }

    // ── Image cache ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether to run a registry beside EntKube for clusters to pull their images through, and if
    /// so, what it is called. Asked after the image question because the cache mirrors whichever
    /// registry was chosen there.
    /// </summary>
    private void AskImageCache(Answers a)
    {
        string wanted = _options.ImageCache switch
        {
            ImageCache.PullThrough => "pull-through",
            ImageCache.Offline => "offline",
            ImageCache.None => "none",
            _ => _existing.Get("IMAGE_CACHE") ?? "none",
        };

        // The cache needs a certificate, and the certificate comes from Caddy. Without TLS there is
        // nothing to offer: clusters refuse a registry over plain HTTP unless every node is
        // reconfigured to allow it, and its passwords would cross the network in the clear.
        if (a.Exposure != Exposure.PublicTls)
        {
            if (_options.ImageCache is ImageCache.PullThrough or ImageCache.Offline)
            {
                throw new InstallAbortedException(
                    "--image-cache needs --expose tls. The cache is served with a certificate from Caddy, "
                    + "and clusters do not pull from a registry over plain HTTP.");
            }

            // A leftover choice from an earlier run on a public domain. Not an error — the operator
            // changed how the server is reached, and the cache simply goes with it.
            a.ImageCache = ImageCache.None;
            return;
        }

        _prompt.Section("Image cache");
        _prompt.Guidance(
            "EntKube can run a small registry on this server for your clusters to pull their images "
            + "through. The first pull of an image fetches it from its real home and keeps a copy; "
            + "every later pull, from any cluster, is served from here. This server then becomes the "
            + "only one that needs to reach the public registries.");

        string choice = _prompt.Choice(
            "Run an image cache on this server?",
            [
                new Prompt.Option("none", "No cache",
                    "Clusters pull from the internet on their own, as they do today."),
                new Prompt.Option("pull-through", "Cache images as clusters ask for them",
                    "Mirrors Docker Hub, ghcr.io, quay.io, registry.k8s.io and EntKube's own registry. "
                    + "Needs a second DNS name pointing at this server, and disk for the images."),
                new Prompt.Option("offline", "Offline: serve only what is loaded in",
                    "For a site with no way out. Nothing is fetched; images are pushed into the cache "
                    + "from a machine that has them."),
            ],
            @default: wanted);

        if (choice == "none")
        {
            a.ImageCache = ImageCache.None;
            return;
        }

        a.ImageCache = choice == "offline" ? ImageCache.Offline : ImageCache.PullThrough;

        a.ImageCacheDomain = _prompt.Text(
            "Hostname for the image cache",
            @default: _existing.Get("IMAGE_CACHE_DOMAIN"),
            note: "A name of its own, such as images.example.com — a registry cannot share a hostname "
                + "with the app. Like the main domain, its DNS record must already point at this server.",
            validate: v =>
            {
                if (!DomainPattern().IsMatch(v))
                {
                    return "That does not look like a hostname. Enter something like images.example.com.";
                }

                return string.Equals(v, a.Domain, StringComparison.OrdinalIgnoreCase)
                    ? $"{v} is already the address of EntKube itself. The cache needs a different name."
                    : null;
            });

        // Generated, never asked for, and never regenerated. The pull password is handed to
        // clusters; a new one on a re-run would leave the cache up and every cluster locked out.
        a.ImageCachePullPassword = _existing.Get("IMAGE_CACHE_PULL_PASSWORD") ?? Secrets.Password();
        a.ImageCachePushPassword = _existing.Get("IMAGE_CACHE_PUSH_PASSWORD") ?? Secrets.Password();
    }

    // ── Admin ────────────────────────────────────────────────────────────────────────────────────

    private void AskAdmin(Answers a)
    {
        _prompt.Section("Administrator");

        a.SeedAdminEmail = _prompt.OptionalText(
            "Email to always grant the Admin role",
            @default: _existing.Get("SEED_ADMIN_EMAIL"),
            note: "Optional but recommended. This address is granted Admin on every startup, which is "
                + "the way back in if the last admin account is lost. You still register the account "
                + "itself through the web UI on first visit — no password is set here. Enter '-' to clear.");

        if (a.SeedAdminEmail is not null && !a.SeedAdminEmail.Contains('@'))
        {
            _prompt.Warn($"'{a.SeedAdminEmail}' does not look like an email address; it is being saved as given.");
        }
    }

    private string? DetectedExposure() => _detected.Exposure switch
    {
        Exposure.LocalPort => "local",
        Exposure.PublicTls => "tls",
        _ => null,
    };

    private string? DetectedDatabase() => _detected.Database switch
    {
        Database.Bundled => "bundled",
        Database.ExternalPostgres => "external",
        Database.Sqlite => "sqlite",
        _ => null,
    };

    private string? DetectedTelemetry() => _detected.TelemetryStorage switch
    {
        TelemetryStorage.BundledMinio => "minio",
        TelemetryStorage.BundledSeaweedFs => "seaweedfs",
        TelemetryStorage.ExternalS3 => "s3",
        TelemetryStorage.LocalDisk => "disk",
        _ => null,
    };

    // Hostname, not a URL: labels of alphanumerics and hyphens, at least two of them. Deliberately
    // loose about TLDs — internal domains are legitimate here and an allowlist would reject them.
    [GeneratedRegex(@"^(?!-)[A-Za-z0-9-]{1,63}(?<!-)(\.(?!-)[A-Za-z0-9-]{1,63}(?<!-))+$")]
    private static partial Regex DomainPattern();
}
