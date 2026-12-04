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
/// How far the copy out of an old MinIO has come, in the copier's own words.
/// </summary>
/// <param name="InStep">True only when the newest pass is recent, failed nothing, and left the store holding at least what MinIO holds.</param>
/// <param name="Summary">One or two sentences for the operator: what the last pass said, or why there is nothing to go on.</param>
public sealed record MimirCopyStatus(bool InStep, string Summary);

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
/// left on it until an operator moves it: straight across and empty
/// (<see cref="MoveOffChartMinioAsync"/>), or after a copy of its blocks has been
/// kept in step for a while (<see cref="StartCopyFromChartMinioAsync"/>).</para>
/// </summary>
public class MimirService(
    IDataServicesApi storage,
    VaultService vaultService,
    StorageService storageService,
    ICatalogApi catalog,
    EntKube.Web.Services.Clusters.IClusterClientFactory clusters)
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
    /// Is a copy out of the chart's MinIO under way for this Mimir?
    ///
    /// <para>That is a Mimir still on MinIO whose values ask for the bundled store to run beside
    /// it and be filled. The moment MinIO is switched off the copier is gone with it, so values
    /// that still carry the request by then no longer mean anything.</para>
    /// </summary>
    public static bool CopiesFromChartMinio(string? helmValues)
    {
        string values = helmValues ?? "";
        string? store = YamlFormMerger.ExtractValue(values, "objectStore.enabled");
        string? copy = YamlFormMerger.ExtractValue(values, "objectStore.copyFromMinio");

        return RunsOnChartMinio(values)
            && string.Equals(store, "true", StringComparison.OrdinalIgnoreCase)
            && string.Equals(copy, "true", StringComparison.OrdinalIgnoreCase);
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
    /// MinIO together with its volume. What Mimir finds in the store afterwards is whatever was
    /// copied there beforehand, and nothing else.</para>
    ///
    /// <para>So the caller has to say which move this is. With <paramref name="leaveBlocksBehind"/>
    /// false, a copy must have been asked for and the copier's last pass must say everything is
    /// across; otherwise the move is refused. With it true the operator has accepted that
    /// whatever is not in the store is lost, and nobody is asked anything.</para>
    ///
    /// <para>Returns null when the move was written, or the reason it was not.</para>
    /// </summary>
    public async Task<string?> MoveOffChartMinioAsync(
        Guid tenantId, Guid clusterComponentId, bool leaveBlocksBehind, CancellationToken ct = default)
    {
        InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        string values = component.HelmValues ?? "";

        string? notOurs = WhyStorageCannotBeRewritten(values);

        if (notOurs is not null)
        {
            return notOurs;
        }

        // A move that is meant to keep the blocks needs proof that they are across. The proof
        // is the copier's own account of its last pass, read from the cluster now, not what a
        // page showed the operator a minute ago.

        if (!leaveBlocksBehind)
        {
            if (!CopiesFromChartMinio(values))
            {
                return "No copy was asked for, so this Mimir's blocks are only in MinIO. Start the copy first.";
            }

            MimirCopyStatus copy = await GetCopyStatusAsync(tenantId, clusterComponentId, ct);

            if (!copy.InStep)
            {
                return copy.Summary;
            }
        }

        // First the store itself. Its switch, its image and size, and the templates that render
        // it are top-level keys the catalog has and this component's values lack, so we bring
        // them across the same way an apply would, and nothing the operator set is overwritten.

        string withStore = WithCatalogStore(values);

        // Then the change of address. MinIO goes off and takes the copier with it, the store
        // stays on, and Mimir's three stores are pointed at the one bucket under a prefix each,
        // exactly as a new install has them.

        Dictionary<string, string> move = StoreAddress(component);
        move["minio.enabled"] = "false";
        move["objectStore.copyFromMinio"] = "false";
        move["mimir.structuredConfig.blocks_storage.storage_prefix"] = "blocks";
        move["mimir.structuredConfig.ruler_storage.storage_prefix"] = "ruler";
        move["mimir.structuredConfig.alertmanager_storage.storage_prefix"] = "alertmanager";

        await catalog.SetHelmValuesAsync(
            tenantId, clusterComponentId, YamlFormMerger.MergeFormValues(withStore, move), null, ct);

        // Last, the key the store will be started with.

        await EnsureStoreKeyAsync(tenantId, clusterComponentId, ct);

        return null;
    }

    /// <summary>
    /// An operator wants a Mimir off the chart's MinIO without losing what is stored there.
    ///
    /// <para>This is the first half of that. The bundled store is brought up beside MinIO, and a
    /// small pod copies MinIO's buckets into it every five minutes. Mimir does not notice: the
    /// chart writes MinIO's address into each of Mimir's three stores, and that outranks the
    /// shared storage section where the new store is named. The second half is
    /// <see cref="MoveOffChartMinioAsync"/>, once the copy is in step.</para>
    ///
    /// <para>Returns null when the request was written, or the reason it was not.</para>
    /// </summary>
    public async Task<string?> StartCopyFromChartMinioAsync(
        Guid tenantId, Guid clusterComponentId, CancellationToken ct = default)
    {
        InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        string values = component.HelmValues ?? "";

        string? notOurs = WhyStorageCannotBeRewritten(values);

        if (notOurs is not null)
        {
            return notOurs;
        }

        // The store's templates and switches come from the catalog, as in the move itself.

        string withStore = WithCatalogStore(values);

        // MinIO is said to be on out loud, the store is switched on next to it, and the copy is
        // asked for. The three prefixes are deliberately not written yet. They belong to the
        // store's layout, and Mimir is still reading MinIO: a prefix now would send it looking
        // for its blocks in a folder MinIO does not have.

        Dictionary<string, string> copy = StoreAddress(component);
        copy["minio.enabled"] = "true";
        copy["objectStore.copyFromMinio"] = "true";

        await catalog.SetHelmValuesAsync(
            tenantId, clusterComponentId, YamlFormMerger.MergeFormValues(withStore, copy), null, ct);

        await EnsureStoreKeyAsync(tenantId, clusterComponentId, ct);

        return null;
    }

    /// <summary>
    /// The operator changed their mind about the copy. The request is withdrawn, and at the next
    /// apply the copier and the store's pod go away again. The store's volume stays, as it does
    /// whenever the store is switched off, and Mimir never left MinIO.
    ///
    /// <para>Returns null when that was written, or the reason it was not.</para>
    /// </summary>
    public async Task<string?> StopCopyFromChartMinioAsync(
        Guid tenantId, Guid clusterComponentId, CancellationToken ct = default)
    {
        InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        if (!CopiesFromChartMinio(component.HelmValues))
        {
            return "No copy was asked for, so there is none to stop.";
        }

        Dictionary<string, string> stop = new()
        {
            ["objectStore.copyFromMinio"] = "false",
        };

        await catalog.MergeHelmValuesAsync(tenantId, clusterComponentId, stop, null, ct);

        return null;
    }

    /// <summary>
    /// How far along is the copy? The answer is the copier's own: we ask the cluster for the end
    /// of its log and read the line it finishes every pass with.
    /// </summary>
    public async Task<MimirCopyStatus> GetCopyStatusAsync(
        Guid tenantId, Guid clusterComponentId, CancellationToken ct = default)
    {
        InstalledComponent component =
            await catalog.GetComponentAsync(tenantId, clusterComponentId, ct)
            ?? throw new InvalidOperationException("Component not found.");

        EntKube.Web.Services.Clusters.IClusterClient? cluster =
            await clusters.ForAsync(tenantId, component.ClusterId, ct);

        if (cluster is null)
        {
            return new MimirCopyStatus(false, "EntKube cannot reach this cluster, so it cannot tell how far the copy is.");
        }

        string releaseName = string.IsNullOrWhiteSpace(component.ReleaseName) ? "mimir" : component.ReleaseName;
        string ns = string.IsNullOrWhiteSpace(component.Namespace) ? "monitoring" : component.Namespace;

        // Before the component has been applied there is no copier, and asking for its log
        // fails. So does asking a cluster that is down. Either way the honest answer is the same
        // one an empty log gets: nothing here says the blocks are across.

        string? log;

        try
        {
            log = await cluster.GetPodLogsAsync($"deploy/{releaseName}-objectstore-copy", ns, 200, "copy", ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            log = null;
        }

        return ReadCopyLog(log, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Reads the end of the copier's log and says whether the store can be trusted to hold what
    /// MinIO holds.
    ///
    /// <para>The copier finishes every pass with one line: which pass, whether any of its three
    /// copies failed, when it finished, and how many objects MinIO's block bucket and the store's
    /// block folder each hold. "In step" asks four things of the newest such line: that nothing
    /// failed, that both counts are there, that the store holds at least as many as MinIO, and
    /// that the line is recent. A copier that went quiet a quarter of an hour ago has missed
    /// three passes, and whatever Mimir uploaded since is not across.</para>
    /// </summary>
    public static MimirCopyStatus ReadCopyLog(string? log, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(log))
        {
            return new MimirCopyStatus(false,
                "No copy is running on the cluster. Apply the component to start it; the first pass can take a while.");
        }

        System.Text.RegularExpressions.Match? last = System.Text.RegularExpressions.Regex
            .Matches(log, @"^entkube-copy pass=(\d+) failed=(\d) finished=(\S+) minio=(\d*) store=(\d*)\s*$",
                System.Text.RegularExpressions.RegexOptions.Multiline)
            .LastOrDefault();

        if (last is null)
        {
            return new MimirCopyStatus(false, "The copy is running, but its first pass has not finished yet.");
        }

        string pass = last.Groups[1].Value;
        string finishedText = last.Groups[3].Value;

        bool timed = DateTimeOffset.TryParse(
            finishedText, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset finished);
        string when = timed ? $"{finished:HH:mm} UTC" : finishedText;

        if (last.Groups[2].Value != "0")
        {
            return new MimirCopyStatus(false,
                $"Pass {pass} of the copy (finished {when}) could not copy everything. It tries again every five minutes; the copier's log says what went wrong.");
        }

        bool counted = long.TryParse(last.Groups[4].Value, out long inMinio);
        counted = long.TryParse(last.Groups[5].Value, out long inStore) && counted;

        if (!counted)
        {
            return new MimirCopyStatus(false,
                $"Pass {pass} of the copy (finished {when}) reported no failure, but what is in MinIO and in the store could not be counted.");
        }

        if (inStore < inMinio)
        {
            return new MimirCopyStatus(false,
                $"After pass {pass} (finished {when}) the store holds {inStore} block objects, fewer than the {inMinio} in MinIO.");
        }

        if (!timed || now - finished > TimeSpan.FromMinutes(15))
        {
            return new MimirCopyStatus(false,
                $"The last pass of the copy finished {when}, and there has been none since. The copy seems to have stopped, so what Mimir stored after that is not across.");
        }

        return new MimirCopyStatus(true,
            $"Pass {pass} of the copy finished {when} with nothing failed: MinIO holds {inMinio} block objects and the store holds {inStore}.");
    }

    /// <summary>
    /// The two reasons EntKube will not rewrite a Mimir's storage at all, or null when it may.
    /// </summary>
    private static string? WhyStorageCannotBeRewritten(string values)
    {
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

        return null;
    }

    /// <summary>
    /// The component's values with the catalog's top-level keys for the bundled store added
    /// where they are missing, the same way an apply would add them.
    /// </summary>
    private static string WithCatalogStore(string values)
    {
        string? catalogDefaults = ComponentCatalog.GetByKey("mimir")?.DefaultValues;

        return ComponentLifecycleService.FillMissingCatalogDefaults(PinChartMinio(values), catalogDefaults) ?? values;
    }

    /// <summary>
    /// Where the bundled store is, written into the storage section all three of Mimir's stores
    /// share. The store's Service is named after the release this component really has.
    /// </summary>
    private static Dictionary<string, string> StoreAddress(InstalledComponent component)
    {
        string releaseName = string.IsNullOrWhiteSpace(component.ReleaseName) ? "mimir" : component.ReleaseName;

        return new Dictionary<string, string>
        {
            ["objectStore.enabled"] = "true",
            ["mimir.structuredConfig.common.storage.backend"] = "s3",
            ["mimir.structuredConfig.common.storage.s3.endpoint"] = $"{releaseName}-objectstore:8333",
            ["mimir.structuredConfig.common.storage.s3.bucket_name"] = "mimir",
            ["mimir.structuredConfig.common.storage.s3.insecure"] = "true",
        };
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
