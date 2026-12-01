namespace EntKube.Web.Services;

/// <summary>
/// Where the image cache beside EntKube is, and the read-only account clusters pull from it with.
///
/// The installer writes these into the app's configuration when the operator chose to run a cache.
/// An install without one simply has none of them, and everything built on the cache stays out of
/// the way.
/// </summary>
public sealed record ImageCacheSettings(string Url, string Username, string Password)
{
    /// <summary>
    /// Reads the cache out of configuration, or answers "there is none".
    ///
    /// All three values or nothing. Half a configuration is not a cache: an endpoint without its
    /// password would be created in Harbor, look healthy, and then fail every pull with a sign-in
    /// error that points at Harbor rather than at the missing value.
    /// </summary>
    public static ImageCacheSettings? From(IConfiguration configuration)
    {
        string? url = configuration["ImageCache:Url"];
        string? username = configuration["ImageCache:PullUsername"];
        string? password = configuration["ImageCache:PullPassword"];

        if (string.IsNullOrWhiteSpace(url)
            || string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        return new ImageCacheSettings(url.Trim().TrimEnd('/'), username.Trim(), password);
    }
}

/// <summary>
/// The names the connection goes by inside a cluster's Harbor, and how an image is addressed once
/// it is there.
/// </summary>
public static class HarborImageCache
{
    /// <summary>The endpoint in Harbor that says where the cache is and how to sign in to it.</summary>
    public const string RegistryName = "entkube-image-cache";

    /// <summary>
    /// The Harbor project that pulls through the cache. It is part of every image address a cluster
    /// uses, so it is short, and changing it would break every one of those addresses.
    /// </summary>
    public const string ProjectName = "cache";

    /// <summary>
    /// Where a cluster pulls an image from once its Harbor is connected to the cache.
    ///
    /// The cache files every image under the registry it came from, so the registry has to be
    /// spelled out. "nginx" is shorthand only Docker Hub understands — its real name is
    /// docker.io/library/nginx — and that is undone here, the same way Docker itself does it.
    /// </summary>
    public static string PullAddress(string harborUrl, string image)
    {
        // The Harbor address is stored as a web address; an image address has no scheme.

        string harbor = harborUrl.Trim().TrimEnd('/');
        int scheme = harbor.IndexOf("://", StringComparison.Ordinal);

        if (scheme >= 0)
        {
            harbor = harbor[(scheme + 3)..];
        }

        // The first part of an image name is a registry only if it looks like a host: it has a dot
        // or a port in it, or it is "localhost". Otherwise the whole name belongs to Docker Hub.

        int slash = image.IndexOf('/');
        string first = slash < 0 ? string.Empty : image[..slash];
        bool namesRegistry = first.Contains('.') || first.Contains(':') || first == "localhost";

        string registry = namesRegistry ? first : "docker.io";
        string repository = namesRegistry ? image[(slash + 1)..] : image;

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

        return $"{harbor}/{ProjectName}/{registry}/{repository}";
    }
}

/// <summary>
/// What connecting one Harbor to the image cache would involve, decided from what that Harbor
/// already has.
///
/// The decision is kept apart from the calls that carry it out so it can be read and tested on its
/// own: pressing Connect twice must change nothing, a connection that stopped half way must be
/// finished rather than started again, and anything a person made under the same names must be
/// left alone.
/// </summary>
public sealed record HarborImageCachePlan
{
    /// <summary>Set when the connection must not be made. Says what is in the way and what to do.</summary>
    public string? Refusal { get; private init; }

    public bool CreateRegistry { get; private init; }

    public bool CreateProject { get; private init; }

    /// <summary>The endpoint already in Harbor, when there is one to build the project on.</summary>
    public long? ExistingRegistryId { get; private init; }

    /// <summary>True when the endpoint and the project are both already there and nothing is left to do.</summary>
    public bool IsConnected => Refusal is null && !CreateRegistry && !CreateProject;

    public static HarborImageCachePlan For(
        ImageCacheSettings cache,
        IReadOnlyList<HarborRegistryInfo> registries,
        IReadOnlyList<HarborProjectInfo> projects)
    {
        // First, look for an endpoint under our name. If there is one, it has to point at today's
        // cache. One that points elsewhere is what is left behind when the cache moves to a new
        // hostname, and a project built on it would pull from an address that no longer answers.

        HarborRegistryInfo? endpoint = registries.FirstOrDefault(r => r.Name == HarborImageCache.RegistryName);

        if (endpoint is not null && !SameAddress(endpoint.Url, cache.Url))
        {
            return new HarborImageCachePlan
            {
                Refusal = $"This Harbor already has a registry endpoint called \"{HarborImageCache.RegistryName}\", "
                    + $"but it points at {endpoint.Url} and the image cache is now at {cache.Url}. Remove that "
                    + "endpoint on the Registries tab (and the project that uses it), then connect again.",
            };
        }

        // Then the project. One that already pulls through our endpoint is ours. Anything else
        // under that name was made by a person for some other purpose, and is not ours to take.

        HarborProjectInfo? project = projects.FirstOrDefault(p => p.Name == HarborImageCache.ProjectName);

        if (project is not null && (endpoint is null || project.RegistryId != endpoint.Id))
        {
            return new HarborImageCachePlan
            {
                Refusal = $"This Harbor already has a project called \"{HarborImageCache.ProjectName}\" that does "
                    + "not pull through the image cache. The connection needs that name, because it becomes "
                    + "part of every image address. Rename or remove the project, then connect again.",
            };
        }

        // Nothing is in the way. Whatever is missing gets created; whatever is there is kept.

        return new HarborImageCachePlan
        {
            CreateRegistry = endpoint is null,
            ExistingRegistryId = endpoint?.Id,
            CreateProject = project is null,
        };
    }

    private static bool SameAddress(string? left, string right) =>
        string.Equals(left?.Trim().TrimEnd('/'), right.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
