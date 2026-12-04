using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EntKube.Installer;

/// <summary>
/// The full name of an image: which registry it lives in, what it is called there, and which
/// version of it is meant — by tag, by exact fingerprint, or both.
///
/// People write image names in shorthand ("nginx"). The image cache cannot: it files every image
/// under the registry it came from, so the name has to be spelled out the same way every time.
/// </summary>
public sealed partial record ImageReference(string Registry, string Repository, string? Tag, string? Digest)
{
    /// <summary>The image's name in full, for example docker.io/library/nginx:1.27.</summary>
    public string Name =>
        $"{Registry}/{Repository}"
        + (Tag is null ? string.Empty : ":" + Tag)
        + (Digest is null ? string.Empty : "@" + Digest);

    /// <summary>
    /// What the image is called inside the image cache. This is the name clusters pull by, and it
    /// is the same one the cache gives an image it fetched itself.
    /// </summary>
    public string CacheRepository => $"{Registry}/{Repository}";

    /// <summary>
    /// The address to ask for this image. Docker Hub is known everywhere as docker.io but answers
    /// on a different address.
    /// </summary>
    public string UpstreamHost => Registry == "docker.io" ? "registry-1.docker.io" : Registry;

    public static ImageReference Parse(string written)
    {
        string text = written.Trim();

        // An exact fingerprint, when there is one, follows an @ at the very end.

        string? digest = null;
        int at = text.IndexOf('@');

        if (at >= 0)
        {
            digest = text[(at + 1)..];
            text = text[..at];

            if (!DigestShape().IsMatch(digest))
            {
                throw NotAnImage(written);
            }
        }

        // A tag follows the last colon — but only a colon after the last slash, because a registry
        // address may carry a port number of its own.

        string? tag = null;
        int colon = text.LastIndexOf(':');

        if (colon > text.LastIndexOf('/'))
        {
            tag = text[(colon + 1)..];
            text = text[..colon];

            if (!TagShape().IsMatch(tag))
            {
                throw NotAnImage(written);
            }
        }

        // The first part of the name is a registry only if it looks like an address: it has a dot
        // or a port in it, or it is "localhost". Otherwise the whole name belongs to Docker Hub.

        int slash = text.IndexOf('/');
        string first = slash < 0 ? string.Empty : text[..slash];
        bool namesRegistry = first.Contains('.') || first.Contains(':') || first == "localhost";

        string registry = namesRegistry ? first : "docker.io";
        string repository = namesRegistry ? text[(slash + 1)..] : text;

        // Docker Hub answers to more than one name, and the cache knows it by one.

        if (registry is "index.docker.io" or "registry-1.docker.io")
        {
            registry = "docker.io";
        }

        // On Docker Hub an image with no owner in its name is an official one, kept under "library".

        if (registry == "docker.io" && !repository.Contains('/'))
        {
            repository = "library/" + repository;
        }

        if (!RegistryShape().IsMatch(registry) || !RepositoryShape().IsMatch(repository))
        {
            throw NotAnImage(written);
        }

        // With neither a tag nor a fingerprint, "latest" is what is meant.

        if (tag is null && digest is null)
        {
            tag = "latest";
        }

        return new ImageReference(registry, repository, tag, digest);
    }

    private static InstallAbortedException NotAnImage(string written) => new(
        $"'{written}' is not an image name. Write it like nginx:1.27 or ghcr.io/owner/name:tag.");

    [GeneratedRegex("^sha256:[0-9a-f]{64}$")]
    internal static partial Regex DigestShape();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex TagShape();

    [GeneratedRegex(@"^[A-Za-z0-9.-]+(:\d+)?$")]
    private static partial Regex RegistryShape();

    [GeneratedRegex("^[a-z0-9]+([._-]+[a-z0-9]+)*(/[a-z0-9]+([._-]+[a-z0-9]+)*)*$")]
    private static partial Regex RepositoryShape();
}

