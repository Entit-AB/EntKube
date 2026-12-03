namespace EntKube.Installer;

/// <summary>
/// The containers the management plane itself runs as.
///
/// They are named here, once, for two readers. The compose file is written from these names. And a
/// site with no internet has to be brought exactly these images before it can install anything —
/// so the list of what to carry is read from the same place, and cannot quietly fall behind what
/// the compose file asks for.
/// </summary>
public static class InstallerImages
{
    /// <summary>Answers on ports 80 and 443 and passes requests on. Only with a public hostname.</summary>
    public const string Caddy = "caddy:2";

    /// <summary>The database, unless the site has its own or an existing one was adopted.</summary>
    public const string Postgres = "postgres:17";

    /// <summary>
    /// Object storage for telemetry, when the site asks for it to be bundled. The same image also
    /// runs once beside it, to create the bucket.
    /// </summary>
    public const string SeaweedFs = "chrislusf/seaweedfs:4.54";

    /// <summary>What bundled object storage used to be. Kept for servers that already run it.</summary>
    public const string Minio = "minio/minio:latest";

    /// <summary>Runs once beside MinIO, to create the telemetry bucket.</summary>
    public const string MinioClient = "minio/mc:latest";

    /// <summary>EntKube itself, as published to a registry under a version.</summary>
    public static string EntKube(string registry, string tag) => $"{registry}/entkube:{tag}";

    /// <summary>
    /// The images one particular install runs, going by the answers it was given. An install with
    /// no image cache does not need the cache's image, and so on down the list.
    /// </summary>
    public static IReadOnlyList<ImageReference> For(Answers a)
    {
        List<string> images = [EntKube(a.Registry, a.ImageTag)];

        if (a.Database == Database.Bundled)
        {
            // A database that was already here keeps the image it has been running on. Moving it
            // to another version of PostgreSQL is not something an install does in passing.
            images.Add(a.AdoptedDatabase?.Image ?? Postgres);
        }

        if (a.Exposure == Exposure.PublicTls)
        {
            images.Add(Caddy);
        }

        if (a.TelemetryStorage == TelemetryStorage.BundledMinio)
        {
            images.Add(Minio);
            images.Add(MinioClient);
        }

        if (a.TelemetryStorage == TelemetryStorage.BundledSeaweedFs)
        {
            images.Add(SeaweedFs);
        }

        if (a.ImageCache != ImageCache.None)
        {
            images.Add(Renderer.ImageCacheImage);
        }

        return images.Select(ImageReference.Parse).ToList();
    }

    /// <summary>
    /// Every image any install could run. This is what gets saved for a site with no internet:
    /// whoever does the saving does not know which optional parts the site will switch on, and an
    /// image left behind cannot be fetched later.
    ///
    /// With one exception: MinIO. Its publisher withdrew those images from Docker Hub, so there
    /// is nowhere left to fetch them from, and asking would stop the save before it reached the
    /// images that do exist. A server that still runs MinIO already has them on its own disk.
    /// </summary>
    public static IReadOnlyList<ImageReference> Everything(string registry, string tag)
    {
        string[] images = [EntKube(registry, tag), Postgres, Caddy, SeaweedFs, Renderer.ImageCacheImage];

        return images.Select(ImageReference.Parse).ToList();
    }
}
