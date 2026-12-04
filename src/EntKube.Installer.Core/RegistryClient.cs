using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EntKube.Installer;

/// <summary>
/// A name and password for one registry.
/// </summary>
public sealed record RegistryLogin(string Username, string Password)
{
    /// <summary>
    /// Finds the logins Docker already has on this machine, so nobody has to type a password onto a
    /// command line where it would sit in the shell history.
    ///
    /// Only logins written into Docker's own file are found. A machine that keeps them in the
    /// system keychain instead has none here, and its registries are simply asked without a login.
    /// </summary>
    public static Func<string, RegistryLogin?> FromDockerConfig(string? path = null)
    {
        // Docker keeps the file in its own folder under the home directory, unless told otherwise.

        string file = path ?? Path.Combine(
            Environment.GetEnvironmentVariable("DOCKER_CONFIG")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker"),
            "config.json");

        Dictionary<string, RegistryLogin> found = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file))?["auths"] is JsonObject auths)
            {
                foreach (KeyValuePair<string, JsonNode?> entry in auths)
                {
                    // Each login is the name and password joined by a colon, then encoded.

                    string? encoded = entry.Value?["auth"]?.GetValue<string>();

                    if (string.IsNullOrEmpty(encoded))
                    {
                        continue;
                    }

                    string plain = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                    int colon = plain.IndexOf(':');

                    if (colon > 0)
                    {
                        found[entry.Key] = new RegistryLogin(plain[..colon], plain[(colon + 1)..]);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or IOException or InvalidOperationException)
        {
            // A file we cannot read is the same as no logins. Public images still work without one,
            // and a private registry will say clearly that it wants a login.
        }

        return host =>
        {
            // Docker files a login under the address that was typed at "docker login", which for
            // Docker Hub is an old address nothing else uses any more.

            string[] names = host is "registry-1.docker.io"
                ? [host, "https://index.docker.io/v1/", "index.docker.io", "docker.io"]
                : [host, "https://" + host];

            foreach (string name in names)
            {
                if (found.TryGetValue(name, out RegistryLogin? login))
                {
                    return login;
                }
            }

            return null;
        };
    }
}

/// <summary>
/// The description of an image, or of a list of images, exactly as a registry handed it over.
/// The bytes are kept untouched because the fingerprint is taken over them: re-writing the same
/// content with different spacing would make it a different image.
/// </summary>
public sealed record RegistryManifest(string MediaType, string Digest, byte[] Bytes)
{
    public const string OciIndex = "application/vnd.oci.image.index.v1+json";
    public const string OciImage = "application/vnd.oci.image.manifest.v1+json";
    public const string DockerList = "application/vnd.docker.distribution.manifest.list.v2+json";
    public const string DockerImage = "application/vnd.docker.distribution.manifest.v2+json";

    /// <summary>True when this is a list of images for different kinds of machine, not one image.</summary>
    public bool IsList => MediaType is OciIndex or DockerList;

    public static string DigestOf(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
}

/// <summary>
/// Talks to a container registry: asks for images and their pieces, and hands pieces over.
///
/// Every registry speaks the same language for this, whether it is Docker Hub or the image cache
/// beside EntKube. What differs is how each wants a caller to identify itself, so that is the part
/// this class works out as it goes: it asks plainly first, and when the registry says "who are
/// you?", it answers in the way that registry asked for.
/// </summary>
public sealed partial class RegistryClient(HttpClient http, Func<string, RegistryLogin?>? logins = null)
{
    private readonly Dictionary<string, AuthenticationHeaderValue> _passes = new(StringComparer.Ordinal);

    /// <summary>
    /// What to tell the operator when a registry's certificate is not trusted here. The way out
    /// depends on who is asking — loading into the site's own cache has options that fetching from
    /// a public registry does not — so whoever makes the client says it.
    /// </summary>
    public string? UntrustedCertificateAdvice { get; init; }