/// <summary>
/// A list of images in a text file: one per line, with blank lines and # notes allowed.
/// </summary>
public static class ImageList
{
    public static IReadOnlyList<ImageReference> Parse(string text)
    {
        List<ImageReference> images = [];
        string[] lines = text.Split('\n');

        for (int number = 1; number <= lines.Length; number++)
        {
            // Anything after a # is a note for whoever reads the file.

            string line = lines[number - 1];
            int note = line.IndexOf('#');

            if (note >= 0)
            {
                line = line[..note];
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                images.Add(ImageReference.Parse(line));
            }
            catch (InstallAbortedException ex)
            {
                // A list can be hundreds of lines long. Say which one.
                throw new InstallAbortedException($"The image list has a problem on line {number}: {ex.Message}");
            }
        }

        // The same image written two ways — "nginx:1.27" and its full name — is one image.

        return images.DistinctBy(image => image.Name).ToList();
    }
}

/// <summary>How a save or a load went.</summary>
public sealed record ImageBundleReport(int Images, int BlobsCopied, int BlobsSkipped, long BytesCopied);

/// <summary>
/// A folder of images that can be carried to a site with no internet, and loaded into the image
/// cache there.
///
/// The folder uses the standard layout registry tools agree on: every piece of every image is a
/// file named by its fingerprint, and an index says which images the pieces add up to. Two things
/// follow from that. A piece shared by several images is stored once. And a save that was
/// interrupted — these are large downloads — picks up where it stopped, because a piece that is
/// already there under its fingerprint is known to be whole.
/// </summary>
public sealed class ImageBundle(string directory)
{
    private const string RefName = "org.opencontainers.image.ref.name";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private string IndexPath => Path.Combine(directory, "index.json");

    private string BlobPath(string digest)
    {
        // The fingerprint comes out of a document somebody else wrote, and it becomes part of a
        // file path. It is checked to be a fingerprint and nothing else before it gets near one.

        if (!ImageReference.DigestShape().IsMatch(digest))
        {
            throw new InstallAbortedException($"'{digest}' is not a fingerprint this tool understands.");
        }

        return Path.Combine(directory, "blobs", "sha256", digest["sha256:".Length..]);
    }

    // ── Saving ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fetches each image from the registry it lives in and files it in the folder.
    ///
    /// With no <paramref name="platforms"/> an image built for several kinds of machine is saved
    /// for all of them, untouched. Naming platforms (linux/amd64) saves only those, which is much
    /// smaller but changes the fingerprint of the list — so an image that was asked for by exact
    /// fingerprint is always saved whole.
    /// </summary>
    public async Task<ImageBundleReport> SaveAsync(
        RegistryClient client,
        IReadOnlyList<ImageReference> images,
        IReadOnlyList<string> platforms,
        Action<string>? log,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(directory, "blobs", "sha256"));
        await File.WriteAllTextAsync(Path.Combine(directory, "oci-layout"), """{"imageLayoutVersion":"1.0.0"}""" + "\n", ct);

        Tally tally = new();

        foreach (ImageReference image in images)
        {
            log?.Invoke(image.Name);

            Uri registry = new($"https://{image.UpstreamHost}");
            RegistryManifest top = await client.GetManifestAsync(registry, image.Repository, image.Digest ?? image.Tag!, ct);

            if (top.IsList)
            {
                // A list of images, one per kind of machine. Decide which of them to take, fetch
                // each one, and then keep the list itself — narrowed, if some were left behind.

                bool narrow = platforms.Count > 0 && image.Digest is null;
                JsonNode list = JsonNode.Parse(top.Bytes)!;
                List<JsonNode> entries = list["manifests"]!.AsArray().Select(entry => entry!).ToList();
                List<JsonNode> wanted = narrow ? entries.Where(entry => platforms.Contains(PlatformOf(entry))).ToList() : entries;

                if (wanted.Count == 0)
                {
                    string available = string.Join(", ", entries.Select(PlatformOf).Where(p => p != "unknown/unknown").Distinct());

                    throw new InstallAbortedException(
                        $"{image.Name} is not built for {string.Join(" or ", platforms)}. It is built for: {available}.");
                }

                foreach (JsonNode entry in wanted)
                {
                    string childDigest = entry["digest"]!.GetValue<string>();
                    RegistryManifest child = await client.GetManifestAsync(registry, image.Repository, childDigest, ct);

                    await SavePiecesAsync(client, registry, image, child, tally, log, ct);
                    await WriteBlobAsync(child.Digest, child.Bytes, ct);
                }

                if (wanted.Count != entries.Count)
                {
                    list["manifests"] = new JsonArray(wanted.Select(entry => entry.DeepClone()).ToArray());
                    byte[] narrowed = Encoding.UTF8.GetBytes(list.ToJsonString());
                    top = new RegistryManifest(top.MediaType, RegistryManifest.DigestOf(narrowed), narrowed);
                }
            }
            else
            {
                await SavePiecesAsync(client, registry, image, top, tally, log, ct);
            }

            // The image is listed only now, with every piece of it safely on disk. A save that
            // stops half way leaves pieces behind, never a listed image that cannot be loaded.

            await WriteBlobAsync(top.Digest, top.Bytes, ct);
            await ListImageAsync(image, top, ct);
            tally.Images++;
        }

