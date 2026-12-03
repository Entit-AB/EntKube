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

        string? chartMinio = YamlFormMerger.ExtractValue(values, "minio.enabled");

        if (string.Equals(chartMinio, "true", StringComparison.OrdinalIgnoreCase))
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

        // Now the key. The store keeps whatever key it was first started with, and Mimir has
        // already written blocks under it, so a store that has one keeps it for good.

        await vaultService.InitializeVaultAsync(tenantId, ct);

        string? existingKey = await vaultService.GetComponentSecretValueAsync(
            tenantId, clusterComponentId, "mimir-s3-access-key", ct);

        if (!string.IsNullOrEmpty(existingKey))
        {
            return;
        }

        // No key yet, so this is the first save. We make one up and put both halves in the
        // vault under the names the catalog's hidden fields read at install time. From there
        // the same two values reach Mimir's configuration and the store's own Secret.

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