    /// <summary>Fetches the description of an image by its tag or its fingerprint.</summary>
    public async Task<RegistryManifest> GetManifestAsync(
        Uri registry, string repository, string reference, CancellationToken ct)
    {
        using HttpResponseMessage response = await SendAsync(
            registry,
            repository,
            () =>
            {
                HttpRequestMessage request = new(HttpMethod.Get, new Uri(registry, $"/v2/{repository}/manifests/{reference}"));

                // A registry only hands over a kind of description the caller says it can read.
                // Without the list kinds, an image built for several machines would come back as
                // just one of them.
                request.Headers.Accept.ParseAdd(RegistryManifest.OciIndex);
                request.Headers.Accept.ParseAdd(RegistryManifest.DockerList);
                request.Headers.Accept.ParseAdd(RegistryManifest.OciImage);
                request.Headers.Accept.ParseAdd(RegistryManifest.DockerImage);
                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InstallAbortedException($"{registry.Authority} has no image {repository} at {reference}.");
        }

        Require(response, registry, $"the description of {repository} at {reference}");

        byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
        string digest = RegistryManifest.DigestOf(bytes);

        // Asked for by fingerprint, the answer must have that fingerprint. Anything else is a
        // different image than the one that was pinned.

        if (reference.StartsWith("sha256:", StringComparison.Ordinal) && reference != digest)
        {
            throw new InstallAbortedException(
                $"{registry.Authority} answered for {repository} at {reference} with something whose "
                + $"fingerprint is {digest}. Not keeping it.");
        }

        return new RegistryManifest(MediaTypeOf(response, bytes), digest, bytes);
    }

    /// <summary>Copies one piece of an image into <paramref name="target"/>.</summary>
    public async Task DownloadBlobAsync(
        Uri registry, string repository, string digest, Stream target, CancellationToken ct)
    {
        // Only the headers are waited for here. A layer can be gigabytes, and it is copied straight
        // through to where it is going rather than held in memory first.

        using HttpResponseMessage response = await SendAsync(
            registry,
            repository,
            () => new HttpRequestMessage(HttpMethod.Get, new Uri(registry, $"/v2/{repository}/blobs/{digest}")),
            HttpCompletionOption.ResponseHeadersRead,
            ct);

        Require(response, registry, $"piece {digest} of {repository}");

        await using Stream body = await response.Content.ReadAsStreamAsync(ct);
        await body.CopyToAsync(target, ct);
    }

    /// <summary>Asks whether the registry already has a piece, so it is not sent twice.</summary>
    public async Task<bool> HasBlobAsync(Uri registry, string repository, string digest, CancellationToken ct)
    {
        using HttpResponseMessage response = await SendAsync(
            registry,
            repository,
            () => new HttpRequestMessage(HttpMethod.Head, new Uri(registry, $"/v2/{repository}/blobs/{digest}")),
            HttpCompletionOption.ResponseHeadersRead,
            ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        Require(response, registry, $"piece {digest} of {repository}");
        return true;
    }

    /// <summary>Hands one piece of an image to the registry.</summary>
    public async Task UploadBlobAsync(
        Uri registry, string repository, string digest, Func<Stream> open, CancellationToken ct)
    {
        // Handing a piece over takes two steps. First the registry is asked for somewhere to put
        // it, and it answers with an address.

        using HttpResponseMessage started = await SendAsync(
            registry,
            repository,
            () => new HttpRequestMessage(HttpMethod.Post, new Uri(registry, $"/v2/{repository}/blobs/uploads/")),
            HttpCompletionOption.ResponseContentRead,
            ct);

        Require(started, registry, $"somewhere to put piece {digest} of {repository}");

        Uri? location = started.Headers.Location;

        if (location is null)
        {
            throw new InstallAbortedException(
                $"{registry.Authority} agreed to take a piece of {repository} but did not say where to send it.");
        }

        // Then the piece is sent to that address together with the fingerprint it should have. The
        // registry checks the two against each other, so a piece damaged on the way is refused
        // rather than stored.

        Uri absolute = location.IsAbsoluteUri ? location : new Uri(registry, location);
        string separator = absolute.Query.Length > 0 ? "&" : "?";
        Uri destination = new(absolute.AbsoluteUri + separator + "digest=" + Uri.EscapeDataString(digest));

        using HttpResponseMessage finished = await SendAsync(
            registry,
            repository,
            () =>
            {
                HttpRequestMessage request = new(HttpMethod.Put, destination) { Content = new StreamContent(open()) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            ct);

        Require(finished, registry, $"handing over piece {digest} of {repository}");
    }

    /// <summary>
    /// Files the description of an image under a tag or a fingerprint. This is what makes the image
    /// exist as far as anyone pulling is concerned, so it comes after every piece it mentions.
    /// </summary>
    public async Task PutManifestAsync(
        Uri registry, string repository, string reference, string mediaType, byte[] bytes, CancellationToken ct)
    {
        using HttpResponseMessage response = await SendAsync(
            registry,
            repository,
            () =>
            {
                HttpRequestMessage request = new(HttpMethod.Put, new Uri(registry, $"/v2/{repository}/manifests/{reference}"))
                {
                    Content = new ByteArrayContent(bytes),
                };

                request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            ct);

        Require(response, registry, $"filing {repository} at {reference}");
    }

    // ── Getting let in ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Sends one request, identifying ourselves if the registry asks.
    ///
    /// The request is built by a function rather than passed in, because it may have to be sent
    /// twice — once to be asked who we are, once more with the answer — and a request that has
    /// been sent cannot be sent again.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        Uri registry,
        string repository,
        Func<HttpRequestMessage> build,
        HttpCompletionOption completion,
        CancellationToken ct)
    {
        string key = $"{registry.Authority}|{repository}";

        try
        {
            // First try with whatever let us in last time, or with nothing at all.

            HttpRequestMessage first = build();
            first.Headers.Authorization = _passes.GetValueOrDefault(key);

            HttpResponseMessage response = await http.SendAsync(first, completion, ct);

            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return response;
            }

            // The registry wants to know who is asking, and says how it wants to be told. A pass we
            // already hold may simply not cover this — one for reading does not cover writing — so
            // this is worked out afresh every time we are turned away.

            AuthenticationHeaderValue? pass = await NegotiateAsync(registry, response, ct);
            response.Dispose();

            if (pass is null)
            {
                throw new InstallAbortedException(
                    $"{registry.Authority} wants a sign-in for {repository} and there is none to give it. "
                    + $"Run 'docker login {registry.Authority}' on this machine first.");
            }

            _passes[key] = pass;

            HttpRequestMessage second = build();
            second.Headers.Authorization = pass;

            HttpResponseMessage answer = await http.SendAsync(second, completion, ct);

            if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                HttpStatusCode status = answer.StatusCode;
                answer.Dispose();

                throw new InstallAbortedException(
                    $"{registry.Authority} would not accept the sign-in for {repository} "
                    + $"(it answered {(int)status}). Check the name and password it was given.");
            }

            return answer;
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException untrusted)
        {
            // The registry was reached; it was its certificate that was turned down. What .NET says
            // about that on the outside is "see inner exception", so the inside is what is shown.

            throw new InstallAbortedException(
                $"{registry.Authority} showed a certificate this machine does not trust. {untrusted.Message}"
                + (UntrustedCertificateAdvice is null ? string.Empty : $"\n{UntrustedCertificateAdvice}"));
        }
        catch (HttpRequestException ex)
        {
            throw new InstallAbortedException($"Could not reach {registry.Authority}: {ex.Message}");
        }
    }

    /// <summary>
    /// Works out how to identify ourselves from what the registry said when it turned us away.
    /// Answers nothing when it asked for something we do not have.
    /// </summary>
    private async Task<AuthenticationHeaderValue?> NegotiateAsync(
        Uri registry, HttpResponseMessage refusal, CancellationToken ct)
    {
        RegistryLogin? login = logins?.Invoke(registry.Authority);

        foreach (AuthenticationHeaderValue challenge in refusal.Headers.WwwAuthenticate)
        {
            // The simple kind: a name and password, sent along with every request.

            if (challenge.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            {
                return login is null ? null : Basic(login);
            }

            if (!challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The other kind: the registry names a desk that hands out short-lived passes, and what
            // the pass has to cover. Public images get a pass without a login; private ones need
            // one shown at the desk.

            Dictionary<string, string> asked = ChallengePart().Matches(challenge.Parameter ?? string.Empty)
                .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.OrdinalIgnoreCase);

            if (!asked.TryGetValue("realm", out string? realm))
            {
                return null;
            }

            List<string> query = [];

            if (asked.TryGetValue("service", out string? service))
            {
                query.Add("service=" + Uri.EscapeDataString(service));
            }

            if (asked.TryGetValue("scope", out string? scope))
            {
                query.Add("scope=" + Uri.EscapeDataString(scope));
            }

            HttpRequestMessage request = new(HttpMethod.Get, realm + (realm.Contains('?') ? "&" : "?") + string.Join("&", query));
            request.Headers.Authorization = login is null ? null : Basic(login);

            using HttpResponseMessage response = await http.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            JsonNode? body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            string? token = body?["token"]?.GetValue<string>() ?? body?["access_token"]?.GetValue<string>();

            return string.IsNullOrEmpty(token) ? null : new AuthenticationHeaderValue("Bearer", token);
        }

        return null;
    }

    private static AuthenticationHeaderValue Basic(RegistryLogin login) => new(
        "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login.Username}:{login.Password}")));

    [GeneratedRegex("(\\w+)=\"([^\"]*)\"")]
    private static partial Regex ChallengePart();

    // ── Reading answers ──────────────────────────────────────────────────────────────────────────

    private static void Require(HttpResponseMessage response, Uri registry, string what)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InstallAbortedException(
                $"{registry.Authority} answered {(int)response.StatusCode} when asked for {what}.");
        }
    }

    /// <summary>
    /// Says what kind of description came back. The registry normally labels its answer; when it
    /// does not, the description says so itself, and failing that its shape gives it away.
    /// </summary>
    private static string MediaTypeOf(HttpResponseMessage response, byte[] bytes)
    {
        string? labelled = response.Content.Headers.ContentType?.MediaType;

        if (labelled is RegistryManifest.OciIndex or RegistryManifest.OciImage
            or RegistryManifest.DockerList or RegistryManifest.DockerImage)
        {
            return labelled;
        }

        JsonNode? node = JsonNode.Parse(bytes);
        string? stated = node?["mediaType"]?.GetValue<string>();

        if (!string.IsNullOrEmpty(stated))
        {
            return stated;
        }

        return node?["manifests"] is not null ? RegistryManifest.OciIndex : RegistryManifest.OciImage;
    }
}
