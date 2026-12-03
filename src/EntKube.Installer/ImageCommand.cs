using System.Security.Cryptography.X509Certificates;
namespace EntKube.Installer;

public enum ImageCommandKind
{
    /// <summary>Fetch images into a folder, on a machine that can reach the internet.</summary>
    Save,

    /// <summary>Hand a folder of images to the image cache, on the site that cannot.</summary>
    Load,
}

/// <summary>Where the image cache is, and the account that is allowed to put images into it.</summary>
public sealed record ImageCacheTarget(Uri Url, RegistryLogin Login);

/// <summary>
/// The two commands that carry images across an air gap.
///
/// <c>entkube-install images save</c> runs on a machine with internet access. It reads a list of
/// images and fetches each one into a folder. That folder is carried over — on a disk, through
/// whatever one-way transfer the site allows — and <c>entkube-install images load</c> hands its
/// contents to the image cache on the far side. From then on clusters pull those images exactly as
/// they would from a cache that had fetched them itself.
/// </summary>
public sealed class ImageCommand
{
    public ImageCommandKind Kind { get; private init; }

    /// <summary>The text file listing what to save, one image per line.</summary>
    public string? ImagesFile { get; private set; }

    /// <summary>
    /// Also save the images EntKube itself runs as, so that the server can be installed from the
    /// folder. They are a separate matter from the list: the list is for clusters.
    /// </summary>
    public bool WithInstallerImages { get; private set; }

    /// <summary>Which EntKube to save for the installer: the registry it is published to, and the version.</summary>
    public string Registry { get; private set; } = "entit.azurecr.io";

    public string ImageTag { get; private set; } = "latest";

    /// <summary>The folder of saved images: written by save, read by load.</summary>
    public string Bundle { get; private set; } = string.Empty;

    /// <summary>Kinds of machine to save for, such as linux/amd64. Empty means all of them.</summary>
    public IReadOnlyList<string> Platforms { get; private set; } = [];

    /// <summary>The install directory, where .env says where the cache is and how to write to it.</summary>
    public string Directory { get; private set; } = Environment.CurrentDirectory;

    public string? CacheUrl { get; private set; }

    /// <summary>
    /// Accept whatever certificate the cache presents. For a site whose cache has a certificate
    /// from its own authority, which the machine running the load has not been told to trust.
    /// </summary>
    public bool SkipTlsVerify { get; private set; }

