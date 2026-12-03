using EntKube.Web.Data;
using EntKube.Web.Data.Modules;
using EntKube.Web.Services.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

/// <summary>
/// Registers a catalog component onto a cluster from a set of form-field values —
/// the same operation the Components tab performs when an operator picks a catalog
/// entry, fills the form and clicks "Add". It merges form values into the Helm
/// values YAML, stores secret-marked fields in the vault, and wires up the
/// component-specific side configuration (Keycloak DB, Harbor DB/S3, Loki/Mimir/
/// Tempo S3, plus their external routes).
///
/// Both the interactive UI (ClusterDetail) and the blueprint bootstrap runner call
/// this so a bootstrapped component is configured identically to a hand-added one.
/// Registration only creates the component record + side config; the actual Helm
/// install is driven separately by <see cref="ComponentInstallOrchestrator"/>.
/// </summary>
public class CatalogComponentRegistrar(
    IDbContextFactory<CatalogDbContext> dbFactory,
    ComponentLifecycleService lifecycleService,
    VaultService vaultService,
    KeycloakService keycloakService,
    HarborService harborService,
    OpenLdapService openLdapService,
    StalwartService stalwartService,
    LokiService lokiService,
    MimirService mimirService,
    TempoService tempoService,
    EntKube.Web.Services.Dr.VeleroService veleroService,
    EntKubeTelemetryService entKubeTelemetryService,
    ExternalRouteService routeService,
    IngestTokenService ingestTokens,
    IConfiguration configuration,
    ILogger<CatalogComponentRegistrar> logger)
{
    /// <summary>
    /// Registers (or, if already present, re-configures) the given catalog entry on a
    /// cluster using the supplied form-field values (keyed by
    /// <see cref="ComponentFormField.Key"/>). This is an <b>upsert</b>: a fresh
    /// bootstrap creates the component, while a blueprint-update run re-applies the
    /// latest values/version to the existing component (which is then upgraded in place
    /// by the install orchestrator's <c>helm upgrade --install</c>). Optional overrides
    /// let a blueprint supply an environment-specific namespace / release name.
    /// Returns the component record.
    /// </summary>
    public async Task<ClusterComponent> ApplyAsync(
        Guid clusterId,
        Guid tenantId,
        CatalogEntry entry,
        IReadOnlyDictionary<string, string> formValues,
        string? namespaceOverride = null,
        string? releaseNameOverride = null,
        CancellationToken ct = default)
    {
        // Load the currently-installed components so value merging can resolve
        // cluster-wide facts (e.g. the ingress Gateway for letsencrypt-issuer), and
        // so we can detect whether this component already exists (update vs create).
        List<ClusterComponent> existing;
        using (CatalogDbContext db = dbFactory.CreateDbContext())
        {
            existing = await db.ClusterComponents
                .Where(c => c.ClusterId == clusterId)
                .ToListAsync(ct);
        }

        // The component's stable identity on a cluster is its Name, which
        // ToRegistration sets to the catalog key.
        ClusterComponent? current = existing.FirstOrDefault(c => c.Name == entry.Key);

        // The telemetry collector's ingest URL + token are derivable from the control plane, and a
        // collector installed without them looks healthy while dropping every batch. Fill them in rather
        // than leaving REPLACE_WITH_* placeholders for a blueprint (which has no operator to type them).
        Dictionary<string, string> values = new(formValues);
        // The management plane is the destination again (docs/telemetry-central-again.md), and its address
        // comes from configuration rather than from anything installed on the cluster.
        TelemetryIngestDefaults.ApplyTo(entry, values, clusterId, tenantId, ingestTokens, configuration);

        // The query component federates from the indexer's Service, whose name carries that indexer's
        // release name — so it cannot come from a catalog literal without being wrong for any release the
        // operator names differently, including the default one. Retired, so this only ever runs for a
        // querier that is already installed.
        EntKubeTelemetryService.ApplyIndexerUrlDefault(
            entry, values, await entKubeTelemetryService.GetInClusterIndexerUrlAsync(tenantId, clusterId));
        formValues = values;

        string mergedValues = MergeFormValues(entry, formValues, existing);
        string? helmValues = string.IsNullOrWhiteSpace(mergedValues) ? null : mergedValues;

        ClusterComponent component;
        if (current is not null)
        {
            // Update path — refresh values + chart version/repo to the blueprint's latest.
            component = await lifecycleService.UpdateConfigurationAsync(
                tenantId, current.Id, helmValues, entry.HelmChartVersion, entry.HelmRepoUrl, ct: ct);
        }
        else
        {
            ComponentRegistration registration = ComponentCatalog.ToRegistration(entry);
            if (!string.IsNullOrWhiteSpace(namespaceOverride))
            {
                registration.Namespace = namespaceOverride.Trim();
            }
            if (!string.IsNullOrWhiteSpace(releaseNameOverride))
            {
                registration.ReleaseName = releaseNameOverride.Trim();
            }
            registration.HelmValues = helmValues;
            component = await lifecycleService.RegisterComponentAsync(tenantId, clusterId, registration, ct);
        }

        await SaveSecretFieldsToVaultAsync(tenantId, component.Id, entry, formValues, component.Namespace);
        await SaveKeycloakConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveHarborConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveOpenLdapConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveMailConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveLokiConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveMimirConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveTempoConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveVeleroConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveEntKubeTelemetryConfigIfNeededAsync(tenantId, component.Id, formValues, entry);
        await SaveWgEasyConfigIfNeededAsync(tenantId, component.Id, formValues, entry);

        return component;
    }

    /// <summary>
    /// Builds the merged Helm values YAML from a catalog entry's form fields.
    /// Secret fields are excluded (they live in the vault); subchart toggles become
    /// comment markers; cnpg:/harbor:/loki: pseudo-paths are handled by side config.
    /// Mirrors the Components tab's merge so blueprint installs match manual ones.
    /// </summary>
    public static string MergeFormValues(
        CatalogEntry entry,
        IReadOnlyDictionary<string, string> formValues,
        IReadOnlyList<ClusterComponent> existingComponents)
    {
        string baseYaml = entry.DefaultValues ?? "";

        Dictionary<string, string> pathValues = new();
        List<string> subchartMarkers = [];

        foreach (ComponentFormField field in entry.FormFields)
        {
            if (field.StoreAsSecret)
            {
                continue;
            }

            if (field.YamlPath.StartsWith("subchart:", StringComparison.Ordinal))
            {
                string val = formValues.TryGetValue(field.Key, out string? v) ? v : field.DefaultValue ?? "true";
                subchartMarkers.Add($"# {field.YamlPath}={val}");
                continue;
            }

            // cnpg:/harbor:/ldap:/loki:/mimir:/tempo:/velero:/headscale:/entkube-telemetry: pseudo-paths
            // are handled by the side config above, never by the values YAML.
            if (field.IsPseudoPath)
            {
                continue;
            }

            // Fields with no YAML path are handled elsewhere (e.g. LetsEncryptSolverBuilder).
            if (string.IsNullOrEmpty(field.YamlPath))
            {
                continue;
            }

            if (formValues.TryGetValue(field.Key, out string? fieldVal) && !string.IsNullOrEmpty(fieldVal))
            {
                pathValues[field.YamlPath] = fieldVal;
            }
        }

        string result = pathValues.Count == 0 ? baseYaml : YamlFormMerger.MergeFormValues(baseYaml, pathValues);

        if (subchartMarkers.Count > 0)
        {
            result = string.Join("\n", subchartMarkers) + "\n" + result;
        }

        // For letsencrypt-issuer, build the ACME solvers (HTTP-01 and/or DNS-01 across
        // the selected provider) from the form selections.
        if (entry.Key == LetsEncryptSolverBuilder.CatalogKey)
        {
            result = LetsEncryptSolverBuilder.Apply(result, formValues, existingComponents);
        }

        return result;
    }

    private async Task SaveSecretFieldsToVaultAsync(
        Guid tenantId, Guid componentId, CatalogEntry entry,
        IReadOnlyDictionary<string, string> formValues, string? componentNamespace)
    {
        if (!entry.FormFields.Any(f => f.StoreAsSecret))
        {
            return;
        }

        await vaultService.InitializeVaultAsync(tenantId);

        foreach (ComponentFormField field in entry.FormFields)
        {
            if (!field.StoreAsSecret)
            {
                continue;
            }

            if (formValues.TryGetValue(field.Key, out string? val) && !string.IsNullOrEmpty(val))
            {
                string secretName = field.SecretName ?? field.Key;
                string? k8sNs = field.KubernetesSecretNamespace ?? componentNamespace;
                await vaultService.SetComponentSecretAsync(tenantId, componentId, secretName, val,
                    k8sSecretName: field.KubernetesSecretName, k8sNamespace: k8sNs);
            }
        }
    }

    private async Task SaveKeycloakConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        // Skip if no CnpgDatabase field, or if this is a Harbor component (has StorageLink field).
        if (!catalogEntry.FormFields.Any(f => f.Type == FormFieldType.CnpgDatabase)
            || catalogEntry.FormFields.Any(f => f.Type == FormFieldType.StorageLink))
        {
            return;
        }

        // Write DB connection details as soon as a database is selected — no admin password required.
        if (fieldValues.TryGetValue("cnpg-database", out string? dbIdStr)
            && Guid.TryParse(dbIdStr, out Guid parsedDbId)
            && parsedDbId != Guid.Empty)
        {
            await keycloakService.WriteDatabaseHelmValuesAsync(tenantId, componentId, parsedDbId);
        }

        if (!fieldValues.TryGetValue("admin-password", out string? adminPassword)
            || string.IsNullOrWhiteSpace(adminPassword))
        {
            return;
        }

        Guid? cnpgDatabaseId = null;
        if (fieldValues.TryGetValue("cnpg-database", out string? dbIdStr2)
            && Guid.TryParse(dbIdStr2, out Guid parsedDbId2)
            && parsedDbId2 != Guid.Empty)
        {
            cnpgDatabaseId = parsedDbId2;
        }

        string hostname = fieldValues.TryGetValue("hostname", out string? h) ? h.Trim() : "";
        string httpPath = fieldValues.TryGetValue("http-path", out string? p) && !string.IsNullOrWhiteSpace(p) ? p : "/auth";
        string adminUrl = fieldValues.TryGetValue("admin-url", out string? u) && !string.IsNullOrWhiteSpace(u)
            ? u
            : string.IsNullOrEmpty(hostname) ? "" : $"https://{hostname}{httpPath}";
        string adminUsername = fieldValues.TryGetValue("admin-username", out string? n) && !string.IsNullOrWhiteSpace(n) ? n : "admin";

        // Same reasoning as ClusterDetail's copy of this, and this is the call site the compiler
        // found that a search for it did not: these fieldValues carry a cnpg-database field and no
        // registered-Postgres one, so saving them expresses no opinion about a registered
        // database and must not clear one. Choosing a CNPG database does decide it, the two being
        // mutually exclusive.
        KeycloakComponentConfig? existingKeycloak =
            await keycloakService.GetConfigForComponentAsync(tenantId, componentId);

        await keycloakService.ConfigureAsync(
            tenantId, componentId, cnpgDatabaseId, adminUsername, adminPassword, adminUrl,
            registeredPostgresDatabaseId: cnpgDatabaseId is null
                ? existingKeycloak?.RegisteredPostgresDatabaseId
                : null);

        if (!string.IsNullOrEmpty(hostname))
        {
            await EnsureRouteAsync(tenantId, componentId, fieldValues, hostname, "keycloak", isKeycloak: true);
        }
    }

    private async Task SaveHarborConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key != "harbor")
        {
            return;
        }

        Guid? cnpgDatabaseId = null;
        if (fieldValues.TryGetValue("cnpg-database", out string? dbIdStr)
            && Guid.TryParse(dbIdStr, out Guid parsedDbId) && parsedDbId != Guid.Empty)
        {
            cnpgDatabaseId = parsedDbId;
        }

        Guid? storageLinkId = null;
        if (fieldValues.TryGetValue("storage-link", out string? slIdStr)
            && Guid.TryParse(slIdStr, out Guid parsedSlId) && parsedSlId != Guid.Empty)
        {
            storageLinkId = parsedSlId;
        }

        fieldValues.TryGetValue("admin-password", out string? adminPassword);
        fieldValues.TryGetValue("admin-username", out string? adminUsername);
        fieldValues.TryGetValue("redis-endpoint", out string? redisEndpoint);
        fieldValues.TryGetValue("redis-password", out string? redisPassword);
        string hostname = fieldValues.TryGetValue("hostname", out string? h) ? h.Trim() : "";
        string registryUrl = string.IsNullOrEmpty(hostname) ? "" : $"https://{hostname}";

        await harborService.ConfigureAsync(
            tenantId, componentId,
            cnpgDatabaseId, storageLinkId,
            string.IsNullOrWhiteSpace(adminUsername) ? "admin" : adminUsername,
            string.IsNullOrWhiteSpace(adminPassword) ? null : adminPassword,
            string.IsNullOrWhiteSpace(registryUrl) ? null : registryUrl,
            redisEndpoint,
            redisPassword);

        if (!string.IsNullOrEmpty(registryUrl))
        {
            // externalURL and the expose mode are written by ConfigureAsync above, against a fresh
            // read of the component — merging them into a copy loaded here would undo the database,
            // storage and Redis values it just wrote.
            ClusterComponent? comp = await GetComponentAsync(componentId);
            string harborRelease = comp?.ReleaseName ?? comp?.Name ?? "harbor";

            // Harbor is two Services behind one hostname; the route record carries the primary one.
            await EnsureRouteAsync(
                tenantId, componentId, fieldValues, hostname, "harbor", isKeycloak: false,
                serviceName: ExternalRouteService.PrimaryBackendService(
                    comp?.Name ?? "harbor", comp?.HelmChartName ?? "harbor", harborRelease));
        }
    }

    private async Task SaveOpenLdapConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key != OpenLdapService.CatalogKey)
        {
            return;
        }

        await openLdapService.ConfigureFromFormAsync(tenantId, componentId, fieldValues);
    }

    /// <summary>
    /// Configures the mail components. Stalwart gets a full config record; rspamd and the two
    /// webmail clients keep their settings as component vault secrets, so all that is needed here
    /// is to render their manifest from what the form just stored.
    /// </summary>
    private async Task SaveMailConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        switch (catalogEntry.Key)
        {
            case StalwartService.CatalogKey:
                await stalwartService.ConfigureFromFormAsync(tenantId, componentId, fieldValues);
                break;
            case StalwartService.RspamdCatalogKey:
                await stalwartService.RefreshRspamdManifestAsync(tenantId, componentId);
                break;
            case StalwartService.RoundcubeCatalogKey:
                await stalwartService.RefreshRoundcubeManifestAsync(tenantId, componentId);
                break;
            case StalwartService.SnappyMailCatalogKey:
                await stalwartService.RefreshSnappyMailManifestAsync(tenantId, componentId);
                break;
        }
    }

    private async Task SaveLokiConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key != "loki") return;
        if (TryGetStorageLink(fieldValues, out Guid storageLinkId))
        {
            await lokiService.WriteStorageHelmValuesAsync(tenantId, componentId, storageLinkId);
        }
    }

    private async Task SaveMimirConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key != "mimir") return;
        if (TryGetStorageLink(fieldValues, out Guid storageLinkId))
        {
            await mimirService.WriteStorageHelmValuesAsync(tenantId, componentId, storageLinkId);
            return;
        }

        // No bucket was chosen, so Mimir runs on the store bundled in its own release, and
        // that store needs its key before the first install.

        await mimirService.UseBundledStorageAsync(tenantId, componentId);
    }

    private async Task SaveTempoConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key != "tempo") return;
        if (TryGetStorageLink(fieldValues, out Guid storageLinkId))
        {
            await tempoService.WriteStorageHelmValuesAsync(tenantId, componentId, storageLinkId);
        }
    }

    /// <summary>
    /// Points Velero at a storage link. An explicitly selected link wires directly — bucket,
    /// endpoint, region and credentials all come from there, so a blueprint that installs Velero
    /// needs only the link id. With no link, a CubeFS component installed earlier in the same run
    /// is used to mint a backup target, so backups need no operator input at all.
    /// </summary>
    private async Task SaveVeleroConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key != "velero") return;
        // An explicit storage link wires directly; otherwise Velero auto-provisions a CubeFS
        // backup target from a CubeFS component installed earlier in the same run.
        Guid? explicitLink = TryGetStorageLink(fieldValues, out Guid storageLinkId) ? storageLinkId : null;
        await veleroService.ConfigureFromRegistrationAsync(tenantId, componentId, explicitLink);
    }

    /// <summary>
    /// Fills in what an operator cannot reasonably supply for the in-cluster telemetry components: the
    /// tenant/cluster identity the node refuses to start without, both bearer tokens, and the bucket.
    /// The ingest token is deliberately the cluster's existing collector token, so repointing the
    /// collector at the in-cluster indexer is only an endpoint change.
    /// </summary>
    private async Task SaveEntKubeTelemetryConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key is not (EntKubeTelemetryService.IndexerKey or EntKubeTelemetryService.QuerierKey)) return;

        await entKubeTelemetryService.ConfigureIdentityAsync(tenantId, componentId);
        if (TryGetStorageLink(fieldValues, out Guid storageLinkId))
        {
            await entKubeTelemetryService.WriteStorageHelmValuesAsync(tenantId, componentId, storageLinkId);
        }
    }

    private static bool TryGetStorageLink(IReadOnlyDictionary<string, string> fieldValues, out Guid storageLinkId)
    {
        storageLinkId = Guid.Empty;
        return fieldValues.TryGetValue("storage-link", out string? slIdStr)
            && Guid.TryParse(slIdStr, out storageLinkId)
            && storageLinkId != Guid.Empty;
    }

    /// <summary>
    /// Registers the wg-easy web UI as an ExternalRoute.
    ///
    /// The component used to ship its own HTTPRoute in its manifest, which meant the Gateway
    /// generator never saw the hostname: no HTTPS listener, no certificate, and a route that
    /// could only attach to the port-80 listener. A VPN admin UI served over cleartext.
    /// Registering it here puts it through the same path as every other exposed service.
    ///
    /// Skipped when the operator entered a bare IP rather than a hostname — WireGuard itself is
    /// happy with an IP, but an HTTPRoute hostname must be a DNS name and no CA will issue for
    /// an address. Registering it anyway would produce a route that silently matches nothing.
    /// </summary>
    private async Task SaveWgEasyConfigIfNeededAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues,
        CatalogEntry catalogEntry)
    {
        if (catalogEntry.Key != "wg-easy") return;

        if (!fieldValues.TryGetValue("wg-host", out string? host) || string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        host = host.Trim();

        if (System.Net.IPAddress.TryParse(host, out _))
        {
            logger.LogInformation(
                "wg-easy public host {Host} is an IP address, so the web UI is not exposed through the " +
                "gateway. Enter a DNS hostname to publish it over HTTPS.", host);
            return;
        }

        await EnsureRouteAsync(
            tenantId, componentId, fieldValues, host,
            serviceName: "wg-easy-svc",
            servicePort: WgEasyUiPort);
    }

    /// <summary>Port the wg-easy chart serves its web UI on (WireGuard itself is UDP 51820).</summary>
    private const int WgEasyUiPort = 51821;

    /// <summary>
    /// Creates an HTTPRoute + Certificate for the component's public hostname if one
    /// doesn't already exist. Shared by the Keycloak, Harbor and wg-easy config paths.
    /// </summary>
    /// <param name="serviceName">
    /// Backing Service. Null derives it from the release name, which is what Harbor and Keycloak
    /// need; components whose Service name is fixed by their chart pass it explicitly.
    /// </param>
    private async Task EnsureRouteAsync(
        Guid tenantId, Guid componentId, IReadOnlyDictionary<string, string> fieldValues, string hostname,
        string? fallbackReleaseName = null, bool isKeycloak = false,
        string? serviceName = null, int servicePort = 80)
    {
        List<ExternalRoute> existing = await routeService.GetRoutesAsync(tenantId, componentId);
        if (existing.Any(r => r.Hostname.Equals(hostname, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        string tlsMode = fieldValues.TryGetValue("tls-mode", out string? t) ? t : "ClusterIssuer";
        string issuerName = fieldValues.TryGetValue("cluster-issuer", out string? i) && !string.IsNullOrWhiteSpace(i) ? i : "letsencrypt-prod";
        string tlsCert = fieldValues.TryGetValue("tls-cert", out string? c) ? c : "";
        string tlsKey = fieldValues.TryGetValue("tls-key", out string? k) ? k : "";
        bool isManual = string.Equals(tlsMode, "Manual", StringComparison.Ordinal);

        ClusterComponent? comp = await GetComponentAsync(componentId);
        string releaseName = comp?.ReleaseName ?? comp?.Name ?? fallbackReleaseName ?? "";

        // keycloakx chart exposes {releaseName}-keycloakx-http; Harbor exposes the release name directly.
        string resolvedService = serviceName
            ?? (isKeycloak ? $"{releaseName}-keycloakx-http" : releaseName);

        ExternalRouteRequest routeRequest = new()
        {
            Hostname = hostname,
            ServiceName = resolvedService,
            ServicePort = servicePort,
            PathPrefix = "/",
            TlsMode = isManual ? TlsMode.Manual : TlsMode.ClusterIssuer,
            ClusterIssuerName = isManual ? null : issuerName,
            TlsCertificate = isManual ? tlsCert : null,
            TlsPrivateKey = isManual && !string.IsNullOrWhiteSpace(tlsKey) ? tlsKey : null,
            // Harbor serves image pushes/pulls over this route; a single layer can run for
            // minutes, so it gets the registry budget instead of the default request timeout.
            RequestTimeoutSeconds = isKeycloak ? null : ExternalRouteService.RegistryRequestTimeoutSeconds
        };

        await routeService.AddRouteAsync(tenantId, componentId, routeRequest);
    }

    private async Task<ClusterComponent?> GetComponentAsync(Guid componentId)
    {
        using CatalogDbContext db = dbFactory.CreateDbContext();
        return await db.ClusterComponents.FirstOrDefaultAsync(c => c.Id == componentId);
    }
}
