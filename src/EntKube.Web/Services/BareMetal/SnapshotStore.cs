using Amazon.S3;
using Amazon.S3.Model;
using EntKube.Web.Data;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Where sealed etcd snapshots are kept. An interface so that the rules around a snapshot
/// (when one is required, what happens when it cannot be stored) can be tested without a bucket.
/// </summary>
public interface ISnapshotStore
{
    /// <summary>Why nothing can be stored on this link for this tenant right now, or null when it can.</summary>
    Task<string?> WhyUnavailableAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default);

    /// <summary>Fetch the object under the key into a file. False when there is no such object.</summary>
    Task<bool> GetAsync(Guid tenantId, Guid storageLinkId, string key, string filePath, CancellationToken ct = default);

    /// <summary>Remove the object under the key. Removing one that is already gone is not an error.</summary>
    Task DeleteAsync(Guid tenantId, Guid storageLinkId, string key, CancellationToken ct = default);

    /// <summary>Store the file under the key. Throws when it could not be stored.</summary>
    Task PutAsync(Guid tenantId, Guid storageLinkId, string key, string filePath, CancellationToken ct = default);
}

/// <summary>
/// Snapshots on one of the tenant's own S3 storage links. The link is always looked up
/// through the tenant, never by id alone, so a setting that names another tenant's link
/// finds nothing.
/// </summary>
public sealed class S3SnapshotStore(StorageService storage, StorageLinkClientFactory clients) : ISnapshotStore
{
    public async Task<string?> WhyUnavailableAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct = default)
    {
        (_, string? why) = await LinkAsync(tenantId, storageLinkId, ct);
        return why;
    }

    public async Task<bool> GetAsync(Guid tenantId, Guid storageLinkId, string key, string filePath, CancellationToken ct = default)
    {
        (StorageLink? link, string? why) = await LinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            throw new InvalidOperationException(why);
        }

        (AmazonS3Client client, IDisposable? cleanup) = await clients.CreateClientAsync(tenantId, link, ct);

        using (cleanup)
        using (client)
        {
            try
            {
                // Straight to a file: a snapshot can be far larger than it is sensible to hold in memory.

                using GetObjectResponse response = await client.GetObjectAsync(link.BucketName, key, ct);
                await using FileStream file = new FileStream(filePath, FileMode.Create, FileAccess.Write);
                await response.ResponseStream.CopyToAsync(file, ct);
                return true;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }
        }
    }

    public async Task DeleteAsync(Guid tenantId, Guid storageLinkId, string key, CancellationToken ct = default)
    {
        (StorageLink? link, string? why) = await LinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            throw new InvalidOperationException(why);
        }

        (AmazonS3Client client, IDisposable? cleanup) = await clients.CreateClientAsync(tenantId, link, ct);

        using (cleanup)
        using (client)
        {
            await client.DeleteObjectAsync(link.BucketName, key, ct);
        }
    }

    public async Task PutAsync(Guid tenantId, Guid storageLinkId, string key, string filePath, CancellationToken ct = default)
    {
        (StorageLink? link, string? why) = await LinkAsync(tenantId, storageLinkId, ct);

        if (link is null)
        {
            throw new InvalidOperationException(why);
        }

        (AmazonS3Client client, IDisposable? cleanup) = await clients.CreateClientAsync(tenantId, link, ct);

        using (cleanup)
        using (client)
        {
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = link.BucketName,
                Key = key,
                FilePath = filePath,
                ContentType = "application/octet-stream",
            }, ct);
        }
    }

    private async Task<(StorageLink? Link, string? Why)> LinkAsync(Guid tenantId, Guid storageLinkId, CancellationToken ct)
    {
        StorageLink? link = (await storage.GetStorageLinksAsync(tenantId, ct: ct)).FirstOrDefault(l => l.Id == storageLinkId);

        if (link is null)
        {
            return (null, "The storage link chosen for snapshots no longer exists.");
        }

        if (string.IsNullOrWhiteSpace(link.BucketName))
        {
            return (null, $"The storage link “{link.Name}” has no bucket.");
        }

        return (link, null);
    }
}