    /// <summary>Reads everything after the word "images" on the command line.</summary>
    public static ImageCommand Parse(string[] args)
    {
        ImageCommand command = new()
        {
            Kind = args.FirstOrDefault() switch
            {
                "save" => ImageCommandKind.Save,
                "load" => ImageCommandKind.Load,
                null => throw new InstallAbortedException("'images' needs to be told what to do: save or load. Try --help."),
                string other => throw new InstallAbortedException($"'images {other}' is not a command. It is save or load."),
            },
        };

        string Value(ref int i, string flag) => ++i < args.Length
            ? args[i]
            : throw new InstallAbortedException($"{flag} needs a value.");

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i], command.Kind)
            {
                case ("--images", ImageCommandKind.Save): command.ImagesFile = Value(ref i, "--images"); break;
                case ("--installer", ImageCommandKind.Save): command.WithInstallerImages = true; break;
                case ("--registry", ImageCommandKind.Save): command.Registry = Value(ref i, "--registry"); break;
                case ("--image-tag", ImageCommandKind.Save): command.ImageTag = Value(ref i, "--image-tag"); break;
                case ("--output", ImageCommandKind.Save): command.Bundle = Path.GetFullPath(Value(ref i, "--output")); break;

                case ("--platform", ImageCommandKind.Save):
                    command.Platforms = Value(ref i, "--platform")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;

                case ("--bundle", ImageCommandKind.Load): command.Bundle = Path.GetFullPath(Value(ref i, "--bundle")); break;
                case ("--directory" or "-C", ImageCommandKind.Load): command.Directory = Path.GetFullPath(Value(ref i, args[i])); break;
                case ("--cache-url", ImageCommandKind.Load): command.CacheUrl = Value(ref i, "--cache-url"); break;
                case ("--skip-tls-verify", ImageCommandKind.Load): command.SkipTlsVerify = true; break;

                default:
                    throw new InstallAbortedException($"Unknown option '{args[i]}' for images {args[0]}. Try --help.");
            }
        }

        // Neither command can guess the things only the operator knows.

        if (command.Kind == ImageCommandKind.Save && command.ImagesFile is null && !command.WithInstallerImages)
        {
            throw new InstallAbortedException(
                "images save needs to be told what to save: --images <file>, a text file with one image "
                + "per line, or --installer for the images EntKube itself runs as. Or both.");
        }

        if (command.Kind == ImageCommandKind.Save && command.Bundle.Length == 0)
        {
            throw new InstallAbortedException("images save needs --output <folder>: where to put the saved images.");
        }

        if (command.Kind == ImageCommandKind.Load && command.Bundle.Length == 0)
        {
            throw new InstallAbortedException("images load needs --bundle <folder>: the folder images save made.");
        }

        return command;
    }

    /// <summary>
    /// Everything this save is to fetch: the installer's own images when asked for, then whatever
    /// the list names. An image that is on both is fetched once.
    /// </summary>
    public IReadOnlyList<ImageReference> ImagesToSave(string? listText)
    {
        List<ImageReference> images = [];

        if (WithInstallerImages)
        {
            images.AddRange(InstallerImages.Everything(Registry, ImageTag));
        }

        if (listText is not null)
        {
            images.AddRange(ImageList.Parse(listText));
        }

        return images.DistinctBy(image => image.Name).ToList();
    }

    /// <summary>
    /// Works out where the cache is and how to write to it, from the install's own .env.
    ///
    /// The cache has two accounts. The one clusters use can only read; images go in as the other.
    /// Its password was generated by the installer and lives only in .env, which is why the load
    /// is pointed at the install directory rather than being given a password.
    /// </summary>
    public ImageCacheTarget ResolveCache(EnvFile env)
    {
        string? mode = env.Get("IMAGE_CACHE");
        string? domain = env.Get("IMAGE_CACHE_DOMAIN");
        string? password = env.Get("IMAGE_CACHE_PUSH_PASSWORD");

        if (mode is not ("offline" or "pull-through") || string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(password))
        {
            throw new InstallAbortedException(
                $"The install in {Directory} has no image cache to load into. Run entkube-install there "
                + "with --image-cache offline first, or point --directory at the right install.");
        }

        string address = CacheUrl ?? $"https://{domain}";

        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? url) || url.Scheme is not ("https" or "http"))
        {
            throw new InstallAbortedException($"--cache-url must be a web address, not '{address}'.");
        }

        return new ImageCacheTarget(url, new RegistryLogin(Renderer.ImageCachePushUser, password));
    }

    /// <summary>The certificates a server sent along with its own — the links back towards its authority.</summary>
    private static X509Certificate2Collection? SentAlong(X509Chain? chain)
    {
        if (chain is null)
        {
            return null;
        }

        X509Certificate2Collection links = [];

        foreach (X509ChainElement element in chain.ChainElements)
        {
            links.Add(element.Certificate);
        }

        return links;
    }

    /// <summary>Carries the command out, saying what it is doing as it goes.</summary>
    public async Task RunAsync(Prompt prompt, CancellationToken ct)
    {
        // Layers can be gigabytes and links across to a secure site can be slow. No single
        // transfer is given up on for taking long; Ctrl-C is how an operator stops one.

        using HttpClientHandler handler = new();

        // The cache's certificate may come from the site's own authority, which this server's own
        // list of authorities need not include. The installer was handed that authority and keeps
        // its certificate beside the compose file — so loading from the server itself trusts it,
        // without anyone touching the server's trust store or switching the check off.

        string authorityPath = Path.Combine(Directory, "tls-ca.crt");
        string? authority = Kind == ImageCommandKind.Load && File.Exists(authorityPath)
            ? await File.ReadAllTextAsync(authorityPath, ct)
            : null;

        if (SkipTlsVerify)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }
        else if (authority is not null)
        {
            handler.ServerCertificateCustomValidationCallback = (_, served, chain, complaints) =>
                ProvidedCertificate.Accepts(complaints, served, SentAlong(chain), authority);
        }

        using HttpClient http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        ImageBundle bundle = new(Bundle);

        if (Kind == ImageCommandKind.Save)
        {
            if (ImagesFile is not null && !File.Exists(ImagesFile))
            {
                throw new InstallAbortedException($"There is no image list at {ImagesFile}.");
            }

            IReadOnlyList<ImageReference> images = ImagesToSave(
                ImagesFile is null ? null : await File.ReadAllTextAsync(ImagesFile, ct));

            prompt.Heading($"Saving {images.Count} image(s) into {Bundle}");

            // Private registries are signed in to with the logins Docker already holds here.
            RegistryClient client = new(http, RegistryLogin.FromDockerConfig());
            ImageBundleReport saved = await bundle.SaveAsync(client, images, Platforms, prompt.Info, ct);

            prompt.Blank();
            prompt.Step("images saved", saved.Images.ToString());
            prompt.Step("pieces fetched", $"{saved.BlobsCopied} ({saved.BytesCopied / 1024d / 1024d:0.0} MB)");
            prompt.Step("pieces already there", saved.BlobsSkipped.ToString());
            prompt.Blank();
            prompt.Info("Carry the whole folder over, then on the EntKube server:");

            if (WithInstallerImages)
            {
                prompt.Info($"  entkube-install --image-bundle <folder> --registry {Registry} --image-tag {ImageTag} ...");
            }

            if (ImagesFile is not null)
            {
                prompt.Info("  entkube-install images load --bundle <folder> --directory <install directory>");
            }

            return;
        }

        string envPath = Path.Combine(Directory, ".env");
        ImageCacheTarget target = ResolveCache(File.Exists(envPath) ? EnvFile.Load(envPath) : new EnvFile());

        prompt.Heading($"Loading images from {Bundle} into {target.Url}");

        if (SkipTlsVerify)
        {
            prompt.Warn("Not checking the cache's certificate. The push password is sent to whatever answers at that address.");
        }

        RegistryClient cache = new(http, _ => target.Login)
        {
            UntrustedCertificateAdvice = authority is null
                ? "If it is from your own authority, give that authority's certificate to the installer "
                  + $"(entkube-install --non-interactive --directory {Directory} --tls-ca <file>) and load again, "
                  + "or add it to this machine's trusted certificates. --skip-tls-verify skips the check, and "
                  + "sends the push password to whatever answers at that address."
                : $"The authority installed with EntKube ({authorityPath}) does not vouch for it either. "
                  + "If the certificate was renewed under a new authority, run the installer again with --tls-ca.",
        };
        ImageBundleReport loaded = await bundle.LoadAsync(cache, target.Url, prompt.Info, ct);

        prompt.Blank();
        prompt.Step("images loaded", loaded.Images.ToString());
        prompt.Step("pieces sent", $"{loaded.BlobsCopied} ({loaded.BytesCopied / 1024d / 1024d:0.0} MB)");
        prompt.Step("pieces already there", loaded.BlobsSkipped.ToString());
    }
}
