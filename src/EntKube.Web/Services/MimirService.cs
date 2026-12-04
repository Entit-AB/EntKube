using System.Text.Json;
using EntKube.Web.Data;
using IDataServicesApi = EntKube.Contracts.DataServices.IDataServicesApi;
using StorageLinkSummary = EntKube.Contracts.DataServices.StorageLinkSummary;
using ICatalogApi = EntKube.Contracts.Catalog.ICatalogApi;
using InstalledComponent = EntKube.Contracts.Catalog.InstalledComponent;
using Microsoft.EntityFrameworkCore;

namespace EntKube.Web.Services;

public class MimirConfig
{
    public string Namespace { get; set; } = "monitoring";
    public string ServiceName { get; set; } = "mimir";
    public Guid? StorageLinkId { get; set; }
}

/// <summary>
/// Handles S3 object-storage configuration for the Grafana Mimir component.
/// Mirrors <see cref="LokiService"/>'s WriteStorageHelmValuesAsync: non-sensitive
/// S3 values (endpoint, bucket, region) are written straight into HelmValues,
/// credentials are stored as vault secrets and injected at install time via the
/// hidden catalog fields.
///
/// Mimir keeps its blocks in one of two places. With a storage link it uses that
/// bucket: <see cref="WriteStorageHelmValuesAsync"/> points
/// <c>mimir.structuredConfig.common.storage</c> at it, which the blocks / ruler /
/// alertmanager stores inherit. Without one it uses the small SeaweedFS the catalog
/// ships inside Mimir's own release, and <see cref="UseBundledStorageAsync"/> gives
/// that store its key.
///
/// <para>The chart's own default, a bundled MinIO, is off either way: MinIO's images
/// are no longer published, so it cannot start. A Mimir installed while it could is
/// left on it.</para>
/// </summary>
public class MimirService(
    IDataServicesApi storage,
    VaultService vaultService,
    StorageService storageService,
    ICatalogApi catalog)
{
    /// <summary>
    /// Injects S3-compatible storage configuration into the component's Helm values
    /// and stores the access/secret key as vault secrets for injection at install time.
    /// </summary>
    public async Task WriteStorageHelmValuesAsync(
        Guid tenantId, Guid clusterComponentId, Guid storageLinkId, CancellationToken ct = default)
    {
        InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        StorageLinkSummary link = await storage.GetStorageLinkAsync(tenantId, storageLinkId, ct)
            ?? throw new InvalidOperationException("Storage link not found.");

        string region = link.Region ?? "us-east-1";
        string bucket = link.BucketName ?? "";
        (string endpointHost, bool insecure) = S3EndpointUtil.Normalize(link.Endpoint, region);

        Dictionary<string, string> s3Values = new()
        {
            // Turn off the chart's bundled MinIO — external S3 now backs all object
            // storage. Must render as an *unquoted* YAML boolean: the chart's guard
            // {{- if .Values.minio.enabled }} is a Go-template truthiness check, and
            // a quoted string "false" is non-empty → truthy. YamlFormMerger emits
            // the literal true/false unquoted, so this correctly disables MinIO.
            ["minio.enabled"] = "false",
            // The bundled SeaweedFS goes too. Mimir is about to stop reading it, and left
            // running it would be a pod holding a volume for nobody.
            ["objectStore.enabled"] = "false",
            // common.storage is inherited by the blocks / ruler / alertmanager stores,
            // so a single block configures the S3 backend for all three.
            ["mimir.structuredConfig.common.storage.backend"] = "s3",
            ["mimir.structuredConfig.common.storage.s3.endpoint"] = endpointHost,
            ["mimir.structuredConfig.common.storage.s3.region"] = region,
            ["mimir.structuredConfig.common.storage.s3.bucket_name"] = bucket,
            ["mimir.structuredConfig.common.storage.s3.insecure"] = insecure ? "true" : "false",
            // Mimir refuses to start when blocks, ruler and alertmanager storage share
            // the same bucket without distinct prefixes. One bucket, three prefixes.
            ["mimir.structuredConfig.blocks_storage.storage_prefix"] = "blocks",
            ["mimir.structuredConfig.ruler_storage.storage_prefix"] = "ruler",
            ["mimir.structuredConfig.alertmanager_storage.storage_prefix"] = "alertmanager",
        };
        // Persist the storage link ID so the edit form can re-populate the dropdown.
        MimirConfig storedConfig = TryDeserializeConfig(component.Configuration) ?? new MimirConfig();
        storedConfig.StorageLinkId = storageLinkId;
        await catalog.MergeHelmValuesAsync(tenantId, clusterComponentId, s3Values,
            JsonSerializer.Serialize(storedConfig), ct);

        // Store credentials as vault secrets — injected at install time via the hidden
        // catalog fields mimir-s3-access-key / mimir-s3-secret-key.
        await vaultService.InitializeVaultAsync(tenantId, ct);
        (string accessKey, string secretKey) = await storageService.GetStoredCredentialsInternalAsync(tenantId, storageLinkId, ct);

        if (!string.IsNullOrEmpty(accessKey))
        {
            await vaultService.SetComponentSecretAsync(tenantId, clusterComponentId, "mimir-s3-access-key", accessKey, ct);
        }

        if (!string.IsNullOrEmpty(secretKey))
        {
            await vaultService.SetComponentSecretAsync(tenantId, clusterComponentId, "mimir-s3-secret-key", secretKey, ct);
        }
    }

    /// <summary>
    /// Somebody saved a Mimir without choosing a bucket for it. The catalog's answer is a small
    /// SeaweedFS inside Mimir's own release, and that store needs two things only EntKube can
    /// give it: a key nobody else has, and Mimir pointed at the right address.
    /// </summary>
    public async Task UseBundledStorageAsync(
        Guid tenantId, Guid clusterComponentId, CancellationToken ct = default)
    {
        InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        // First, is the bundled store what this component is actually set to use? One that was
        // given a storage link has the switch turned off, and that bucket is somebody's working
        // storage, so we leave it exactly as it is.

        string values = component.HelmValues ?? "";
        string? bundledStore = YamlFormMerger.ExtractValue(values, "objectStore.enabled");

        if (!string.Equals(bundledStore, "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A Mimir installed before the store existed runs on the chart's MinIO. It may well
        // carry our switch by now, because every apply adds the catalog's new top-level keys to
        // values that lack them, but the chart renders no store while MinIO is on. This is the
        // same pair of conditions the store's own templates test, and for the same reason:
        // pointing that Mimir at a store that is not there would cut it off from its blocks.

        if (RunsOnChartMinio(values))
        {
            return;
        }

        // The store's Service is named after the release. Mimir's configuration is plain YAML
        // rather than a template, so the address has to be written out for the release this
        // component really has, which need not be the catalog's default name.

        string releaseName = string.IsNullOrWhiteSpace(component.ReleaseName) ? "mimir" : component.ReleaseName;

        Dictionary<string, string> address = new()
        {
            ["mimir.structuredConfig.common.storage.s3.endpoint"] = $"{releaseName}-objectstore:8333",
        };

        await catalog.MergeHelmValuesAsync(tenantId, clusterComponentId, address, null, ct);

        // Now the key, made on the first save and kept from then on.

        await EnsureStoreKeyAsync(tenantId, clusterComponentId, ct);
    }

    /// <summary>
    /// Is this Mimir keeping its blocks in the MinIO that the mimir-distributed chart bundles?
    ///
    /// <para>The chart turns that MinIO on unless the values turn it off. So values that never
    /// mention it, which is what an imported release has, answer yes just as
    /// <c>minio.enabled: true</c> does.</para>
    /// </summary>
    public static bool RunsOnChartMinio(string? helmValues)
    {
        string? chartMinio = YamlFormMerger.ExtractValue(helmValues ?? "", "minio.enabled");

        return !string.Equals(chartMinio, "false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Writes the chart's own default for MinIO into values that leave it unsaid.
    ///
    /// <para>This runs just before an apply fills in the catalog's newer top-level keys. The
    /// catalog now says <c>minio.enabled: false</c>, and for a Mimir whose values never mentioned
    /// MinIO the fill-in would add exactly that line. Helm deletes MinIO's volume the moment the
    /// switch goes false, so an ordinary apply would take such a Mimir's blocks with it. Saying
    /// "true" out loud first means the fill-in finds the key present and leaves it alone.</para>
    ///
    /// <para>Values that already say where MinIO stands, either way, come back unchanged, and so
    /// do empty ones: the fill-in does not touch those at all.</para>
    /// </summary>
    public static string? PinChartMinio(string? helmValues)
    {
        if (string.IsNullOrWhiteSpace(helmValues))
        {
            return helmValues;
        }

        bool mentionsMinio = System.Text.RegularExpressions.Regex.IsMatch(
            helmValues, @"^minio\s*:", System.Text.RegularExpressions.RegexOptions.Multiline);

        if (mentionsMinio)
        {
            return helmValues;
        }

        string separator = helmValues.EndsWith('\n') ? "" : "\n";

        return helmValues + separator
            + "# This Mimir was set up while the chart's bundled MinIO was its storage, and nothing\n"
            + "# here said otherwise. Written down so that it stays that way until somebody moves it.\n"
            + "minio:\n  enabled: true\n";
    }

    /// <summary>
    /// An operator asked for a Mimir to be taken off the chart's MinIO, whose images are no
    /// longer published, and put on the SeaweedFS store bundled in its own release.
    ///
    /// <para>Only the stored values and the vault change here. Nothing happens on the cluster
    /// until the component is applied, and that apply is where the cost falls: Helm removes
    /// MinIO together with its volume, so every block, rule and Alertmanager configuration kept
    /// there is gone, and Mimir starts on an empty bucket. Nothing is copied across.</para>
    ///
    /// <para>Returns null when the move was written, or the reason it was not.</para>
    /// </summary>
    public async Task<string?> MoveOffChartMinioAsync(
        Guid tenantId, Guid clusterComponentId, CancellationToken ct = default)
    {
        InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        string values = component.HelmValues ?? "";

        // A release imported with no values at all is one we know nothing about: not its Kafka,
        // not its image. Writing a storage section into that blank would make it "values with
        // gaps", and the next apply would pour every other catalog default into the gaps.

        if (string.IsNullOrWhiteSpace(values))
        {
            return "This Mimir has no values of its own in EntKube, so EntKube does not know how it is "
                + "configured and will not rewrite its storage. Give it its values first.";
        }

        // A Mimir on a bucket of its own, or already on the bundled store, has nothing to move.
        // Going on would take it off the storage it is actually using.

        if (!RunsOnChartMinio(values))
        {
            return "This Mimir is not on the chart's MinIO, so there is nothing to move.";
        }

        // First the store itself. Its switch, its image and size, and the templates that render
        // it are top-level keys the catalog has and this component's values lack, so we bring
        // them across the same way an apply would, and nothing the operator set is overwritten.

        string? catalogDefaults = ComponentCatalog.GetByKey("mimir")?.DefaultValues;
        string withStore = ComponentLifecycleService.FillMissingCatalogDefaults(PinChartMinio(values), catalogDefaults) ?? values;

        // Then the change of address. MinIO goes off, the store comes on, and Mimir's three
        // stores are pointed at the one bucket under a prefix each, exactly as a new install has
        // them. The Service is named after the release this component really has.

        string releaseName = string.IsNullOrWhiteSpace(component.ReleaseName) ? "mimir" : component.ReleaseName;

        Dictionary<string, string> move = new()
        {
            ["minio.enabled"] = "false",
            ["objectStore.enabled"] = "true",
            ["mimir.structuredConfig.common.storage.backend"] = "s3",
            ["mimir.structuredConfig.common.storage.s3.endpoint"] = $"{releaseName}-objectstore:8333",
            ["mimir.structuredConfig.common.storage.s3.bucket_name"] = "mimir",
            ["mimir.structuredConfig.common.storage.s3.insecure"] = "true",
            ["mimir.structuredConfig.blocks_storage.storage_prefix"] = "blocks",
            ["mimir.structuredConfig.ruler_storage.storage_prefix"] = "ruler",
            ["mimir.structuredConfig.alertmanager_storage.storage_prefix"] = "alertmanager",
        };

        await catalog.SetHelmValuesAsync(
            tenantId, clusterComponentId, YamlFormMerger.MergeFormValues(withStore, move), null, ct);

        // Last, the key the store will be started with.

        await EnsureStoreKeyAsync(tenantId, clusterComponentId, ct);

        return null;
    }

    /// <summary>
    /// Makes sure the bundled store has a key in the vault, without ever replacing one.
    /// </summary>
    private async Task EnsureStoreKeyAsync(Guid tenantId, Guid clusterComponentId, CancellationToken ct)
    {
        // The store keeps whatever key it was first started with, and Mimir has already written
        // blocks under it, so a store that has one keeps it for good.

        await vaultService.InitializeVaultAsync(tenantId, ct);

        string? existingKey = await vaultService.GetComponentSecretValueAsync(
            tenantId, clusterComponentId, "mimir-s3-access-key", ct);

        if (!string.IsNullOrEmpty(existingKey))
        {
            return;
        }

        // No key yet. We make one up and put both halves in the vault under the names the
        // catalog's hidden fields read at install time. From there the same two values reach
        // Mimir's configuration and the store's own Secret.

        await vaultService.SetComponentSecretAsync(
            tenantId, clusterComponentId, "mimir-s3-access-key", NewKey(18), ct);
        await vaultService.SetComponentSecretAsync(
            tenantId, clusterComponentId, "mimir-s3-secret-key", NewKey(38), ct);
    }

    /// <summary>
    /// A random key of letters and digits that always starts with "EK".
    ///
    /// <para>The prefix is not decoration. The key travels through YAML unquoted, and a key made
    /// only of digits, or one shaped like <c>1E5</c>, would arrive at Mimir as a number.</para>
    /// </summary>
    private static string NewKey(int randomCharacters)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        return "EK" + System.Security.Cryptography.RandomNumberGenerator.GetString(alphabet, randomCharacters);
    }

    public async Task<Guid?> GetStorageLinkIdForComponentAsync(
        Guid tenantId, Guid clusterComponentId, CancellationToken ct = default)
    {
        InstalledComponent? component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct);
        if (component is null) return null;
        return TryDeserializeConfig(component.Configuration)?.StorageLinkId;
    }

    private static MimirConfig? TryDeserializeConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<MimirConfig>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { return null; }
    }
}