        return tally.Report;
    }

    /// <summary>Fetches the pieces one image is made of: its settings and each of its layers.</summary>
    private async Task SavePiecesAsync(
        RegistryClient client,
        Uri registry,
        ImageReference image,
        RegistryManifest manifest,
        Tally tally,
        Action<string>? log,
        CancellationToken ct)
    {
        foreach ((string digest, long size) in PiecesOf(manifest.MediaType, manifest.Bytes, image.Name))
        {
            string path = BlobPath(digest);

            // A piece already here under its fingerprint is whole — it was checked when it was
            // put there — so it is not fetched again.

            if (File.Exists(path))
            {
                tally.BlobsSkipped++;
                continue;
            }

            log?.Invoke($"  fetching {digest[..19]}  {Megabytes(size)}");

            // It is written under a temporary name and given its real one only once the content
            // has been checked against the fingerprint. A download cut short, or damaged on the
            // way, never ends up looking like a finished piece.

            string partial = path + ".partial";
            string actual;

            await using (FileStream file = new(partial, FileMode.Create, FileAccess.Write))
            {
                using SHA256 hash = SHA256.Create();

                await using (CryptoStream hashing = new(file, hash, CryptoStreamMode.Write, leaveOpen: true))
                {
                    await client.DownloadBlobAsync(registry, image.Repository, digest, hashing, ct);
                }

                actual = "sha256:" + Convert.ToHexStringLower(hash.Hash!);
            }

            if (actual != digest)
            {
                File.Delete(partial);

                throw new InstallAbortedException(
                    $"A piece of {image.Name} arrived damaged: it should be {digest} and is {actual}. "
                    + "Nothing was kept of it. Run the save again.");
            }

            File.Move(partial, path, overwrite: true);
            tally.BlobsCopied++;
            tally.Bytes += new FileInfo(path).Length;
        }
    }

    private async Task WriteBlobAsync(string digest, byte[] bytes, CancellationToken ct) =>
        await File.WriteAllBytesAsync(BlobPath(digest), bytes, ct);

    /// <summary>Adds an image to the folder's index, replacing an earlier save of the same name.</summary>
    private async Task ListImageAsync(ImageReference image, RegistryManifest top, CancellationToken ct)
    {
        JsonArray kept = [];

        if (File.Exists(IndexPath) && JsonNode.Parse(await File.ReadAllTextAsync(IndexPath, ct))?["manifests"] is JsonArray existing)
        {
            foreach (JsonNode? entry in existing)
            {
                if (entry?["annotations"]?[RefName]?.GetValue<string>() != image.Name)
                {
                    kept.Add(entry?.DeepClone());
                }
            }
        }

        kept.Add(new JsonObject
        {
            ["mediaType"] = top.MediaType,
            ["digest"] = top.Digest,
            ["size"] = top.Bytes.Length,
            ["annotations"] = new JsonObject { [RefName] = image.Name },
        });

        JsonObject index = new()
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = RegistryManifest.OciIndex,
            ["manifests"] = kept,
        };

        await File.WriteAllTextAsync(IndexPath, index.ToJsonString(Indented) + "\n", ct);
    }

    // ── Loading ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Hands every image in the folder to the image cache, under the name the cache would have
    /// given it had it fetched the image itself.
    ///
    /// Safe to run again: the cache is asked what it already has, and only the rest is sent.
    /// </summary>
    public async Task<ImageBundleReport> LoadAsync(
        RegistryClient client, Uri cache, Action<string>? log, CancellationToken ct)
    {
        if (!File.Exists(IndexPath) || JsonNode.Parse(await File.ReadAllTextAsync(IndexPath, ct))?["manifests"] is not JsonArray listed)
        {
            throw new InstallAbortedException(
                $"{directory} is not a folder of saved images. Make one on a machine with internet "
                + "access using 'entkube-install images save', and carry the whole folder over.");
        }

        Tally tally = new();

        foreach (JsonNode? entry in listed)
        {
            string? name = entry?["annotations"]?[RefName]?.GetValue<string>();

            if (name is null)
            {
                // Something another tool put in the folder without saying what it is called.
                // There is no name to file it under, so it stays where it is.
                continue;
            }

            ImageReference image = ImageReference.Parse(name);
            string repository = image.CacheRepository;
            log?.Invoke(image.Name);

            // Before anything is sent, walk the whole image and make sure every piece of it is in
            // the folder. Finding a gap half way through would leave the cache holding part of an
            // image, on a site where the missing part cannot be fetched.

            string topDigest = entry!["digest"]!.GetValue<string>();
            string topType = entry["mediaType"]!.GetValue<string>();
            byte[] top = await ReadBlobAsync(topDigest, image.Name, ct);

            List<(string Digest, string MediaType, byte[] Bytes)> children = [];

            if (topType is RegistryManifest.OciIndex or RegistryManifest.DockerList)
            {
                foreach (JsonNode? child in JsonNode.Parse(top)!["manifests"]!.AsArray())
                {
                    string childDigest = child!["digest"]!.GetValue<string>();
                    string childType = child["mediaType"]!.GetValue<string>();
                    children.Add((childDigest, childType, await ReadBlobAsync(childDigest, image.Name, ct)));
                }
            }

            List<(string Digest, long Size)> pieces = children.Count > 0
                ? children.SelectMany(child => PiecesOf(child.MediaType, child.Bytes, image.Name)).Distinct().ToList()
                : PiecesOf(topType, top, image.Name).ToList();

            foreach ((string digest, _) in pieces)
            {
                if (!File.Exists(BlobPath(digest)))
                {
                    throw MissingPiece(digest, image.Name);
                }
            }

            // Pieces first. A registry refuses an image whose pieces it has not been given.

            foreach ((string digest, long size) in pieces)
            {
                if (await client.HasBlobAsync(cache, repository, digest, ct))
                {
                    tally.BlobsSkipped++;
                    continue;
                }

                log?.Invoke($"  sending {digest[..19]}  {Megabytes(size)}");

                string path = BlobPath(digest);
                await client.UploadBlobAsync(cache, repository, digest, () => File.OpenRead(path), ct);
                tally.BlobsCopied++;
                tally.Bytes += new FileInfo(path).Length;
            }

            // Then each per-machine image, filed by fingerprint, which the list will point at.

            foreach ((string digest, string mediaType, byte[] bytes) in children)
            {
                await client.PutManifestAsync(cache, repository, digest, mediaType, bytes, ct);
            }

            // And last of all the name people pull by. Until this moment the image does not exist
            // as far as a cluster is concerned; from this moment on it is complete.

            if (image.Tag is null || image.Digest is not null)
            {
                await client.PutManifestAsync(cache, repository, topDigest, topType, top, ct);
            }

            if (image.Tag is not null)
            {
                await client.PutManifestAsync(cache, repository, image.Tag, topType, top, ct);
            }

            tally.Images++;
        }

        return tally.Report;
    }

    // ── Handing images to Docker ─────────────────────────────────────────────────────────────────

    /// <summary>The full names of the images this folder holds.</summary>
    public IReadOnlyList<string> Listed() =>
        ListedEntries()
            .Select(entry => entry["annotations"]?[RefName]?.GetValue<string>())
            .OfType<string>()
            .ToList();

    private List<JsonNode> ListedEntries()
    {
        if (!File.Exists(IndexPath) || JsonNode.Parse(File.ReadAllText(IndexPath))?["manifests"] is not JsonArray listed)
        {
            throw new InstallAbortedException(
                $"{directory} is not a folder of saved images. Make one on a machine with internet "
                + "access using 'entkube-install images save', and carry the whole folder over.");
        }

        return listed.OfType<JsonNode>().ToList();
    }

    /// <summary>
    /// Writes some of the folder's images out as one archive file that <c>docker load</c> accepts.
    ///
    /// This is for the server's own Docker, not for the image cache. A cache is a registry, and is
    /// handed images piece by piece over the network. Docker on a server with no registry to pull
    /// from takes a single file instead, and runs containers from what is in it.
    ///
    /// An image built for several kinds of machine goes in for one of them only —
    /// <paramref name="platform"/>, the kind this server is — because that is all it can run.
    /// </summary>
    public void WriteDockerArchive(string path, IReadOnlyList<ImageReference> images, string platform)
    {
        List<JsonNode> listed = ListedEntries();

        // First work out, for every image, exactly which pieces go in — and make sure each one is
        // really in the folder. Nothing is written until all of that is known, so a folder with a
        // gap in it never produces half an archive.

        JsonArray dockerTable = [];
        JsonArray ociTable = [];
        List<string> blobs = [];

        foreach (ImageReference image in images)
        {
            JsonNode entry = listed.FirstOrDefault(e => e["annotations"]?[RefName]?.GetValue<string>() == image.Name)
                ?? throw new InstallAbortedException($"{directory} does not hold {image.Name}.");

            if (image.Tag is null)
            {
                throw new InstallAbortedException(
                    $"{image.Name} has no tag, and Docker needs one to know a loaded image by.");
            }

            string digest = entry["digest"]!.GetValue<string>();
            string mediaType = entry["mediaType"]!.GetValue<string>();
            byte[] bytes = ReadPiece(digest, image.Name);

            if (mediaType is RegistryManifest.OciIndex or RegistryManifest.DockerList)
            {
                // A list of builds, one per kind of machine. Take the one for this server.

                List<JsonNode> builds = JsonNode.Parse(bytes)!["manifests"]!.AsArray().OfType<JsonNode>().ToList();
                JsonNode? mine = builds.FirstOrDefault(build => PlatformOf(build) == platform);

                if (mine is null)
                {
                    string saved = string.Join(", ", builds.Select(PlatformOf).Where(p => p != "unknown/unknown").Distinct());

                    throw new InstallAbortedException(
                        $"{directory} holds {image.Name} for {saved}, but this server is {platform}. "
                        + $"Save it again with --platform {platform}, or without --platform at all.");
                }

                digest = mine["digest"]!.GetValue<string>();
                mediaType = mine["mediaType"]!.GetValue<string>();
                bytes = ReadPiece(digest, image.Name);
            }

            List<string> pieces = PiecesOf(mediaType, bytes, image.Name).Select(piece => piece.Digest).ToList();

            foreach (string piece in pieces)
            {
                if (!File.Exists(BlobPath(piece)))
                {
                    throw MissingFromFolder(piece, image.Name);
                }
            }

            blobs.Add(digest);
            blobs.AddRange(pieces);

            // Docker keeps images in one of two ways, depending on its version and settings, and
            // each way reads a different table of contents. Both are written, so either can load it.

            string name = $"{image.Registry}/{image.Repository}:{image.Tag}";

            dockerTable.Add(new JsonObject
            {
                ["Config"] = ArchivePath(pieces[0]),
                ["RepoTags"] = new JsonArray(name),
                ["Layers"] = new JsonArray(pieces.Skip(1).Select(layer => (JsonNode)ArchivePath(layer)).ToArray()),
            });

            ociTable.Add(new JsonObject
            {
                ["mediaType"] = mediaType,
                ["digest"] = digest,
                ["size"] = bytes.Length,
                ["annotations"] = new JsonObject
                {
                    ["io.containerd.image.name"] = name,
                    [RefName] = image.Tag,
                },
            });
        }

        JsonObject index = new()
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = RegistryManifest.OciIndex,
            ["manifests"] = ociTable,
        };

        // Now the archive itself: the two tables of contents first, then every piece once. Images
        // share pieces — two built on the same base carry the same bottom layers.

        try
        {
            using FileStream file = new(path, FileMode.Create, FileAccess.Write);
            using TarWriter archive = new(file, TarEntryFormat.Pax);

            WriteEntry(archive, "oci-layout", new MemoryStream(Encoding.UTF8.GetBytes("""{"imageLayoutVersion":"1.0.0"}""")));
            WriteEntry(archive, "index.json", new MemoryStream(Encoding.UTF8.GetBytes(index.ToJsonString())));
            WriteEntry(archive, "manifest.json", new MemoryStream(Encoding.UTF8.GetBytes(dockerTable.ToJsonString())));

            foreach (string blob in blobs.Distinct())
            {
                WriteEntry(archive, ArchivePath(blob), File.OpenRead(BlobPath(blob)));
            }
        }
        catch
        {
            // Half an archive is worse than none: it looks like something Docker could load.
            File.Delete(path);
            throw;
        }
    }

    private static string ArchivePath(string digest) => $"blobs/sha256/{digest["sha256:".Length..]}";

    private static void WriteEntry(TarWriter archive, string name, Stream content)
    {
        using (content)
        {
            archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = content });
        }
    }

    private byte[] ReadPiece(string digest, string image)
    {
        string path = BlobPath(digest);

        if (!File.Exists(path))
        {
            throw MissingFromFolder(digest, image);
        }

        return File.ReadAllBytes(path);
    }

    private InstallAbortedException MissingFromFolder(string digest, string image) => new(
        $"{directory} is missing piece {digest} of {image}. Copy the folder over again, or save it again.");

    private async Task<byte[]> ReadBlobAsync(string digest, string image, CancellationToken ct)
    {
        string path = BlobPath(digest);

        if (!File.Exists(path))
        {
            throw MissingPiece(digest, image);
        }

        return await File.ReadAllBytesAsync(path, ct);
    }

    private InstallAbortedException MissingPiece(string digest, string image) => new(
        $"{directory} is missing piece {digest} of {image}. Nothing of that image was sent. "
        + "Copy the folder over again, or save it again.");

    // ── Reading an image's description ───────────────────────────────────────────────────────────

    /// <summary>The pieces one image is made of: its settings first, then its layers in order.</summary>
    private static IEnumerable<(string Digest, long Size)> PiecesOf(string mediaType, byte[] bytes, string image)
    {
        if (mediaType is not (RegistryManifest.OciImage or RegistryManifest.DockerImage))
        {
            throw new InstallAbortedException(
                $"{image} is stored in a format this tool does not carry ({mediaType}). "
                + "Images published in the last several years do not use it; this one would need rebuilding.");
        }

        JsonNode manifest = JsonNode.Parse(bytes)!;

        if (manifest["config"] is JsonNode config)
        {
            yield return (config["digest"]!.GetValue<string>(), config["size"]?.GetValue<long>() ?? 0);
        }

        foreach (JsonNode? layer in manifest["layers"]?.AsArray() ?? [])
        {
            yield return (layer!["digest"]!.GetValue<string>(), layer["size"]?.GetValue<long>() ?? 0);
        }
    }

    /// <summary>The kind of machine one entry of a list is for, written the usual way: linux/amd64.</summary>
    private static string PlatformOf(JsonNode entry) =>
        $"{entry["platform"]?["os"]?.GetValue<string>() ?? "unknown"}/{entry["platform"]?["architecture"]?.GetValue<string>() ?? "unknown"}";

    private static string Megabytes(long bytes) => $"{bytes / 1024d / 1024d:0.0} MB";

    private sealed class Tally
    {
        public int Images { get; set; }

        public int BlobsCopied { get; set; }

        public int BlobsSkipped { get; set; }

        public long Bytes { get; set; }

        public ImageBundleReport Report => new(Images, BlobsCopied, BlobsSkipped, Bytes);
    }
}
