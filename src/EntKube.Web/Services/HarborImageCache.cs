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
    /// The certificate of the authority that issued the cache's own, as PEM text — or nothing when
    /// the cache's certificate comes from an authority every machine already trusts.
    ///
    /// A site that brings its own certificate has it from an authority only that site knows. A
    /// cluster's Harbor checks the cache's certificate before pulling, and without this it cannot
    /// tell who vouches for it.
    /// </summary>
    public string? AuthorityPem { get; init; }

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

        return new ImageCacheSettings(url.Trim().TrimEnd('/'), username.Trim(), password)
        {
            AuthorityPem = ReadAuthority(configuration["ImageCache:CaFile"]),
        };
    }

    /// <summary>
    /// Reads the authority's certificate from the file the installer mounts into the app.
    ///
    /// No file is an ordinary answer, not a fault: most installs have none. And a file that cannot
    /// be read must not take the cache off the page with it — the connection still shows, and
    /// Harbor's own complaint about the certificate says what is missing.
    /// </summary>
    private static string? ReadAuthority(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            return null;
        }

        try
        {
            string pem = File.ReadAllText(file);

            return string.IsNullOrWhiteSpace(pem) ? null : pem;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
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
    /// The name inside the secret that Harbor reads its extra authorities from. Harbor's chart
    /// looks for exactly this name and no other.
    /// </summary>
    public const string AuthorityKey = "ca.crt";

    /// <summary>The Helm value that tells Harbor which secret holds the authorities it should trust.</summary>
    public const string BundleSecretValue = "caBundleSecretName";

    /// <summary>The secret, in Harbor's own namespace, that carries the authority behind the cache.</summary>
    public static string AuthoritySecretName(string releaseName) => $"{releaseName}-image-cache-ca";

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
/// What a Harbor has been told about which authorities to trust beyond the ones every machine
/// knows: the secret its chart is pointed at, and the authority EntKube has already handed it.
/// </summary>
public sealed record HarborTrust(string? BundleSecretName, string? AuthorityPem)
{
    /// <summary>A Harbor nobody has told anything.</summary>
    public static readonly HarborTrust None = new(null, null);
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

    /// <summary>
    /// True when the cache's certificate comes from the site's own authority and this Harbor has
    /// not been handed that authority's certificate yet — or holds an older one.
    /// </summary>
    public bool GiveAuthority { get; private init; }

    /// <summary>
    /// True when Harbor holds the authority but is not known to be using it yet. Harbor reads its
    /// authorities when its pods start, so one handed over takes effect the next time the
    /// component is applied. The proof that it has is an endpoint that reaches the cache; until
    /// there is one, the card keeps saying that Harbor has to be applied first.
    /// </summary>
    public bool AuthorityAwaitsApply { get; private init; }

    /// <summary>The endpoint already in Harbor, when there is one to build the project on.</summary>
    public long? ExistingRegistryId { get; private init; }

    /// <summary>True when the endpoint and the project are both already there and nothing is left to do.</summary>
    public bool IsConnected => Refusal is null && !CreateRegistry && !CreateProject && !GiveAuthority;

    public static HarborImageCachePlan For(
        ImageCacheSettings cache,
        IReadOnlyList<HarborRegistryInfo> registries,
        IReadOnlyList<HarborProjectInfo> projects,
        HarborTrust? trust = null)
    {
        trust ??= HarborTrust.None;

        // Before anything else: can this Harbor be made to trust the cache at all. Harbor takes
        // its extra authorities from a single named secret. If an operator has already pointed it
        // at one of their own, pointing it at ours would drop every authority in theirs — so that
        // is theirs to add to, and nothing is created until they have.

        bool ownAuthority = cache.AuthorityPem is not null;

        bool bundleIsSomebodyElses = ownAuthority
            && !string.IsNullOrWhiteSpace(trust.BundleSecretName)
            && !trust.BundleSecretName.EndsWith("-image-cache-ca", StringComparison.Ordinal);

        if (bundleIsSomebodyElses)
        {
            return new HarborImageCachePlan
            {
                Refusal = $"This Harbor already takes the authorities it trusts from a secret called \"{trust.BundleSecretName}\" "
                    + $"({HarborImageCache.BundleSecretValue} in its Helm values). The image cache's certificate comes from this "
                    + $"site's own authority, which Harbor has to trust as well. Add that authority's certificate to the "
                    + $"\"{HarborImageCache.AuthorityKey}\" entry of that secret, apply Harbor, and connect again.",
            };
        }

        // Harbor holds the authority when its chart is pointed at our secret and the secret
        // carries today's certificate. Anything less — never told, told and since unpointed, or
        // holding the one from before a renewal — means it has to be handed over.

        bool holdsIt = !string.IsNullOrWhiteSpace(trust.BundleSecretName)
            && SameCertificate(trust.AuthorityPem, cache.AuthorityPem);

        bool giveAuthority = ownAuthority && !holdsIt;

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
            GiveAuthority = giveAuthority,
            AuthorityAwaitsApply = ownAuthority && !giveAuthority
                && !string.Equals(endpoint?.Status, "healthy", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>The same certificate text, whatever happened to its line endings on the way.</summary>
    private static bool SameCertificate(string? left, string? right) =>
        left is not null && right is not null && Squeeze(left) == Squeeze(right);

    private static string Squeeze(string pem) =>
        new(pem.Where(character => !char.IsWhiteSpace(character)).ToArray());

    private static bool SameAddress(string? left, string right) =>
        string.Equals(left?.Trim().TrimEnd('/'), right.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
