using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using EntKube.Web.Authorization;
using EntKube.Web.Client.Pages;
using EntKube.Web.Components;
using EntKube.Web.Components.Account;
using EntKube.Web.Data;
using EntKube.Web.Services.PublicApi;
using EntKube.Web.Modules;
using EntKube.Web.Data.Modules;
using EntKube.Web.Modules.Composition;
using EntKube.Web.Services;
using EntKube.Web.Services.Agents;
using EntKube.Web.Services.Telemetry;
using EntKube.Web.Services.Tickets;
using EntKube.Web.Services.Tickets.Bridge;
using StackExchange.Redis;

namespace EntKube.Web;

public class Program
{
    /// <summary>
    /// The largest single message a browser may send over a circuit. Sized for a pasted
    /// markdown document rather than for a form field — see the hub configuration below.
    /// </summary>
    public const long MaximumDocumentBytes = 4L * 1024 * 1024;

    public static async Task Main(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        // Add services to the container.
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents()
            .AddAuthenticationStateSerialization();

        // Blazor Server ships a 32 KB ceiling on anything a browser sends over the circuit,
        // which is ample for a form field and far too small for a document. Pasting an
        // architecture guide or a runbook into a knowledge section sent the whole text over
        // the wire, the hub refused the message, and it never reached the server — so it
        // simply did not save, with nothing anywhere to say why.
        //
        // The knowledge base exists to hold exactly those documents (§19 hands them to the
        // customer at off-boarding), so the limit has to fit one. Four megabytes of text is
        // a very long document indeed, and still bounds what a single message from one
        // authenticated circuit can push at us.
        builder.Services.Configure<HubOptions>(
            options => options.MaximumReceiveMessageSize = MaximumDocumentBytes);

        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<IdentityRedirectManager>();
        builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();

        EntKube.Web.Services.Sso.OidcOptions oidcOptions = new();
        builder.Configuration
            .GetSection(EntKube.Web.Services.Sso.OidcOptions.SectionName)
            .Bind(oidcOptions);
        builder.Services.AddSingleton(oidcOptions);

        Microsoft.AspNetCore.Authentication.AuthenticationBuilder authBuilder =
            builder.Services.AddAuthentication(options =>
            {
                options.DefaultScheme = IdentityConstants.ApplicationScheme;
                options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
            });

        // SSO is opt-in and entirely config-driven. With no usable Oidc section no scheme is
        // registered at all, so the login page is unchanged rather than showing a button that
        // leads to a half-configured provider.
        if (oidcOptions.IsUsable)
        {
            authBuilder.AddOpenIdConnect(
                EntKube.Web.Services.Sso.OidcOptions.Scheme, oidcOptions.DisplayName, options =>
                {
                    options.Authority = oidcOptions.Authority;
                    options.ClientId = oidcOptions.ClientId;
                    options.ClientSecret = oidcOptions.ClientSecret;
                    options.RequireHttpsMetadata = oidcOptions.RequireHttpsMetadata;

                    // Authorization code flow with PKCE. The implicit and hybrid flows are
                    // deprecated and leak tokens through the browser's address bar.
                    options.ResponseType = "code";
                    options.UsePkce = true;
                    options.SaveTokens = false;

                    // Sign in to Identity's external scheme so the existing external-login
                    // callback page handles account linking exactly as it does for any other
                    // provider — no second, parallel sign-in path to keep correct.
                    options.SignInScheme = IdentityConstants.ExternalScheme;

                    options.Scope.Clear();
                    options.Scope.Add("openid");
                    options.Scope.Add("profile");
                    options.Scope.Add("email");
                    foreach (string scope in oidcOptions.Scopes)
                    {
                        if (!string.IsNullOrWhiteSpace(scope))
                        {
                            options.Scope.Add(scope.Trim());
                        }
                    }

                    options.GetClaimsFromUserInfoEndpoint = true;
                    options.MapInboundClaims = false;
                    options.TokenValidationParameters.NameClaimType = "name";
                    options.TokenValidationParameters.RoleClaimType = "role";

                    // The groups claim must survive into the principal the callback page reads,
                    // or the group sync has nothing to work from.
                    options.ClaimActions.MapJsonKey(oidcOptions.GroupsClaim, oidcOptions.GroupsClaim);
                    options.ClaimActions.MapJsonKey("email", "email");
                });
        }

        authBuilder.AddIdentityCookies();

        // One call per module; each file holds that module's service registrations.
        // This used to be 188 Add* lines in a row with nothing saying where one subsystem
        // ended and the next began. ModuleMap.Services records which module owns which
        // service, and ModuleCompositionTests holds the two together.
        //
        // Cross-cutting wiring that belongs to no module — presence, the current actor,
        // toasts, kubeconfig materialisation, the backup bundle — stays below.
        builder.Services.AddIdentityModule();
        builder.Services.AddFleetModule();
        builder.Services.AddCatalogModule();
        builder.Services.AddDataServicesModule();
        builder.Services.AddMailModule();
        builder.Services.AddDeliveryModule();
        builder.Services.AddConnectivityModule();
        builder.Services.AddSecretsModule();
        builder.Services.AddTelemetryModule();
        builder.Services.AddCostModule();
        builder.Services.AddSupportModule();
        builder.Services.AddAdvisorModule();

        // The app runs behind the Caddy reverse proxy which terminates TLS. Honor the
        // X-Forwarded-Proto/For headers so the app knows the original request was HTTPS —
        // otherwise Kestrel sees plain HTTP and cookies with the default SameAsRequest policy
        // (the antiforgery cookie, auth cookies) never get the Secure attribute (finding L3).
        // This is the real fix: once the forwarded scheme is honored, those cookies become
        // Secure automatically. (We deliberately do NOT set antiforgery SecurePolicy = Always —
        // that makes the antiforgery system *throw* on any non-SSL request, which would break
        // internal/direct-HTTP traffic and health probes that render antiforgery-bearing pages.)
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            // The middleware only applies X-Forwarded-* when the immediate peer is a trusted
            // source. Kestrel is only reachable via the Caddy proxy (network-isolated), and the
            // proxy's IP isn't fixed (container networking), so trust all sources by adding the
            // 0.0.0.0/0 and ::/0 ranges. (Merely clearing the lists does NOT trust all — the peer
            // then matches nothing and the headers are ignored.) If Kestrel could ever be reached
            // directly, replace these with the proxy's specific subnet to prevent header spoofing.
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(System.Net.IPAddress.Any, 0));
            options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(System.Net.IPAddress.IPv6Any, 0));
        });

        // Force the antiforgery cookie to Secure (finding L3). The default SameAsRequest policy
        // was observed NOT to mark it Secure even when the forwarded scheme is HTTPS, so set it
        // explicitly. This is safe because every real request arrives via Caddy as HTTPS (see
        // ForwardedHeaders above); Always only throws for genuinely non-SSL requests, which the
        // network-isolated deployment does not serve. Keep health probes on a non-rendering
        // endpoint (they hit the pod over plain HTTP and must not trigger antiforgery).
        builder.Services.AddAntiforgery(options => options.Cookie.SecurePolicy = CookieSecurePolicy.Always);

        // Strong HSTS: 1 year, all subdomains, preload-eligible — replaces the framework's
        // 30-day default with no includeSubDomains/preload (security finding L5).
        builder.Services.AddHsts(options =>
        {
            options.MaxAge = TimeSpan.FromDays(365);
            options.IncludeSubDomains = true;
            options.Preload = true;
        });

        // Persist DataProtection keys to a stable location so antiforgery/auth cookies
        // survive container restarts. Without this the keys live in the container's
        // ephemeral filesystem (/app/.aspnet/DataProtection-Keys) and are regenerated on
        // every restart, invalidating all existing cookies and forcing every user to
        // re-authenticate after each deploy.
        //
        // ⭐ WITH MORE THAN ONE INSTANCE THE RING MUST BE SHARED, and this is the defect that
        // breaks a load-balanced deployment second (docs/decomposition.md §9.2). Each container
        // minting its own ring means a request protected by instance A cannot be unprotected by
        // instance B: the antiforgery token on a form POST, the auth cookie, and the OIDC
        // correlation/nonce all stop surviving a hop, so login fails in a way that looks
        // intermittent rather than misconfigured.
        //
        // Two ways to share it, in order of preference:
        //
        //   1. Redis — set ConnectionStrings:Redis. Nothing else to arrange, and it works when
        //      instances are on different hosts. The multiplexer registered here is the same one
        //      Presence:Provider=Redis uses, so a multi-instance install configures one Redis and
        //      gets both.
        //   2. A shared volume — point DataProtection:KeyPath at one RWX mount. Free when every
        //      instance is on one host, which is the docker-compose case, and needs no Redis.
        //
        // ⚠️ SetApplicationName matters as much as the storage and is easy to lose: without a
        // fixed name the purpose string is derived per application, so two instances sharing a
        // ring still could not read each other's payloads.
        string? redisConnection = SharedKeyRing.RedisConnection(builder.Configuration);

        IDataProtectionBuilder dataProtection = builder.Services.AddDataProtection()
            .SetApplicationName("EntKube");

        if (!string.IsNullOrWhiteSpace(redisConnection))
        {
            // Registered here rather than in the presence block below because DataProtection is
            // configured first and needs the instance now. Presence resolves the same singleton,
            // so one connection serves both and neither owns it.
            IConnectionMultiplexer multiplexer = ConnectionMultiplexer.Connect(redisConnection);
            builder.Services.AddSingleton(multiplexer);

            dataProtection.PersistKeysToStackExchangeRedis(multiplexer, "EntKube:DataProtection:Keys");
        }
        else
        {
            string keyRingPath = SharedKeyRing.KeyPath(
                builder.Configuration, builder.Environment.ContentRootPath);
            Directory.CreateDirectory(keyRingPath);
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyRingPath));
        }

        // The database provider is selected based on the "DatabaseProvider" config value.
        // Supported values: "Sqlite" (default for local dev), "Postgres", "SqlServer".
        // Each provider uses its own connection string and DbContext subclass so that
        // migrations are generated and applied independently per provider.

        string? configuredProvider = builder.Configuration.GetValue<string>("DatabaseProvider");
        string databaseProvider = configuredProvider ?? "Sqlite";
        string connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

        // Fail loudly on the silent Sqlite fallback in Production. appsettings.Production.json is
        // gitignored (it can carry secrets), so a clean CI-built image ships only appsettings.json —
        // whose DatabaseProvider default is "Sqlite". If a Production deployment neither bakes in
        // appsettings.Production.json nor injects the config via environment variables, the app would
        // otherwise start quietly against a throwaway Sqlite file at Data/app.db ("can't find its
        // database") instead of the real Postgres/SqlServer. Turn that into an immediate startup error.
        // The trigger is precise: DatabaseProvider unset *anywhere* (configuredProvider is null). Setting
        // DatabaseProvider=Sqlite explicitly opts into Sqlite in Production without tripping this.
        if (builder.Environment.IsProduction()
            && configuredProvider is null
            && string.Equals(databaseProvider, "Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "DatabaseProvider is not configured in the Production environment, so the app fell back to the " +
                "Sqlite dev default (DataSource=Data/app.db). This usually means appsettings.Production.json is " +
                "missing from the image AND no environment variables were injected. Supply the database settings via " +
                "environment variables (DatabaseProvider=Postgres and ConnectionStrings__DefaultConnection=\"Host=...\") " +
                "or a mounted appsettings.Production.json. To intentionally run Sqlite in Production, set " +
                "DatabaseProvider=Sqlite explicitly.");
        }

        // Transparently decrypts a registered cluster's kubeconfig from the vault when the
        // cluster is materialized, so consumers can keep reading cluster.Kubeconfig even
        // though it is no longer a database column. Registered as singletons and attached
        // to every DbContext below (both the derived contexts and the factory-created ones).
        builder.Services.AddSingleton<KubeconfigMaterializationInterceptor>();
        builder.Services.AddSingleton<KubeconfigResolver>();

        // Register both AddDbContext (for Identity/migrations — needs derived type mapping)
        // and a DbContext factory for Blazor Server concurrency safety.
        // A single scoped DbContext is NOT safe in Blazor Server because multiple
        // async operations (different components) can run concurrently on the same circuit.

        switch (databaseProvider)
        {
            case "Postgres":
                builder.Services.AddDbContext<ApplicationDbContext, PostgresApplicationDbContext>((sp, options) =>
                    options.UseNpgsql(connectionString)
                        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
                        .AddInterceptors(sp.GetRequiredService<KubeconfigMaterializationInterceptor>()));
                builder.Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
                    sp => new DelegatingDbContextFactory(() =>
                    {
                        DbContextOptionsBuilder<PostgresApplicationDbContext> opts = new();
                        opts.UseNpgsql(connectionString)
                            .AddInterceptors(sp.GetRequiredService<KubeconfigMaterializationInterceptor>());
                        return new PostgresApplicationDbContext(opts.Options);
                    }));
                break;

            case "SqlServer":
                builder.Services.AddDbContext<ApplicationDbContext, SqlServerApplicationDbContext>((sp, options) =>
                    options.UseSqlServer(connectionString)
                        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
                        .AddInterceptors(sp.GetRequiredService<KubeconfigMaterializationInterceptor>()));
                builder.Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
                    sp => new DelegatingDbContextFactory(() =>
                    {
                        DbContextOptionsBuilder<SqlServerApplicationDbContext> opts = new();
                        opts.UseSqlServer(connectionString)
                            .AddInterceptors(sp.GetRequiredService<KubeconfigMaterializationInterceptor>());
                        return new SqlServerApplicationDbContext(opts.Options);
                    }));
                break;

            default: // "Sqlite"
                builder.Services.AddDbContextFactory<ApplicationDbContext>((sp, options) =>
                    options.UseSqlite(connectionString)
                        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
                        .AddInterceptors(sp.GetRequiredService<KubeconfigMaterializationInterceptor>()));
                break;
        }

        // The per-module contexts, on the same connection and the same migration history.
        // Each exposes only its own module's tables, so a service that takes one cannot
        // query another module's — see docs/decomposition.md and ModuleDbContext.
        builder.Services.AddModuleContexts(databaseProvider, connectionString);

        builder.Services.AddDatabaseDeveloperPageExceptionFilter();

        builder.Services.AddIdentityCore<ApplicationUser>(options =>
            {
                options.SignIn.RequireConfirmedAccount = true;
                options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddSignInManager<TrackingSignInManager>()
            .AddDefaultTokenProviders();

        // Live "online now" presence for the admin users page, fed by a
        // per-circuit handler. Defaults to a process-local in-memory backend;
        // set "Presence:Provider" to "Redis" (with ConnectionStrings:Redis) for
        // cross-instance presence in a multi-instance/HA deployment.
        string presenceProvider = builder.Configuration.GetValue<string>("Presence:Provider") ?? "InMemory";
        if (string.Equals(presenceProvider, "Redis", StringComparison.OrdinalIgnoreCase))
        {
            // ⚠️ The multiplexer is registered where DataProtection is configured, because that
            // runs first and needs the instance immediately. Connecting a second one here would
            // give the installation two connections to the same Redis for no reason, and the
            // presence tracker would not be using the one the key ring depends on.
            if (string.IsNullOrWhiteSpace(redisConnection))
            {
                throw new InvalidOperationException(
                    "Presence:Provider is 'Redis' but no Redis connection string was found " +
                    "(set ConnectionStrings:Redis or Presence:Redis:Configuration).");
            }
            builder.Services.AddSingleton<IPresenceTracker, RedisPresenceTracker>();
            builder.Services.AddPerInstanceWork<PresenceHeartbeatService>();
        }
        else
        {
            builder.Services.AddSingleton<IPresenceTracker, InMemoryPresenceTracker>();
        }
        builder.Services.AddScoped<CircuitHandler, PresenceCircuitHandler>();

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("HasTenantAccess", policy =>
                policy.Requirements.Add(new HasTenantAccessRequirement()));
        });
        builder.Services.AddScoped<IAuthorizationHandler, HasTenantAccessHandler>();

        builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();
        builder.Services.AddHttpClient();
        builder.Services.AddScoped<ToastService>();

        // Vault encryption: the root key is loaded from configuration.
        // In production this should come from a secure source (env var, key vault, etc.)
        string rootKeyBase64 = builder.Configuration.GetValue<string>("Vault:RootKey")
            ?? throw new InvalidOperationException("Vault:RootKey must be configured (32-byte base64-encoded key).");
        byte[] rootKey = Convert.FromBase64String(rootKeyBase64);
        builder.Services.AddSingleton(new VaultEncryptionService(rootKey));

        // The ticket reference in a subject line is signed with a key derived from the same
        // root key: stable for the life of the installation, so a reference we sent a year
        // ago still validates, and never written down anywhere of its own.
        builder.Services.AddSingleton(new TicketReference(rootKey));
        // One long-lived Kubernetes client per cluster, shared by every service that reaches an in-cluster
        // HTTP API through the API-server proxy (Prometheus, Loki, and the in-cluster telemetry querier).
        // These used to build a client per call, so each query paid its own TLS handshake to the API
        // server — a dozen per dashboard render. Singleton: the pool is shared across circuits.

        // Just-in-time customer access.
        //
        // Opt-in, and off unless Jit:PublicBaseUrl is set. The kubeconfig a grant hands out points
        // at that URL, so without it a grant cannot work anyway — and a feature that issues cluster
        // credentials should not come alive because someone deployed a new version. With it unset,
        // the request/approve workflow still exists and refuses at the point of minting, which says
        // what is wrong instead of failing somewhere further along.
        bool jitEnabled = !string.IsNullOrWhiteSpace(builder.Configuration["Jit:PublicBaseUrl"]);

        if (jitEnabled)
        {
            builder.Services.AddScoped<EntKube.Web.Services.Jit.IJitProvisioner,
                EntKube.Web.Services.Jit.KubernetesJitProvisioner>();
        }
        else
        {
            builder.Services.AddScoped<EntKube.Web.Services.Jit.IJitProvisioner,
                EntKube.Web.Services.Jit.NullJitProvisioner>();
        }

        // The provisioner is scoped because it takes the scoped change gate; the upstream pool is a
        // singleton because its whole purpose is to keep connections warm across requests.
        // Short-lived PromQL cache with single-flight: a dashboard render asks the same question from
        // several panels at once, and each one otherwise crosses the WAN on its own.
        builder.Services.AddSingleton(new EntKube.Web.Services.Telemetry.PromQueryCache(
            TimeSpan.FromSeconds(builder.Configuration.GetValue<int?>("Metrics:QueryCacheSeconds") ?? 10)));
        // Telemetry engine: the self-built Lucene/S3 segment engine is the sole backend for logs, traces,
        // and RUM. OTLP/RUM writes go through SegmentTelemetryStore (no per-request DB connection — the
        // Postgres "too many clients" failure that motivated this cannot occur), and queries run over the
        // Lucene index unioned across the active index and the sealed segments on object storage. Metrics
        // are served by Prometheus (apps write there directly). There is no longer a Postgres telemetry
        // store or a per-cluster telemetry DB.
        SegmentEngineOptions segmentOptions = new()
        {
            DataPath = builder.Configuration.GetValue<string>("Telemetry:DataPath") ?? "/app/Data/telemetry",
            RollMaxDocs = builder.Configuration.GetValue<long?>("Telemetry:SegmentMaxDocs") ?? 1_000_000,
            RollMaxAge = TimeSpan.FromMinutes(builder.Configuration.GetValue<int?>("Telemetry:SegmentMaxAgeMinutes") ?? 60),
            RetentionDays = builder.Configuration.GetValue<int?>("Telemetry:RetentionDays") ?? 90,
            ArchiveZstdLevel = builder.Configuration.GetValue<int?>("Telemetry:ArchiveZstdLevel") ?? 19,
            RawSpanRetentionDays = builder.Configuration.GetValue<int?>("Telemetry:RawSpanRetentionDays") ?? 30,
            TraceSampleRatePercent = builder.Configuration.GetValue<int?>("Telemetry:TraceSampleRatePercent") ?? 100,
            TraceKeepMinDurationMs = builder.Configuration.GetValue<double?>("Telemetry:TraceKeepMinDurationMs") ?? 500,
            TieredLogRetention = builder.Configuration.GetValue<bool?>("Telemetry:TieredLogRetention") ?? true,
            VerboseLogRetentionDays = builder.Configuration.GetValue<int?>("Telemetry:VerboseLogRetentionDays") ?? 14,
            // Warm tier: how much of the sealed history stays on local disk rather than being fetched
            // back from object storage. See docs/telemetry-in-cluster.md §3.1.
            WarmRetentionDays = builder.Configuration.GetValue<int?>("Telemetry:WarmRetentionDays") ?? 3,
            WarmMaxBytes = builder.Configuration.GetValue<long?>("Telemetry:WarmMaxBytes") ?? 8L * 1024 * 1024 * 1024,
    MaxCachedReaders = builder.Configuration.GetValue<int?>("Telemetry:MaxCachedReaders") ?? 64,
    ObjectStorageMaxBytes = builder.Configuration.GetValue<long?>("Telemetry:ObjectStorageMaxBytes") ?? 0,
    ObjectStorageTargetPercent = builder.Configuration.GetValue<int?>("Telemetry:ObjectStorageTargetPercent") ?? 90,
            // Watermarks on the disk holding the segments. Lower than the node's 85/70 on purpose: that
            // volume is a PersistentVolume dedicated to telemetry, whereas this one is the management
            // plane's own disk, shared with Postgres, the vault and everything else — so telemetry has to
            // start giving space back long before the disk is in trouble. 70 is what was asked for;
            // reclaiming stops at 60 so the next tick is not immediately over the line again.
            VolumeHighWaterPercent = builder.Configuration.GetValue<int?>("Telemetry:VolumeHighWaterPercent") ?? 70,
            VolumeTargetPercent = builder.Configuration.GetValue<int?>("Telemetry:VolumeTargetPercent") ?? 60,
        };
        builder.Services.AddSingleton(segmentOptions);
        // Per-tenant setting for which StorageLink backs a tenant's telemetry (edited in the tenant's
        // telemetry settings UI) + the per-tenant blob-store factory that resolves it.
        // The segment catalog — the engine's only tie to the management-plane database. Everything behind
        // this interface is Lucene indexes, local files and object storage, which is what lets the same
        // engine run inside a cluster with a SQLite catalog on its PV. See docs/telemetry-in-cluster.md.
        // Telemetry is TENANT-SCOPED: one segment manager per (tenant, signal), created lazily on first
        // ingest/query, each with its own active index, catalog partition, and object storage — no tenant's
        // logs/traces/RUM ever share a segment or a bucket with another's. The registries hold them.
        builder.Services.AddSingleton(sp => new SegmentManagerRegistry<LogSegmentManager>(tenantId =>
            new LogSegmentManager(tenantId,
                sp.GetRequiredService<ISegmentCatalog>(),
                sp.GetRequiredService<TenantBlobStoreFactory>().CreateFor(tenantId),
                segmentOptions, sp.GetRequiredService<ILogger<LogSegmentManager>>())));
        // Verbose (DEBUG/INFO) log tier — its own signal + short retention; the important (WARN+) tier is the
        // LogSegmentManager registry above. LogTierRegistries routes writes/queries between them.
        builder.Services.AddSingleton(sp => new SegmentManagerRegistry<VerboseLogSegmentManager>(tenantId =>
            new VerboseLogSegmentManager(tenantId,
                sp.GetRequiredService<ISegmentCatalog>(),
                sp.GetRequiredService<TenantBlobStoreFactory>().CreateFor(tenantId),
                segmentOptions, sp.GetRequiredService<ILogger<LogSegmentManager>>())));
        builder.Services.AddSingleton(sp => new LogTierRegistries(
            sp.GetRequiredService<SegmentManagerRegistry<LogSegmentManager>>(),
            sp.GetRequiredService<SegmentManagerRegistry<VerboseLogSegmentManager>>(),
            segmentOptions));
        builder.Services.AddSingleton(sp => new SegmentManagerRegistry<SpanSegmentManager>(tenantId =>
            new SpanSegmentManager(tenantId,
                sp.GetRequiredService<ISegmentCatalog>(),
                sp.GetRequiredService<TenantBlobStoreFactory>().CreateFor(tenantId),
                segmentOptions, sp.GetRequiredService<ILogger<SpanSegmentManager>>())));
        builder.Services.AddSingleton(sp => new SegmentManagerRegistry<RumSegmentManager>(tenantId =>
            new RumSegmentManager(tenantId,
                sp.GetRequiredService<ISegmentCatalog>(),
                sp.GetRequiredService<TenantBlobStoreFactory>().CreateFor(tenantId),
                segmentOptions, sp.GetRequiredService<ILogger<RumSegmentManager>>())));
        // Trace-summary index — pre-aggregated per-trace partials fed from span ingest for a fast trace list.
        builder.Services.AddSingleton(sp => new SegmentManagerRegistry<TraceSummarySegmentManager>(tenantId =>
            new TraceSummarySegmentManager(tenantId,
                sp.GetRequiredService<ISegmentCatalog>(),
                sp.GetRequiredService<TenantBlobStoreFactory>().CreateFor(tenantId),
                segmentOptions, sp.GetRequiredService<ILogger<TraceSummarySegmentManager>>())));
        // Reads route per cluster: to the cluster's own in-cluster telemetry node when one is installed,
        // otherwise to the management plane's local segment store. LogQueryService's existing native-vs-Loki
        // decision sits above this and is unchanged — the viewers still see one ILogBackend.
        // See docs/telemetry-in-cluster.md.
        // ⭐ PER-INSTANCE, not singleton — and classifying these as singleton work was a mistake
        // worth recording, because it was silent.
        //
        // A SegmentManagerRegistry holds managers created in THIS process, each owning a Lucene
        // index under this process's DataPath. A sealer seals its own registry. Run it only on the
        // instance that holds singleton work and every other instance ingests into an active index
        // that is never sealed: invisible to every other instance, never uploaded to object
        // storage, never trimmed, and growing until the disk is full. Its final shutdown seal
        // never runs either, so a pod termination strands whatever that instance had buffered.
        //
        // ⚠️ Sealing is also what MAKES telemetry distributed. A sealed segment lands in object
        // storage with its row in the shared catalog, so every instance can read it; an unsealed
        // one is readable only by the process holding it. Sealing on every instance is therefore
        // not a concession to multi-instance — it is the mechanism by which one instance's ingest
        // becomes everyone's data, bounded by RollMaxAge.
        //
        // One seal/retention loop per signal; each iterates that signal's live per-tenant managers.
        builder.Services.AddPerInstanceWork(sp => new SegmentSealService(
            sp.GetRequiredService<SegmentManagerRegistry<LogSegmentManager>>(), segmentOptions,
            sp.GetRequiredService<ILogger<SegmentSealService>>()));
        builder.Services.AddPerInstanceWork(sp => new SegmentSealService(
            sp.GetRequiredService<SegmentManagerRegistry<VerboseLogSegmentManager>>(), segmentOptions,
            sp.GetRequiredService<ILogger<SegmentSealService>>()));
        builder.Services.AddPerInstanceWork(sp => new SegmentSealService(
            sp.GetRequiredService<SegmentManagerRegistry<SpanSegmentManager>>(), segmentOptions,
            sp.GetRequiredService<ILogger<SegmentSealService>>()));
        builder.Services.AddPerInstanceWork(sp => new SegmentSealService(
            sp.GetRequiredService<SegmentManagerRegistry<RumSegmentManager>>(), segmentOptions,
            sp.GetRequiredService<ILogger<SegmentSealService>>()));
        builder.Services.AddPerInstanceWork(sp => new SegmentSealService(
            sp.GetRequiredService<SegmentManagerRegistry<TraceSummarySegmentManager>>(), segmentOptions,
            sp.GetRequiredService<ILogger<SegmentSealService>>()));

        // Each seal loop above bounds one CONSUMER of the disk; this bounds the disk itself. Past the
        // high-water mark it evicts warm copies, then seals the active indexes so those bytes move into
        // the tenant's object storage, and only on a plane with no bucket configured does it fall back to
        // dropping the oldest. Telemetry is held here again (docs/telemetry-central-again.md), so this is
        // the management plane's own disk — and a full one fails ingest for every cluster at once.
        // Per-instance, because the question it answers is about THIS process's configuration:
        // a single leader could not report that the other instances were misconfigured.
        builder.Services.AddPerInstanceWork<SingletonWorkWitness>();

        builder.Services.AddPerInstanceWork(sp => new VolumeGuardService(
            [
                sp.GetRequiredService<SegmentManagerRegistry<LogSegmentManager>>(),
                sp.GetRequiredService<SegmentManagerRegistry<VerboseLogSegmentManager>>(),
                sp.GetRequiredService<SegmentManagerRegistry<SpanSegmentManager>>(),
                sp.GetRequiredService<SegmentManagerRegistry<RumSegmentManager>>(),
                sp.GetRequiredService<SegmentManagerRegistry<TraceSummarySegmentManager>>(),
            ],
            segmentOptions,
            sp.GetRequiredService<ILogger<VolumeGuardService>>()));
        // Configures the in-cluster telemetry components from platform state (bucket, identity, tokens).
        // Real User Monitoring: resolves per-site public keys for the public browser ingest endpoint.
        // The engine resolves cluster→tenant through IClusterTenantResolver; in the management plane that
        // is the DB-backed ClusterTenantResolver (in-cluster it is FixedClusterTenantResolver).
        builder.Services.AddScoped<IClusterTenantResolver>(sp => sp.GetRequiredService<ClusterTenantResolver>());
        // Native telemetry alerting: rules evaluated over logs/spans → incidents via the existing pipeline.
        // Backend-agnostic log facade: routes each cluster to the segment engine (when it has data)
        // or Loki. The log viewers inject this instead of LokiService.
        // Singleton: pools one HTTP handler per distinct OpenStack egress transport.
        // Singleton: owns long-lived `kubectl port-forward` processes to cluster relays.
        // Singleton: an agent link outlives any request or circuit that uses it.

        // Resolved from the already-registered scoped instances rather than constructed again, so a
        // provider and the service that owns the configuration are always the same object.
        builder.Services.AddScoped<IComponentFormValueProvider>(sp => sp.GetRequiredService<OpenLdapService>());
        builder.Services.AddScoped<IComponentFormValueProvider>(sp => sp.GetRequiredService<StalwartService>());
        builder.Services.AddScoped<BackupService>();
        builder.Services.Configure<CertificateDistributionReconcileOptions>(
            builder.Configuration.GetSection("CertificateDistribution"));
        // Singleton so the fetched chart indexes are shared: one repo backs several catalog
        // entries, and a per-scope client would refetch a multi-megabyte index per component.
        // Singleton cache + background sweep: the advisor reads the cache and never forks a
        // server-side dry-run per deployment while rendering a page.
        builder.Services.AddScoped<EntKube.Web.Services.Mail.ISupportMailAnalyst,
            EntKube.Web.Services.Mail.RuleBasedMailAnalyst>();
        builder.Services.AddSingleton<EntKube.Web.Services.Mail.IDnsLookup,
            EntKube.Web.Services.Mail.SystemDnsLookup>();
        builder.Services.AddScoped<EntKube.Web.Services.CurrentActor>();
        // Singleton: its token cache is the point, and a scoped one would mint a token per request.

        // The inbound ticket bridge. One adapter per system, registered as the interface —
        // so adding Ivanti is a class and a line here, which is the whole point of the seam.

        // Fetches support mail into the triage queue. Does nothing until a tenant has
        // configured a mailbox and switched it on.
        builder.Services.AddScoped<EntKube.Web.Services.Rollouts.IRolloutStarter>(
            sp => sp.GetRequiredService<EntKube.Web.Services.Rollouts.RolloutService>());

        builder.Services.AddSingletonWork(sp => sp.GetRequiredService<GitSyncService>());

        builder.Services.AddHttpClient("Notifications", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        // GitHub/GitLab issue links (helpdesk phase 6). A short timeout, and never a redirect
        // followed: a GitLab token travels in a header a redirect would carry wherever it pointed.
        // The memory cache holds each issue's answer for a minute, keyed by tenant and address.
        builder.Services.AddMemoryCache();
        builder.Services.AddHttpClient(EntKube.Web.Services.Tickets.IssueLinkService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        // Dedicated client for external route health probes — short timeout,
        // follows redirects, ignores SSL cert errors for internal/self-signed endpoints.
        // The public API's OpenAPI document. See PublicApiOpenApi for why the scopes matter.
        builder.Services.AddPublicApiOpenApi();

        builder.Services.AddHttpClient("RouteHealth", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        });

        // Headscale REST API client — each call sets a per-request BaseAddress and Bearer token.
        builder.Services.AddHttpClient("HeadscaleApi", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        });

        // Harbor API client: cookies must be disabled so Harbor's gorilla/csrf middleware
        // does not require a CSRF token (CSRF is only enforced when a session cookie is present).
        builder.Services.AddHttpClient("HarborApi", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            UseCookies = false
        });

        WebApplication app = builder.Build();

        // Apply pending migrations automatically on startup.
        // In a containerized or deployed environment the database may not be
        // immediately reachable, so we retry with exponential backoff.

        using (IServiceScope scope = app.Services.CreateScope())
        {
            ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            MigrateWithRetry(db, app.Logger);
            await EnsureAppEnvironmentNamespaceAsync(db, app.Logger);
            await EnsureDeploymentRouteClusterAppliedAtAsync(db, app.Logger);
            await EnsureDeploymentRouteRewritePathAsync(db, app.Logger);
            await EnsureNotificationChannelFiltersAsync(db, app.Logger);
            await EnsureRumSiteAppIdAsync(db, app.Logger);
            await EnsureDeploymentGitUrlAsync(db, app.Logger);
            await EnsureNotificationProviderConfigsAsync(db, app.Logger);
            await EnsureClusterKubeconfigsMigratedAsync(db, scope.ServiceProvider, app.Logger);
            await EnsureImportedTlsSecretsAsCertificatesAsync(scope.ServiceProvider, app.Logger);
            await MoveKnowledgeIntoTheKnowledgeBaseAsync(scope.ServiceProvider, app.Logger);
            await CarryTenantRolesAcrossAsync(scope.ServiceProvider, app.Logger);

            RoleManager<IdentityRole> roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            if (!await roleManager.RoleExistsAsync("Admin"))
                await roleManager.CreateAsync(new IdentityRole("Admin"));

            // If Seed:AdminEmail is set in config, ensure that user gets the Admin role.
            // Useful for bootstrapping a fresh environment or recovering access.
            string? seedAdminEmail = builder.Configuration.GetValue<string>("Seed:AdminEmail");
            if (!string.IsNullOrWhiteSpace(seedAdminEmail))
            {
                UserManager<ApplicationUser> userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                ApplicationUser? adminUser = await userManager.FindByEmailAsync(seedAdminEmail);
                if (adminUser is not null && !await userManager.IsInRoleAsync(adminUser, "Admin"))
                {
                    await userManager.AddToRoleAsync(adminUser, "Admin");
                    app.Logger.LogInformation("Granted Admin role to seeded user {Email}.", seedAdminEmail);
                }
            }
        }

        // Configure the HTTP request pipeline.

        // Must run first: apply X-Forwarded-* from the reverse proxy so the correct scheme/host
        // is visible to HTTPS redirection, HSTS, and cookie Secure decisions downstream (L3).
        app.UseForwardedHeaders();

        // Global security response headers on every response (static assets, errors, and pages).
        // CSP keeps 'unsafe-inline' for scripts/styles because the head renders an inline
        // <script type="importmap"> (Blazor's <ImportMap/>) and the app uses inline style
        // attributes — a nonce-less strict script-src would break module loading. It still
        // restricts scripts to same-origin (blocking attacker-hosted script injection), forbids
        // objects, and locks base-uri/frame-ancestors/form-action (findings L4 + L6). Set
        // Security:EnableCsp=false or override Security:ContentSecurityPolicy to tune per-env.
        // CSP on by default in production; off in Development (avoids dotnet-watch hot-reload
        // friction). Set Security:EnableCsp explicitly to override either way.
        bool enableCsp = app.Configuration.GetValue<bool?>("Security:EnableCsp") ?? !app.Environment.IsDevelopment();
        string cspPolicy = app.Configuration["Security:ContentSecurityPolicy"] ?? string.Join("; ",
            "default-src 'self'",
            "base-uri 'self'",
            "object-src 'none'",
            "frame-ancestors 'self'",
            "frame-src 'self'",
            "form-action 'self'",
            "img-src 'self' data:",
            "font-src 'self' data:",
            "style-src 'self' 'unsafe-inline'",
            // blob: + worker-src for Monaco's web workers (self-hosted under wwwroot/lib/monaco-editor).
            "script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:",
            "worker-src 'self' blob:",
            "connect-src 'self'");

        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                IHeaderDictionary h = context.Response.Headers;
                h["X-Content-Type-Options"] = "nosniff";
                h["Referrer-Policy"] = "strict-origin-when-cross-origin";
                h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
                if (enableCsp) h["Content-Security-Policy"] = cspPolicy;
                return Task.CompletedTask;
            });
            await next();
        });

        if (app.Environment.IsDevelopment())
        {
            app.UseWebAssemblyDebugging();
            app.UseMigrationsEndPoint();
        }
        else
        {
            app.UseExceptionHandler("/Error");
            app.UseHsts();
        }

        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

        // ⚠️ …but only for GET and HEAD, and the numbers below are measured, not reasoned.
        //
        // The middleware above re-runs the pipeline against /not-found while KEEPING THE ORIGINAL
        // METHOD, and /not-found is a Razor @page that serves GET. Blazor's catch-all matches any
        // path for GET, so routing answers 405 for every other verb — and that 405 was then
        // re-executed as a POST, reached antiforgery, and surfaced as a 500:
        //
        //     before            after
        //     GET    404 (22kB page)   404 (22kB page)   ← unchanged, and that is the point
        //     POST   500 (1.5kB)       405 (bodyless)
        //     PUT    405               405
        //     DELETE 405               405
        //
        // A 500 tells a client that mistyped a URL that this server is broken — retry, escalate,
        // page someone — and every scanner POSTing at /wp-login.php put one in the error rate,
        // which is how a real one gets missed. 405 is what routing actually determined.
        //
        // ⚠️ The obvious fix does NOT work: wrapping the line above in `UseWhen(ctx => IsGet…)`
        // removes the 500 and ALSO removes the friendly page, because the re-execute middleware
        // inside a branch does not wrap the main pipeline — measured, GET's body went from 22794
        // bytes to 0. Disabling the feature per request is the documented opt-out and is what
        // ISkipStatusCodePagesMetadata does for an endpoint; this is the same thing for a request
        // that reached no endpoint, which metadata cannot reach by construction.
        app.Use(async (context, next) =>
        {
            if (!HttpMethods.IsGet(context.Request.Method)
                && !HttpMethods.IsHead(context.Request.Method))
            {
                IStatusCodePagesFeature? feature = context.Features.Get<IStatusCodePagesFeature>();
                if (feature is not null) feature.Enabled = false;
            }

            await next(context);
        });
        app.UseHttpsRedirection();

        // Required for the egress agent endpoint to accept its upgrade request;
        // must sit ahead of endpoint execution.
        app.UseWebSockets();

        app.UseAntiforgery();

        app.MapStaticAssets();
        app.MapRazorComponents<EntKube.Web.Components.App>()
            .AddInteractiveServerRenderMode()
            .AddAdditionalAssemblies(typeof(Client._Imports).Assembly);

        // Add additional endpoints required by the Identity /Account Razor components.
        app.MapAdditionalIdentityEndpoints();

        // A ticket attachment, for an agent (docs/helpdesk.md, decision 4). The tenant is taken
        // from the address and the person's access to IT is checked; the attachment is then looked
        // up inside that tenant. Never by attachment id alone — reading the tenant off the row and
        // then checking access to it would make the check vacuous.
        //
        // Always a download, never shown inline, with a content type from an allow-list: a file a
        // customer mailed us must not be able to run as a page in our origin.
        app.MapGet("/tenants/{slug}/support/attachments/{id:guid}", async (
            string slug, Guid id, HttpContext httpContext, TenantService tenants, UserAccessService access,
            TenantRoleService roles, EntKube.Web.Services.Tickets.TicketAttachmentService attachmentService, CancellationToken ct) =>
        {
            string? userId = httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (httpContext.User.Identity?.IsAuthenticated != true || userId is null)
                return Results.Unauthorized();

            Tenant? tenant = await tenants.GetTenantBySlugAsync(slug);
            if (tenant is null || !await access.HasTenantAccessAsync(userId, tenant.Id))
                return Results.NotFound();

            // A member whose role may not read tickets may not read what is attached to them.
            // Refused, rather than not found: they can know the tenant has tickets.
            if (!(await roles.PermissionsForAsync(tenant.Id, userId, ct)).Allows(TenantFeature.SupportTickets, AccessLevel.View))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (await attachmentService.OpenAsync(tenant.Id, id, ct) is not { } file)
                return Results.NotFound();

            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            httpContext.Response.Headers["Content-Security-Policy"] = "sandbox";
            return Results.File(
                file.Content,
                EntKube.Web.Services.Tickets.TicketAttachmentService.ServedContentType(file.Meta.ContentType),
                file.Meta.FileName);
        }).RequireAuthorization();

        // A ticket's file, for the customer portal (docs/helpdesk.md, phase 7). The customer comes
        // from the address and the person must have portal access to it; the service then serves
        // only a stored, customer-visible file on one of that customer's tickets. Anything else is
        // the same 404, so a guessed id says nothing about whether the file exists.
        app.MapGet("/portal/attachments/{customerId:guid}/{id:guid}", async (
            Guid customerId, Guid id, HttpContext httpContext, CustomerAccessService customerAccess,
            EntKube.Web.Services.Tickets.TicketAttachmentService attachmentService, CancellationToken ct) =>
        {
            string? userId = httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (httpContext.User.Identity?.IsAuthenticated != true || userId is null)
                return Results.Unauthorized();

            if (await customerAccess.GetAccessAsync(userId, customerId, ct) is null)
                return Results.NotFound();

            if (await attachmentService.TenantOfCustomerAsync(customerId, ct) is not Guid tenant
                || await attachmentService.OpenForCustomerAsync(tenant, customerId, id, ct) is not { } file)
                return Results.NotFound();

            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            httpContext.Response.Headers["Content-Security-Policy"] = "sandbox";
            return Results.File(
                file.Content,
                EntKube.Web.Services.Tickets.TicketAttachmentService.ServedContentType(file.Meta.ContentType),
                file.Meta.FileName);
        }).RequireAuthorization();

        // The support report's ticket list as .xlsx (docs/helpdesk.md, phase 6). Guarded like an
        // attachment: the tenant from the address, the person's access to it checked first.
        app.MapGet("/tenants/{slug}/support/report.xlsx", async (
            string slug, string from, string to, HttpContext httpContext, TenantService tenants, UserAccessService access,
            TenantRoleService roles, EntKube.Web.Services.Tickets.SupportReportService reports, CancellationToken ct) =>
        {
            string? userId = httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (httpContext.User.Identity?.IsAuthenticated != true || userId is null)
                return Results.Unauthorized();

            Tenant? tenant = await tenants.GetTenantBySlugAsync(slug);
            if (tenant is null || !await access.HasTenantAccessAsync(userId, tenant.Id))
                return Results.NotFound();

            // The export is the reporting page's, and asks for what that page asks for.
            if (!(await roles.PermissionsForAsync(tenant.Id, userId, ct)).Allows(TenantFeature.SupportReporting, AccessLevel.View))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", out DateOnly first) || !DateOnly.TryParseExact(to, "yyyy-MM-dd", out DateOnly last)
                || last < first || last.DayNumber - first.DayNumber > 366)
                return Results.BadRequest("from and to are dates (YYYY-MM-DD), at most a year apart.");

            byte[] xlsx = await reports.ExportAsync(tenant.Id, first, last, ct);
            return Results.File(xlsx, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"tickets-{tenant.Slug}-{first:yyyy-MM-dd}-{last:yyyy-MM-dd}.xlsx");
        }).RequireAuthorization();

        // A personal calendar feed of ticket deadlines (docs/helpdesk.md, phase 4). Anonymous by
        // necessity: a calendar app presents nothing but the address, so the address carries a
        // random 256-bit token, of which only a hash is stored. An unknown token is a plain 404 —
        // nothing says whether it ever existed.
        app.MapGet("/support/calendar/{token}.ics", async (
            string token, EntKube.Web.Services.Tickets.CalendarFeedService feeds, TenantRoleService roles, HttpContext httpContext, CancellationToken ct) =>
        {
            // Read only while its owner may still see tickets there: their role may have changed
            // since they subscribed, and the calendar app will never sign in to find out.
            string? ics = await feeds.FeedAsync(token, DateTime.UtcNow,
                async (tenantId, userId, c) => (await roles.PermissionsForAsync(tenantId, userId, c)).Allows(TenantFeature.SupportTickets, AccessLevel.View),
                ct);
            if (ics is null)
                return Results.NotFound();

            httpContext.Response.Headers.CacheControl = "private, max-age=300";
            return Results.Text(ics, "text/calendar; charset=utf-8");
        }).AllowAnonymous();

        // Backup download — streams a gzip-compressed JSON bundle of the full app state.
        // Requires the Admin role; the bundle contains plaintext secrets so access is restricted.
        app.MapGet("/api/admin/backup", async (BackupService backupService, HttpContext httpContext) =>
        {
            System.Security.Claims.ClaimsPrincipal user = httpContext.User;
            if (user.Identity?.IsAuthenticated != true || !user.IsInRole("Admin"))
                return Results.Forbid();

            string performedBy = user.Identity?.Name ?? user.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? "unknown";
            byte[] data = await backupService.ExportAsync(performedBy);
            string filename = $"entkube-backup-{DateTime.UtcNow:yyyy-MM-dd-HHmmss}.json.gz";
            return Results.File(data, "application/gzip", filename);
        }).RequireAuthorization();

        // Backup restore — accepts a multipart form upload of a .json.gz (or plain .json) bundle.
        app.MapPost("/api/admin/restore", [Microsoft.AspNetCore.Mvc.RequestSizeLimit(50 * 1024 * 1024)]
        async (HttpRequest request, BackupService backupService, HttpContext httpContext) =>
        {
            System.Security.Claims.ClaimsPrincipal user = httpContext.User;
            if (user.Identity?.IsAuthenticated != true || !user.IsInRole("Admin"))
                return Results.Forbid();

            if (!request.HasFormContentType)
                return Results.Redirect("/admin/backup?error=Invalid+request+format.");

            IFormFile? bundle = request.Form.Files["bundle"];
            if (bundle is null || bundle.Length == 0)
                return Results.Redirect("/admin/backup?error=No+file+uploaded.");

            bool wipe = request.Form.TryGetValue("wipe", out Microsoft.Extensions.Primitives.StringValues wipeVal)
                && wipeVal == "true";

            // Resolved before anything runs, outside every catch: a broken registration fails loudly.
            EntKube.Web.Services.Knowledge.KnowledgeMerge knowledgeMerge =
                request.HttpContext.RequestServices.GetRequiredService<EntKube.Web.Services.Knowledge.KnowledgeMerge>();

            try
            {
                await using Stream stream = bundle.OpenReadStream();
                await backupService.ImportAsync(stream, wipe);
            }
            catch (Exception ex)
            {
                // Walk the full exception chain so EF inner exceptions (constraint violations, etc.) are visible.
                var msg = new System.Text.StringBuilder();
                for (Exception? e = ex; e != null; e = e.InnerException)
                {
                    if (msg.Length > 0) msg.Append(" → ");
                    msg.Append(e.Message);
                }
                return Results.Redirect($"/admin/backup?error={Uri.EscapeDataString(msg.ToString())}");
            }

            // The restore is committed. A bundle from before the knowledge merge carries runbook
            // sections and no move ledger: move them now rather than at the next restart — and say
            // separately how that went, because a move that falls short is not a failed restore.
            string moveNote = "";

            try
            {
                List<EntKube.Web.Services.Knowledge.KnowledgeMerge.MoveReport> reports = await knowledgeMerge.MoveAsync();
                int failed = reports.Sum(r => r.Failed);
                int left = reports.Sum(r => Math.Max(r.LeftToMove, 0));

                if (failed > 0 || left > 0)
                {
                    moveNote = $" {failed} runbook section(s) could not be moved into the knowledge base yet; EntKube retries at its next start.";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                app.Logger.LogError(ex, "Moving runbook sections into the knowledge base after a restore did not complete.");
                moveNote = " Moving runbook sections into the knowledge base did not complete; EntKube retries at its next start.";
            }

            return Results.Redirect("/admin/backup?success=" + Uri.EscapeDataString("Restore completed successfully." + moveNote));
        }).RequireAuthorization().DisableAntiforgery();

        // Git webhook endpoint — receives push events from GitHub, Azure DevOps, etc.
        // Route: POST /api/git/webhook/{tenantSlug}
        // No authentication required (public endpoint); signature verification is
        // optional and done per-repo via the vault-stored WEBHOOK_SECRET.
        app.MapPost("/api/git/webhook/{tenantSlug}", async (
            string tenantSlug,
            HttpContext httpContext,
            GitWebhookService webhookService,
            CancellationToken ct) =>
        {
            using StreamReader reader = new(httpContext.Request.Body);
            string body = await reader.ReadToEndAsync(ct);
            string? signature = httpContext.Request.Headers["X-Hub-Signature-256"].FirstOrDefault();

            string result = await webhookService.HandleAsync(tenantSlug, body, signature, ct);
            return Results.Ok(result);
        });

        // Inbound ticket bridge — a customer's own Jira/ServiceNow/Ivanti posts here when
        // their service desk raises something for us.
        // Route: POST /api/tickets/inbound/{connectionId}
        //
        // Unauthenticated in the user sense and authorised by a per-connection shared
        // secret, because the caller is a machine in somebody else's estate. The connection
        // id in the path is not the credential: it is public enough to appear in their
        // configuration screen, so the secret is what decides, and it is compared against a
        // hash we cannot reverse. A request cannot name a customer — the connection already
        // says which one, which is what stops a leaked secret reaching anybody else's
        // tickets.
        app.MapPost("/api/tickets/inbound/{connectionId:guid}", async (
            Guid connectionId,
            HttpContext httpContext,
            TicketBridgeService bridge,
            IDbContextFactory<ApplicationDbContext> dbFactory,
            CancellationToken ct) =>
        {
            const int MaxDelivery = 1024 * 1024;

            string? presented =
                httpContext.Request.Headers["X-EntKube-Token"].FirstOrDefault()
                ?? (httpContext.Request.Headers.Authorization.FirstOrDefault() is string auth
                    && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? auth["Bearer ".Length..]
                        : null);

            using ApplicationDbContext db = await dbFactory.CreateDbContextAsync(ct);

            string? stored = await db.TicketBridgeConnections
                .Where(c => c.Id == connectionId)
                .Select(c => c.SecretHash)
                .FirstOrDefaultAsync(ct);

            // The same answer for a connection that does not exist and a secret that is
            // wrong. Telling them apart would turn this into a way to enumerate customers.
            if (!BridgeSecret.Matches(presented, stored))
            {
                return Results.Unauthorized();
            }

            if (httpContext.Request.ContentLength > MaxDelivery)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            using StreamReader reader = new(httpContext.Request.Body);
            string body = await reader.ReadToEndAsync(ct);

            if (body.Length > MaxDelivery)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            BridgeDelivery delivery = await bridge.DeliverAsync(
                connectionId, body, DateTime.UtcNow, ct);

            // 400 rather than 500 for something we could not read: it is their payload that
            // is wrong, and a 5xx would have them retry it forever.
            return delivery.Accepted
                ? Results.Ok(new
                {
                    accepted = true,
                    ticket = delivery.TicketNumber,
                    created = delivery.Created,
                    detail = delivery.Detail,
                })
                : Results.BadRequest(new { accepted = false, detail = delivery.Detail });
        });

        // OTLP/JSON ingest — the OpenTelemetry Collector's otlphttp exporter (encoding: json) pushes
        // logs to /v1/logs and traces to /v1/traces. Authenticated by a per-cluster HMAC ingest token
        // (Bearer / X-EntKube-Ingest-Key), NOT user identity; the token binds (tenantId, clusterId)
        // which are stamped onto every row. OtlpIngest.ReadAsync handles token/gzip/size-cap/parse and
        // returns 503 (telemetry off), 401 (bad token), 413 (too large), or 400 (unparseable). The
        // collector retries on 5xx and drops on 4xx.
        //
        // LEGACY, and kept only so a cluster that has not been cut over yet keeps recording. Nothing is
        // configured to push here any more: a collector ships to the indexer in its own cluster, whose
        // data EntKube queries in place rather than being sent a copy. Set Telemetry:AcceptDirectIngest
        // to false to close the door for good — reads of what is already stored here keep working, and
        // anything still pushing gets a 410 that says where its data belongs instead of a silent accept.
        bool acceptDirectIngest =
            app.Configuration.GetValue<bool?>("Telemetry:AcceptDirectIngest") ?? true;

        IResult? IngestClosed(ILoggerFactory loggerFactory, HttpContext ctx)
        {
            if (acceptDirectIngest) return null;
            loggerFactory.CreateLogger("OtlpIngest").LogWarning(
                "Refused a direct telemetry push from {Peer}: this management plane does not accept "
                + "cluster telemetry (Telemetry:AcceptDirectIngest is false). Install the EntKube "
                + "Telemetry Indexer on that cluster and re-apply its collector.",
                ctx.Connection.RemoteIpAddress);
            // 410, not 503: Gone is permanent, so the collector DROPS the batch instead of retrying and
            // buffering it until the kubelet kills the pod.
            return Results.StatusCode(StatusCodes.Status410Gone);
        }

        app.MapPost("/ingest/otlp/v1/logs", async (
            HttpContext httpContext, ITelemetryIngest telemetry, IngestTokenService tokens,
            IngestRateLimiter rateLimiter, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            if (IngestClosed(loggerFactory, httpContext) is { } closed) return closed;

            ILogger log = loggerFactory.CreateLogger("OtlpIngest");
            OtlpIngest.Result r = await OtlpIngest.ReadAsync(httpContext, telemetry, tokens, rateLimiter, log, ct);
            if (r.Error is not null) return r.Error;

            using System.Text.Json.JsonDocument doc = r.Doc!;
            List<LogIngestRecord> records;
            try
            {
                records = OtlpLogsParser.Parse(doc);
            }
            catch (Exception ex)
            {
                // Malformed payload — 400 so the collector DROPS it, never a 500 (which it retries forever).
                log.LogWarning(ex, "Failed to parse OTLP logs payload.");
                return Results.BadRequest();
            }
            try
            {
                await telemetry.WriteLogsAsync(r.TenantId, r.ClusterId, records, ct);
            }
            catch (Exception ex)
            {
                // Timestamps are clamped into the partitioned range on write, so the atomic-COPY "no
                // partition" wedge can't happen; a failure here is a genuine DB/transient issue. Return
                // 500 so the collector retries (it buffers) rather than dropping the batch.
                log.LogError(ex, "Failed to persist OTLP logs batch.");
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
            return Results.Json(new { });
        }).DisableAntiforgery();

        app.MapPost("/ingest/otlp/v1/traces", async (
            HttpContext httpContext, ITelemetryIngest telemetry, IngestTokenService tokens,
            IngestRateLimiter rateLimiter, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            if (IngestClosed(loggerFactory, httpContext) is { } closed) return closed;

            ILogger log = loggerFactory.CreateLogger("OtlpIngest");
            OtlpIngest.Result r = await OtlpIngest.ReadAsync(httpContext, telemetry, tokens, rateLimiter, log, ct);
            if (r.Error is not null) return r.Error;

            using System.Text.Json.JsonDocument doc = r.Doc!;
            List<SpanIngestRecord> spans;
            try
            {
                spans = OtlpTracesParser.Parse(doc);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to parse OTLP traces payload.");
                return Results.BadRequest();
            }
            try
            {
                await telemetry.WriteSpansAsync(r.TenantId, r.ClusterId, spans, ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Failed to persist OTLP traces batch.");
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
            return Results.Json(new { });
        }).DisableAntiforgery();

        // Metrics, folded into MetricRollups on the way in (docs/telemetry-central-again.md §3).
        //
        // The same shape as the two above, including the status codes: 400 on an unparseable
        // payload so the collector DROPS it, 500 on a persistence failure so the collector
        // RETRIES it. The two must not be swapped — a 500 for bad JSON is retried for ever, and
        // a 400 for a database blip loses the batch.
        //
        // Accepting a batch while Telemetry:AcceptMetricsIngest is off answers 2xx and writes
        // nothing, rather than refusing: a collector that cannot deliver buffers and retries
        // until the kubelet OOM-kills it, which is a worse failure than discarded metrics while
        // the query side is still being built.
        app.MapPost("/ingest/otlp/v1/metrics", async (
            HttpContext httpContext, ITelemetryIngest telemetry, IngestTokenService tokens,
            IngestRateLimiter rateLimiter, MetricRollupWriter metrics,
            ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            if (IngestClosed(loggerFactory, httpContext) is { } closed) return closed;

            ILogger log = loggerFactory.CreateLogger("OtlpIngest");
            OtlpIngest.Result r = await OtlpIngest.ReadAsync(httpContext, telemetry, tokens, rateLimiter, log, ct);
            if (r.Error is not null) return r.Error;

            using System.Text.Json.JsonDocument doc = r.Doc!;
            List<MetricPoint> points;
            try
            {
                points = OtlpMetricsParser.Parse(doc);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to parse OTLP metrics payload.");
                return Results.BadRequest();
            }
            try
            {
                await metrics.WriteAsync(r.TenantId, r.ClusterId, points, ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Failed to persist OTLP metrics batch.");
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
            return Results.Json(new { });
        }).DisableAntiforgery();

        // The first-party RUM snippet — embedded as <script src="…/rum/v1/rum.js" data-key="…">. Static,
        // cacheable, no per-site templating (the key comes from data-key, the ingest origin from the src).
        app.MapGet("/rum/v1/rum.js", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Text(RumSnippet.Js, "application/javascript; charset=utf-8");
        });

        // Public RUM ingest — the browser snippet POSTs a compact JSON beacon (text/plain to avoid a CORS
        // preflight, or application/json) to /ingest/rum/v1/{publicKey}. UNLIKE the OTLP endpoints there is
        // no secret token (the key ships in client JS); abuse is bounded by the site's Origin allow-list,
        // the per-site rate limiter, and sampling. 503 (off) / 401 (unknown/disabled key) / 403 (origin) /
        // 429 (rate) / 413 (too large) / 400 (unparseable) / 204 (accepted, incl. sampled-out).
        app.MapMethods("/ingest/rum/v1/{key}", ["OPTIONS"], async (
            HttpContext ctx, string key, RumSiteService sites, CancellationToken ct) =>
        {
            // CORS preflight (fetch fallback). Beacons are "simple" requests and never reach here.
            RumSiteInfo? site = await sites.ResolveAsync(key, ct);
            string? origin = ctx.Request.Headers.Origin;
            bool allowed = site is { IsEnabled: true } && RumIngest.OriginAllowed(site.Origins, origin);
            if (allowed && origin is not null)
            {
                SetRumCors(ctx, origin);
                ctx.Response.Headers.AccessControlAllowMethods = "POST, OPTIONS";
                ctx.Response.Headers.AccessControlAllowHeaders = "content-type";
                ctx.Response.Headers.AccessControlMaxAge = "600";
            }
            return Results.NoContent();
        }).DisableAntiforgery();

        app.MapFeedbackEndpoints();

        app.MapPost("/ingest/rum/v1/{key}", async (
            HttpContext httpContext, string key, ITelemetryIngest telemetry, RumSiteService sites,
            IngestRateLimiter rateLimiter, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            ILogger log = loggerFactory.CreateLogger("RumIngest");
            RumIngest.Result r = await RumIngest.ReadAsync(httpContext, key, telemetry, sites, rateLimiter, log, ct);
            if (r.AllowOrigin is not null) SetRumCors(httpContext, r.AllowOrigin);
            if (r.Error is not null) return r.Error;
            if (r.Doc is null) return Results.NoContent();   // sampled out — accepted, not stored

            using System.Text.Json.JsonDocument doc = r.Doc;
            RumIngestParser.RumBatch batch;
            try
            {
                batch = RumIngestParser.Parse(doc);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to parse RUM payload.");
                return Results.BadRequest();
            }
            try
            {
                await telemetry.WriteRumPageViewsAsync(r.TenantId, r.SiteId, batch.PageViews, ct);
                await telemetry.WriteRumErrorsAsync(r.TenantId, r.SiteId, batch.Errors, ct);
                await telemetry.WriteRumResourcesAsync(r.TenantId, r.SiteId, batch.Resources, ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Failed to persist RUM batch.");
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
            return Results.NoContent();
        }).DisableAntiforgery();

        // Egress agents dial in here from customer networks that permit no inbound
        // traffic. Token-authenticated inside the handler, not by the cookie scheme.
        // The JIT access proxy. Authenticated by the grant's own token rather than by a cookie or
        // an API token, so it sits outside the app's normal auth — a customer holding a kubeconfig
        // is not signed in to anything.
        app.Map("/jit/{grantId:guid}/{**path}", async (
            Guid grantId,
            string? path,
            HttpContext http,
            EntKube.Web.Services.Jit.JitProxyService proxy) =>
        {
            await proxy.HandleAsync(http, grantId, path);
        }).AllowAnonymous();

        app.MapAgentEndpoint();

        // Talos machines that start from an image with a cluster's enrolment key ask here for
        // their configuration. The key is checked there; nobody is signed in.
        EntKube.Web.Services.BareMetal.EnrolmentEndpoint.MapEnrolmentEndpoint(app);

        // VM consoles: a cookie-authenticated websocket bridged to KubeVirt's vnc/console subresource.
        // Checks Origin and tenant membership itself — see VirtualMachineConsoleEndpoint.
        app.MapVirtualMachineConsole();
        EntKube.Web.Services.PublicApi.PublicApiEndpoints.MapPublicApi(app);

        // The MCP server, hosted: an agent connects with a URL and an API token. Its tool calls come
        // back through the API above as the caller, so the token's scopes stay the authority.
        EntKube.Web.Services.Mcp.HostedMcpEndpoints.MapHostedMcp(app);

        // ⚠️ THE DOCUMENT IS BEHIND THE SAME TOKEN AS THE API IT DESCRIBES. It is not a
        // secret — it lists routes, not data — but an unauthenticated endpoint on a
        // management plane is a thing to justify rather than a thing to default to, and no
        // caller needs the document before it has a token: every route it describes requires
        // one.
        //
        // RequireApiScope() with no scope means "any live token", which is the right bar: a
        // reader allowed to call nothing in particular may still read what exists.
        //
        // ⚠️ It needs a name like every other route, although it is absent from the document it
        // serves: MapOpenApi's route carries ApiScopeMetadata but has no API description, so it
        // is described nowhere and has no operationId to collide with.
        app.MapOpenApi("/api/v1/openapi.json")
            .RequireApiScope("GetOpenApiDocument");
        EntKube.Web.Services.Scim.ScimEndpoints.MapScim(app);

        app.Run();
    }

    private static void SetRumCors(HttpContext ctx, string origin)
    {
        ctx.Response.Headers.AccessControlAllowOrigin = origin;
        ctx.Response.Headers.Vary = "Origin";
    }

    /// <summary>
    /// Applies all pending EF Core migrations, retrying with exponential backoff.
    /// Throws on final failure so the container exits and the orchestrator restarts it
    /// rather than running with a broken schema.
    /// </summary>
    // One-time idempotent repair: the AddAppEnvironmentNamespace migration was recorded
    // with an empty Up() so the column was never actually created. This adds it if missing.
    private static async Task EnsureAppEnvironmentNamespaceAsync(DbContext db, ILogger logger)
    {
        try
        {
            string? provider = db.Database.ProviderName;
            string? sql = null;
            if (provider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                sql = "ALTER TABLE \"AppEnvironments\" ADD COLUMN IF NOT EXISTS \"Namespace\" text";
            else if (provider == "Microsoft.EntityFrameworkCore.SqlServer")
                sql = "IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'AppEnvironments') AND name = N'Namespace')" +
                      " ALTER TABLE [AppEnvironments] ADD [Namespace] nvarchar(max) NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
                sql = "ALTER TABLE \"AppEnvironments\" ADD COLUMN \"Namespace\" TEXT";

            if (sql is not null)
                await db.Database.ExecuteSqlRawAsync(sql);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Schema repair for AppEnvironments.Namespace skipped or failed.");
        }
    }

    // Ten migration files under Data/Migrations/ were hand-written without their
    // .Designer.cs partial, which is where EF Core puts the [Migration] attribute it
    // discovers them by. Without it they are invisible: `dotnet ef database update`
    // reports success and silently skips them. On a database built from migrations that
    // leaves AppDeployments.GitUrl and the NotificationProviderConfigs table absent, and
    // the app then dies at startup on "no such column: a.GitUrl".
    //
    // These two repairs close the proven gaps idempotently. They are not the real fix —
    // the migrations themselves need their Designer partials regenerated — but that has
    // to be done knowing which databases already carry the schema, and a startup repair
    // is safe either way.

    private static async Task EnsureDeploymentGitUrlAsync(DbContext db, ILogger logger)
    {
        try
        {
            string? provider = db.Database.ProviderName;
            string? sql = null;
            if (provider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                sql = "ALTER TABLE \"AppDeployments\" ADD COLUMN IF NOT EXISTS \"GitUrl\" character varying(2000) NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.SqlServer")
                sql = "IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'AppDeployments') AND name = N'GitUrl')" +
                      " ALTER TABLE [AppDeployments] ADD [GitUrl] nvarchar(2000) NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
                // SQLite has no ADD COLUMN IF NOT EXISTS; a duplicate-column error here
                // means the column already exists, which is the outcome we wanted.
                sql = "ALTER TABLE \"AppDeployments\" ADD COLUMN \"GitUrl\" TEXT NULL";

            if (sql is not null)
                await db.Database.ExecuteSqlRawAsync(sql);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Schema repair for AppDeployments.GitUrl skipped (column likely already present).");
        }
    }

    private static async Task EnsureNotificationProviderConfigsAsync(DbContext db, ILogger logger)
    {
        try
        {
            string? provider = db.Database.ProviderName;
            string? sql = null;
            if (provider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                sql = """
                    CREATE TABLE IF NOT EXISTS "NotificationProviderConfigs" (
                        "Id" uuid NOT NULL CONSTRAINT "PK_NotificationProviderConfigs" PRIMARY KEY,
                        "ProviderType" character varying(30) NOT NULL,
                        "ConfigurationJson" text NOT NULL,
                        "IsEnabled" boolean NOT NULL,
                        "UpdatedAt" timestamp with time zone NOT NULL,
                        "UpdatedByUserId" character varying(450) NULL);
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_NotificationProviderConfigs_ProviderType"
                        ON "NotificationProviderConfigs" ("ProviderType");
                    """;
            else if (provider == "Microsoft.EntityFrameworkCore.SqlServer")
                sql = """
                    IF OBJECT_ID(N'NotificationProviderConfigs', N'U') IS NULL
                    BEGIN
                        CREATE TABLE [NotificationProviderConfigs] (
                            [Id] uniqueidentifier NOT NULL CONSTRAINT [PK_NotificationProviderConfigs] PRIMARY KEY,
                            [ProviderType] nvarchar(30) NOT NULL,
                            [ConfigurationJson] nvarchar(max) NOT NULL,
                            [IsEnabled] bit NOT NULL,
                            [UpdatedAt] datetime2 NOT NULL,
                            [UpdatedByUserId] nvarchar(450) NULL);
                        CREATE UNIQUE INDEX [IX_NotificationProviderConfigs_ProviderType]
                            ON [NotificationProviderConfigs] ([ProviderType]);
                    END
                    """;
            else if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
                sql = """
                    CREATE TABLE IF NOT EXISTS "NotificationProviderConfigs" (
                        "Id" TEXT NOT NULL CONSTRAINT "PK_NotificationProviderConfigs" PRIMARY KEY,
                        "ProviderType" TEXT NOT NULL,
                        "ConfigurationJson" TEXT NOT NULL,
                        "IsEnabled" INTEGER NOT NULL,
                        "UpdatedAt" TEXT NOT NULL,
                        "UpdatedByUserId" TEXT NULL);
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_NotificationProviderConfigs_ProviderType"
                        ON "NotificationProviderConfigs" ("ProviderType");
                    """;

            if (sql is not null)
                await db.Database.ExecuteSqlRawAsync(sql);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Schema repair for NotificationProviderConfigs skipped or failed.");
        }
    }

    private static async Task EnsureDeploymentRouteClusterAppliedAtAsync(DbContext db, ILogger logger)
    {
        try
        {
            string? provider = db.Database.ProviderName;
            string? sql = null;
            if (provider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                sql = "ALTER TABLE \"AppDeploymentRoutes\" ADD COLUMN IF NOT EXISTS \"ClusterAppliedAt\" timestamp with time zone NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.SqlServer")
                sql = "IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'AppDeploymentRoutes') AND name = N'ClusterAppliedAt')" +
                      " ALTER TABLE [AppDeploymentRoutes] ADD [ClusterAppliedAt] datetimeoffset NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
                sql = "ALTER TABLE \"AppDeploymentRoutes\" ADD COLUMN \"ClusterAppliedAt\" TEXT NULL";

            if (sql is not null)
                await db.Database.ExecuteSqlRawAsync(sql);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Schema repair for AppDeploymentRoutes.ClusterAppliedAt skipped or failed.");
        }
    }

    private static async Task EnsureDeploymentRouteRewritePathAsync(DbContext db, ILogger logger)
    {
        try
        {
            string? provider = db.Database.ProviderName;
            string? sql = null;
            if (provider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                sql = "ALTER TABLE \"AppDeploymentRoutes\" ADD COLUMN IF NOT EXISTS \"RewritePath\" character varying(200) NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.SqlServer")
                sql = "IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'AppDeploymentRoutes') AND name = N'RewritePath')" +
                      " ALTER TABLE [AppDeploymentRoutes] ADD [RewritePath] nvarchar(200) NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
                sql = "ALTER TABLE \"AppDeploymentRoutes\" ADD COLUMN \"RewritePath\" TEXT NULL";

            if (sql is not null)
                await db.Database.ExecuteSqlRawAsync(sql);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Schema repair for AppDeploymentRoutes.RewritePath skipped or failed.");
        }
    }

    // Adds RumSites.AppId (nullable) so RUM sites can be owned by an app and scoped to that app's
    // customer in the portal. Idempotent per provider; a nullable column needs no default/backfill.
    private static async Task EnsureRumSiteAppIdAsync(DbContext db, ILogger logger)
    {
        try
        {
            string? provider = db.Database.ProviderName;
            string? sql = null;
            if (provider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                sql = "ALTER TABLE \"RumSites\" ADD COLUMN IF NOT EXISTS \"AppId\" uuid NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.SqlServer")
                sql = "IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'RumSites') AND name = N'AppId')" +
                      " ALTER TABLE [RumSites] ADD [AppId] uniqueidentifier NULL";
            else if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
                sql = "ALTER TABLE \"RumSites\" ADD COLUMN \"AppId\" TEXT NULL";

            if (sql is not null)
                await db.Database.ExecuteSqlRawAsync(sql);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Schema repair for RumSites.AppId skipped or failed.");
        }
    }

    private static async Task EnsureNotificationChannelFiltersAsync(DbContext db, ILogger logger)
    {
        try
        {
            string? provider = db.Database.ProviderName;
            if (provider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"NotificationChannels\" ADD COLUMN IF NOT EXISTS \"AcknowledgeFilter\" character varying(30) NOT NULL DEFAULT 'All'");
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"NotificationChannels\" ADD COLUMN IF NOT EXISTS \"FiringFilter\" character varying(30) NOT NULL DEFAULT 'All'");
            }
            else if (provider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                await db.Database.ExecuteSqlRawAsync(
                    "IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'NotificationChannels') AND name = N'AcknowledgeFilter')" +
                    " ALTER TABLE [NotificationChannels] ADD [AcknowledgeFilter] nvarchar(30) NOT NULL DEFAULT 'All'");
                await db.Database.ExecuteSqlRawAsync(
                    "IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'NotificationChannels') AND name = N'FiringFilter')" +
                    " ALTER TABLE [NotificationChannels] ADD [FiringFilter] nvarchar(30) NOT NULL DEFAULT 'All'");
            }
            else if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"NotificationChannels\" ADD COLUMN \"AcknowledgeFilter\" TEXT NOT NULL DEFAULT 'All'");
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"NotificationChannels\" ADD COLUMN \"FiringFilter\" TEXT NOT NULL DEFAULT 'All'");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Schema repair for NotificationChannels filters skipped or failed (columns may already exist).");
        }
    }

    /// <summary>
    /// One-time data migration: moves each registered cluster's plaintext kubeconfig out of the
    /// legacy <c>KubernetesClusters.Kubeconfig</c> column and into the encrypted tenant vault
    /// (as a <see cref="VaultSecretType.Kubeconfig"/> secret), setting each cluster's
    /// <c>KubeconfigSecretId</c>. Once every cluster has been migrated, the legacy column is dropped.
    ///
    /// This runs in application code (not the EF migration) because encryption requires the tenant's
    /// unsealed DEK. It is idempotent: on a database whose column has already been dropped it is a
    /// no-op, and it only drops the column after confirming no cluster still holds an unmigrated
    /// plaintext kubeconfig — so a partial failure keeps the column for the next startup.
    /// </summary>
    // One-time/idempotent: secrets imported before TLS detection existed are sitting in the
    // vault as separate opaque keys (tls.crt + tls.key). Merge each such group into a single
    // readable Certificate secret so it shows expiry and syncs as kubernetes.io/tls.
    /// <summary>
    /// Release B of the knowledge merge (docs/helpdesk.md, phase 11): moves each application's
    /// runbook sections into the knowledge base — once, claimed by the move ledger, safe on several
    /// instances. Each section is its own transaction; a failure is logged and retried next start,
    /// and never fails this one. The service is resolved outside the catch, so a broken registration
    /// fails loudly. Release C drops the old tables only once every installation logs 0 left to move.
    /// </summary>
    private static async Task MoveKnowledgeIntoTheKnowledgeBaseAsync(IServiceProvider services, ILogger logger)
    {
        EntKube.Web.Services.Knowledge.KnowledgeMerge merge = services.GetRequiredService<EntKube.Web.Services.Knowledge.KnowledgeMerge>();

        try
        {
            foreach (EntKube.Web.Services.Knowledge.KnowledgeMerge.MoveReport r in await merge.MoveAsync())
            {
                logger.Log(r.Failed > 0 || r.LeftToMove > 0 ? Microsoft.Extensions.Logging.LogLevel.Warning : Microsoft.Extensions.Logging.LogLevel.Information,
                    "Knowledge merge, tenant {Tenant}: {Moved} section(s) moved, {Already} moved by another instance, {Failed} failed, "
                    + "{Diverged} changed on an older EntKube carried across as history; {Left} section(s) left to move.",
                    r.TenantSlug, r.Moved, r.AlreadyMoved, r.Failed, r.Diverged, r.LeftToMove);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The knowledge merge did not complete; the sections not moved stay where they were and are retried next start.");
        }
    }

    /// <summary>
    /// Role permissions are enforced from this build on. Roles from before that are carried across
    /// once, so that nobody loses what they could already do; one line per tenant says what was
    /// granted, so an administrator knows which roles to tighten. The service is resolved outside
    /// the catch, so a broken registration fails loudly; a failed carry-across is retried next start.
    /// </summary>
    private static async Task CarryTenantRolesAcrossAsync(IServiceProvider services, ILogger logger)
    {
        TenantRoleService roles = services.GetRequiredService<TenantRoleService>();

        try
        {
            foreach (RolePermissionUpgrade u in await roles.CarryRolesAcrossAsync())
            {
                // Two kinds of role reach here: ones from before enforcement, granted the most on
                // every support and customer permission because membership used to allow all of
                // it, and ones from the first enforcement release, whose knowledge-base editors
                // move from Edit to Manage. Either way, nobody can do less than before.
                logger.LogInformation(
                    "Role permissions, tenant {Tenant}: {Roles} role(s) carried across to the rules this build enforces, "
                    + "keeping what their members could already do; {KnowledgeBase}. Tighten them under Admin → Roles.",
                    u.TenantName, u.Roles,
                    u.KnowledgeBaseEditorsKept
                        ? "the knowledge-base editors chosen before enforcement keep running it and everyone else reads"
                        : "knowledge-base editors keep running it");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Tenant roles were not carried across to enforced permissions; it is retried next start.");
        }
    }

    private static async Task EnsureImportedTlsSecretsAsCertificatesAsync(
        IServiceProvider services, ILogger logger)
    {
        try
        {
            VaultService vault = services.GetRequiredService<VaultService>();
            int converted = await vault.ConvertImportedTlsSecretsToCertificatesAsync();
            if (converted > 0)
            {
                logger.LogInformation("Merged {Count} imported TLS secret(s) into certificate secrets.", converted);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TLS-secret to certificate backfill failed; leaving secrets as-is.");
        }
    }

    private static async Task EnsureClusterKubeconfigsMigratedAsync(
        ApplicationDbContext db, IServiceProvider services, ILogger logger)
    {
        string? provider = db.Database.ProviderName;

        try
        {
            // If the legacy column is already gone (fresh DB or previously migrated), nothing to do.
            if (!await LegacyKubeconfigColumnExistsAsync(db, provider))
            {
                return;
            }

            List<(Guid Id, Guid TenantId, string? ContextName, string ApiServerUrl, string Kubeconfig)> rows =
                await ReadLegacyKubeconfigsAsync(db, provider);

            if (rows.Count > 0)
            {
                VaultService vault = services.GetRequiredService<VaultService>();
                logger.LogInformation("Migrating {Count} cluster kubeconfig(s) into the vault.", rows.Count);

                foreach ((Guid id, Guid tenantId, string? contextName, string apiServerUrl, string kubeconfig) in rows)
                {
                    try
                    {
                        KubeconfigBundle bundle = new()
                        {
                            ConfigYaml = kubeconfig,
                            ContextName = contextName,
                            ApiServerUrl = apiServerUrl,
                        };

                        (bool ok, string? error, _) = await vault.SetClusterKubeconfigAsync(
                            tenantId, id, bundle, updatedBy: "system:migration");
                        if (!ok)
                        {
                            logger.LogWarning("Kubeconfig migration for cluster {ClusterId} failed: {Error}", id, error);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Kubeconfig migration for cluster {ClusterId} threw.", id);
                    }
                }
            }

            // Only drop the legacy column once nothing is left unmigrated.
            long remaining = await CountUnmigratedKubeconfigsAsync(db, provider);
            if (remaining == 0)
            {
                await db.Database.ExecuteSqlRawAsync(DropLegacyKubeconfigColumnSql(provider));
                logger.LogInformation("Dropped legacy plaintext KubernetesClusters.Kubeconfig column after vault migration.");
            }
            else
            {
                logger.LogWarning(
                    "{Count} cluster kubeconfig(s) remain unmigrated; keeping the legacy column for the next startup.",
                    remaining);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Cluster kubeconfig vault migration skipped or failed.");
        }
    }

    private static async Task<bool> LegacyKubeconfigColumnExistsAsync(ApplicationDbContext db, string? provider)
    {
        // CAST to BIGINT so the scalar reads back as long on every provider — SQL Server's COUNT(*)
        // is int, which would otherwise fail SqlQueryRaw<long> and (being caught) silently skip the
        // whole migration, leaving clusters unmigrated and the legacy column in place. EF Core maps a
        // scalar SqlQuery result to a column named "Value", so the projection must be aliased as such.
        string sql = provider switch
        {
            "Npgsql.EntityFrameworkCore.PostgreSQL" =>
                "SELECT CAST(COUNT(*) AS BIGINT) AS \"Value\" FROM information_schema.columns WHERE table_name = 'KubernetesClusters' AND column_name = 'Kubeconfig'",
            "Microsoft.EntityFrameworkCore.SqlServer" =>
                "SELECT CAST(COUNT(*) AS BIGINT) AS \"Value\" FROM sys.columns WHERE object_id = OBJECT_ID(N'KubernetesClusters') AND name = N'Kubeconfig'",
            _ => // Sqlite
                "SELECT CAST(COUNT(*) AS BIGINT) AS \"Value\" FROM pragma_table_info('KubernetesClusters') WHERE name = 'Kubeconfig'",
        };

        return await db.Database.SqlQueryRaw<long>(sql).SingleAsync() > 0;
    }

    private static async Task<long> CountUnmigratedKubeconfigsAsync(ApplicationDbContext db, string? provider)
    {
        // A cluster is "unmigrated" if it still has a plaintext kubeconfig but no vault secret yet.
        string col = provider == "Microsoft.EntityFrameworkCore.SqlServer" ? "[{0}]" : "\"{0}\"";
        string table = string.Format(col, "KubernetesClusters");
        string kubeconfig = string.Format(col, "Kubeconfig");
        string secretId = string.Format(col, "KubeconfigSecretId");
        // CAST to BIGINT + alias "Value" for cross-provider scalar typing (see LegacyKubeconfigColumnExistsAsync).
        string sql = $"SELECT CAST(COUNT(*) AS BIGINT) AS \"Value\" FROM {table} WHERE {kubeconfig} IS NOT NULL AND {secretId} IS NULL";

        return await db.Database.SqlQueryRaw<long>(sql).SingleAsync();
    }

    private static string DropLegacyKubeconfigColumnSql(string? provider) => provider switch
    {
        "Microsoft.EntityFrameworkCore.SqlServer" => "ALTER TABLE [KubernetesClusters] DROP COLUMN [Kubeconfig]",
        _ => "ALTER TABLE \"KubernetesClusters\" DROP COLUMN \"Kubeconfig\"",
    };

    private static async Task<List<(Guid, Guid, string?, string, string)>> ReadLegacyKubeconfigsAsync(
        ApplicationDbContext db, string? provider)
    {
        string col = provider == "Microsoft.EntityFrameworkCore.SqlServer" ? "[{0}]" : "\"{0}\"";
        string sql =
            $"SELECT {string.Format(col, "Id")}, {string.Format(col, "TenantId")}, " +
            $"{string.Format(col, "ContextName")}, {string.Format(col, "ApiServerUrl")}, " +
            $"{string.Format(col, "Kubeconfig")} FROM {string.Format(col, "KubernetesClusters")} " +
            $"WHERE {string.Format(col, "Kubeconfig")} IS NOT NULL " +
            $"AND {string.Format(col, "KubeconfigSecretId")} IS NULL";

        List<(Guid, Guid, string?, string, string)> rows = [];

        System.Data.Common.DbConnection conn = db.Database.GetDbConnection();
        bool wasClosed = conn.State != System.Data.ConnectionState.Open;
        if (wasClosed)
        {
            await conn.OpenAsync();
        }

        try
        {
            using System.Data.Common.DbCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using System.Data.Common.DbDataReader reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add((
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4)));
            }
        }
        finally
        {
            if (wasClosed)
            {
                await conn.CloseAsync();
            }
        }

        return rows;
    }

    /// <summary>
    /// Runs the reconcile-and-migrate under a database lock, so two instances starting together
    /// do not both do it.
    ///
    /// <para>⭐ <b>The retry loop below already made a concurrent <c>Migrate()</c> survivable by
    /// accident</b> — the loser fails, backs off, and finds nothing pending on its next attempt.
    /// What it does not protect is <see cref="MigrationReconciler.Reconcile"/>, which runs FIRST
    /// and compares the live schema against the history table. Two of those interleaving can have
    /// one instance stamping a migration as applied while the other is still creating its objects,
    /// and the reconciler's whole job is to act when those two disagree. Production has no
    /// database console (docs/decomposition.md §9.3), so a schema it leaves in a half-decided
    /// state is the worst outcome in the audit.</para>
    ///
    /// <para>⚠️ The lock is held across BOTH steps, not just the migrate. Reconcile-then-migrate is
    /// one decision; locking only the second half would leave exactly the race worth preventing.</para>
    ///
    /// <para><b>Per provider, because there is no portable answer:</b> Postgres takes a session
    /// advisory lock, SQL Server <c>sp_getapplock</c> with a Session owner, and SQLite takes
    /// nothing — it is a single file used as the local-development fallback, and a second process
    /// sharing one SQLite file is not a deployment this supports. A provider nobody has taught
    /// this method runs unlocked and says so at warning level rather than silently.</para>
    ///
    /// <para>⚠️ Both locks are released by the connection closing, which is the property that
    /// matters: an instance killed mid-migration cannot leave the next one waiting forever.</para>
    /// </summary>
    private static void MigrateWithRetry(DbContext db, ILogger logger)
    {
        System.Data.Common.DbConnection connection = db.Database.GetDbConnection();
        bool wasClosed = connection.State != System.Data.ConnectionState.Open;

        if (wasClosed)
        {
            connection.Open();
        }

        bool locked = TryTakeMigrationLock(connection, db.Database.ProviderName, logger);

        try
        {
            MigrateWithRetryCore(db, logger);
        }
        finally
        {
            if (locked)
            {
                ReleaseMigrationLock(connection, db.Database.ProviderName, logger);
            }

            if (wasClosed)
            {
                connection.Close();   // also releases either lock, belt and braces
            }
        }
    }

    private static bool TryTakeMigrationLock(
        System.Data.Common.DbConnection connection, string? provider, ILogger logger)
    {
        string? acquire = MigrationLock.TryAcquireSql(provider);

        if (acquire is null)
        {
            // ⚠️ Two different silences, and only one is fine. SQLite is a single file used as the
            // local-development fallback and genuinely needs nothing; anything else reaching here
            // is a provider nobody taught this method, and running the reconciler unlocked is a
            // thing an operator should be told about rather than discover.
            if (!MigrationLock.NeedsNoLock(provider))
            {
                logger.LogWarning(
                    "No migration lock is implemented for provider {Provider}; migrating unlocked. "
                    + "Two instances starting together could reconcile the schema concurrently.",
                    provider);
            }

            return false;
        }

        // Bounded rather than indefinite: a wedged holder should surface as a failed start the
        // orchestrator can restart, not as an instance that hangs with no further log line.
        TimeSpan budget = TimeSpan.FromMinutes(5);
        DateTime deadline = DateTime.UtcNow + budget;
        int waited = 0;

        while (DateTime.UtcNow < deadline)
        {
            using (System.Data.Common.DbCommand cmd = connection.CreateCommand())
            {
                cmd.CommandText = acquire;

                if (MigrationLock.WasGranted(cmd.ExecuteScalar()))
                {
                    if (waited > 0)
                    {
                        logger.LogInformation(
                            "Took the migration lock after waiting {Waited}s for another instance.",
                            waited);
                    }

                    return true;
                }
            }

            if (waited == 0)
            {
                logger.LogInformation(
                    "Another instance is migrating; waiting up to {Budget} minutes for it to finish.",
                    budget.TotalMinutes);
            }

            Thread.Sleep(2000);
            waited += 2;
        }

        // Deliberately loud and fatal: proceeding would run the reconciler against a schema
        // somebody else is in the middle of changing.
        logger.LogCritical(
            "Could not take the migration lock within {Budget} minutes. Terminating rather than "
            + "reconciling a schema another instance is changing.", budget.TotalMinutes);

        throw new InvalidOperationException(
            "Timed out waiting for the migration lock held by another EntKube instance.");
    }

    private static void ReleaseMigrationLock(
        System.Data.Common.DbConnection connection, string? provider, ILogger logger)
    {
        string? release = MigrationLock.ReleaseSql(provider);
        if (release is null) return;

        try
        {
            using System.Data.Common.DbCommand cmd = connection.CreateCommand();
            cmd.CommandText = release;
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            // Not fatal: closing the connection releases it anyway. Logged because a failure here
            // means the connection is already in a state worth knowing about.
            logger.LogWarning(ex, "Releasing the migration lock failed; the connection close will free it.");
        }
    }

    private static void MigrateWithRetryCore(DbContext db, ILogger logger)
    {
        int maxRetries = 10;
        int delayMs = 1000;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                // A migration whose objects exist but whose history row does not will fail here on
                // every start, forever, and the fix is SQL nobody has to hand in production. So the
                // schema and the history table are brought back into agreement first.
                MigrationReconciler.Reconcile(db, logger);

                IEnumerable<string> pending = db.Database.GetPendingMigrations().ToList();
                if (pending.Any())
                    logger.LogInformation("Applying {Count} pending migration(s): {Migrations}",
                        pending.Count(), string.Join(", ", pending));

                db.Database.Migrate();
                logger.LogInformation("Database migrations applied successfully.");
                return;
            }
            catch (SchemaReconciliationException)
            {
                // Not the database being slow to come up — a schema only a person can settle.
                // Retrying delays the report by a minute and changes nothing.
                throw;
            }
            catch (Exception ex) when (attempt < maxRetries)
            {
                logger.LogWarning(ex, "Migration attempt {Attempt}/{Max} failed. Retrying in {Delay}ms...",
                    attempt, maxRetries, delayMs);
                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs * 2, 16_000);
            }
        }

        // Final attempt — let the exception propagate so the container exits cleanly
        // and the orchestrator restarts it rather than serving traffic with a bad schema.
        logger.LogCritical("All {Max} migration attempts failed. Terminating.", maxRetries);
        db.Database.Migrate();
    }
}

/// <summary>
/// A simple IDbContextFactory adapter that uses a delegate to create DbContext instances.
/// Needed because AddDbContextFactory doesn't support derived DbContext types the way
/// AddDbContext does with its TContext/TImplementation overload.
/// </summary>
file sealed class DelegatingDbContextFactory(Func<ApplicationDbContext> factory) : IDbContextFactory<ApplicationDbContext>
{
    public ApplicationDbContext CreateDbContext() => factory();
}
