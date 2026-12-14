using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EntKube.Web.Data;

namespace EntKube.Web.Services.BareMetal;

/// <summary>Where a machine's management controller is and how EntKube shows who it is.</summary>
/// <param name="Endpoint">Such as <c>https://10.0.9.41</c>.</param>
/// <param name="SystemPath">Which of its systems, or nothing to let the controller say (it must then have exactly one).</param>
/// <param name="PinnedFingerprint">The certificate the controller must show, or nothing the first time, when whatever it shows is written down.</param>
public sealed record PowerSwitchAddress(string Endpoint, string? SystemPath, string User, string Password, string? PinnedFingerprint);

/// <summary>One question to a controller, or one order.</summary>
public sealed record RedfishRequest(PowerSwitchAddress To, HttpMethod Method, string Path, string? Body);

/// <summary>
/// What came back. <paramref name="Status"/> is 0 when nothing came back at all, and
/// <paramref name="Problem"/> then says why in words for the operator.
/// </summary>
public sealed record RedfishAnswer(int Status, string Body, string? CertificateFingerprint, string? Problem = null);

/// <summary>
/// Carries one request to a controller and brings the answer back. A function, so that the
/// rules about what to ask and how to read the answer can be tested without a controller.
/// </summary>
public delegate Task<RedfishAnswer> RedfishTransport(RedfishRequest request, CancellationToken ct);

/// <summary>What a controller said about its machine.</summary>
/// <param name="ResetPath">Where an order to switch it is sent.</param>
/// <param name="ResetTypes">The orders the controller says it takes, or none when it does not say.</param>
/// <param name="CertificateFingerprint">The certificate it showed while saying so.</param>
public sealed record PowerReading(
    BareMetalPowerState State,
    string SystemPath,
    string? Uuid,
    string? Serial,
    string ResetPath,
    IReadOnlyList<string> ResetTypes,
    string CertificateFingerprint);

/// <summary>A reading, or why there is none.</summary>
public sealed record PowerAnswer(PowerReading? Reading, string? Problem)
{
    public static PowerAnswer Failed(string why) => new PowerAnswer(null, why);
}

/// <summary>
/// Speaks Redfish, the language management controllers share, as far as switching a machine
/// on and off needs: find the machine among the controller's systems, read whether it is on
/// and what it is called, and send the order.
///
/// A controller's answers name the paths to ask next. Those are only followed on the
/// controller itself: a path that is not a plain path on the same address is refused, so a
/// controller cannot send EntKube, with a password in hand, to somewhere else.
/// </summary>
public class RedfishClient(RedfishTransport send)
{
    private const string Systems = "/redfish/v1/Systems";

    /// <summary>
    /// Ask the controller about its machine. When the address names no system, the
    /// controller is asked which it has, and it must have exactly one.
    /// </summary>
    public async Task<PowerAnswer> ReadAsync(PowerSwitchAddress address, CancellationToken ct = default)
    {
        string? systemPath = address.SystemPath;

        if (string.IsNullOrWhiteSpace(systemPath))
        {
            // Which systems does it have? A controller on a server's own board has one. One
            // that looks after a whole chassis has several, and then a person says which.

            (JsonElement? list, string? listProblem, _) = await AskAsync(address, Systems, ct);

            if (list is null)
            {
                return PowerAnswer.Failed(listProblem!);
            }

            List<string> members = [];

            if (list.Value.TryGetProperty("Members", out JsonElement all) && all.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement member in all.EnumerateArray())
                {
                    string? path = Text(member, "@odata.id");

                    if (path is not null)
                    {
                        members.Add(path);
                    }
                }
            }

            if (members.Count != 1)
            {
                return PowerAnswer.Failed(members.Count == 0
                    ? "The controller answered and named no machine."
                    : $"The controller looks after {members.Count} machines ({string.Join(", ", members.Take(5))}). Say which one this is.");
            }

            systemPath = members[0];
        }

        if (!RedfishRules.IsAPathOnTheController(systemPath))
        {
            return PowerAnswer.Failed($"\"{systemPath}\" is not a place on the controller.");
        }

        (JsonElement? system, string? problem, string? fingerprint) = await AskAsync(address, systemPath, ct);

        if (system is null)
        {
            return PowerAnswer.Failed(problem!);
        }

        // Where the order to switch it goes, and which orders it takes. Both are for the
        // controller to say; a controller that says neither is not one we can switch.

        string? resetPath = null;
        List<string> resetTypes = [];

        if (system.Value.TryGetProperty("Actions", out JsonElement actions)
            && actions.ValueKind == JsonValueKind.Object
            && actions.TryGetProperty("#ComputerSystem.Reset", out JsonElement reset)
            && reset.ValueKind == JsonValueKind.Object)
        {
            resetPath = Text(reset, "target");

            if (reset.TryGetProperty("ResetType@Redfish.AllowableValues", out JsonElement allowed) && allowed.ValueKind == JsonValueKind.Array)
            {
                resetTypes = [.. allowed.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)];
            }
        }

        if (resetPath is null || !RedfishRules.IsAPathOnTheController(resetPath))
        {
            return PowerAnswer.Failed("The controller answered, and did not say how its machine is switched on and off.");
        }

        PowerReading reading = new PowerReading(
            RedfishRules.StateOf(Text(system.Value, "PowerState")),
            systemPath,
            RedfishRules.Kept(Text(system.Value, "UUID")),
            RedfishRules.Kept(Text(system.Value, "SerialNumber")),
            resetPath,
            resetTypes,
            fingerprint!);

        return new PowerAnswer(reading, null);
    }

    /// <summary>
    /// Switch the machine on, or off. Off is at once, the way holding the button does it:
    /// this is for a machine that has been wiped or never started, and nothing on it is
    /// waited for. Returns nothing when the controller took the order, and otherwise why not.
    /// </summary>
    public async Task<string?> SwitchAsync(PowerSwitchAddress address, PowerReading reading, bool on, CancellationToken ct = default)
    {
        string? order = RedfishRules.OrderFor(on, reading.ResetTypes);

        if (order is null)
        {
            return $"The controller does not take an order to switch its machine {(on ? "on" : "off")}; it takes: {string.Join(", ", reading.ResetTypes)}.";
        }

        string body = JsonSerializer.Serialize(new Dictionary<string, string> { ["ResetType"] = order });
        RedfishAnswer answer = await send(new RedfishRequest(address, HttpMethod.Post, reading.ResetPath, body), ct);

        if (answer.Problem is not null)
        {
            return answer.Problem;
        }

        return answer.Status is >= 200 and < 300
            ? null
            : $"The controller refused the order \"{order}\" ({answer.Status}): {RedfishRules.WhatItSaid(answer.Body)}";
    }

    /// <summary>Ask for one page and read it as JSON.</summary>
    private async Task<(JsonElement? Page, string? Problem, string? Fingerprint)> AskAsync(PowerSwitchAddress address, string path, CancellationToken ct)
    {
        RedfishAnswer answer = await send(new RedfishRequest(address, HttpMethod.Get, path, null), ct);

        if (answer.Problem is not null)
        {
            return (null, answer.Problem, null);
        }

        if (answer.Status is 401 or 403)
        {
            return (null, "The controller did not accept the user name and password.", null);
        }

        if (answer.Status is < 200 or >= 300)
        {
            return (null, $"The controller answered {answer.Status} when asked for {path}: {RedfishRules.WhatItSaid(answer.Body)}", null);
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(answer.Body);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, $"What answered at {path} is not a management controller that speaks Redfish.", null);
            }

            return (document.RootElement.Clone(), null, answer.CertificateFingerprint);
        }
        catch (JsonException)
        {
            return (null, $"What answered at {path} is not a management controller that speaks Redfish.", null);
        }
    }

    private static string? Text(JsonElement from, string name) =>
        from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>The small decisions about what a controller said, kept apart so that each can be tested by itself.</summary>
public static class RedfishRules
{
    /// <summary>How long EntKube waits for a controller. They are slow, and a pass that waits for one holds up the rest.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// <summary>No answer of a controller's needs to be longer than this.</summary>
    public const int LongestAnswer = 1024 * 1024;

    /// <summary>
    /// Where a controller answers must be an address EntKube speaks to over TLS and nothing
    /// more: no user name in it, no path, no question. Returns nothing when it is, and
    /// otherwise what is wrong with it.
    /// </summary>
    public static string? WhyNotAnEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return "Give the controller's address, such as https://10.0.9.41.";
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return "The controller's address must begin with https://. A password is sent with every question.";
        }

        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
        {
            return "Give the controller's address only, such as https://10.0.9.41, without a user name, a path or a question after it.";
        }

        return null;
    }

    /// <summary>The address as it is kept: lower case, no slash at the end.</summary>
    public static string Tidy(string endpoint) => new Uri(endpoint.Trim()).GetLeftPart(UriPartial.Authority).ToLowerInvariant();

    /// <summary>
    /// Is this a plain path on the controller itself? Its answers name where to ask next,
    /// and EntKube goes there with the password.
    /// </summary>
    public static bool IsAPathOnTheController(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.Length <= 300
        && path.StartsWith('/')
        && !path.StartsWith("//", StringComparison.Ordinal)
        && !path.Contains('\\')
        && !path.Contains('?')
        && !path.Contains('#')
        && !path.Contains("..", StringComparison.Ordinal)
        && path.All(c => c > ' ' && c < 127);

    /// <summary>What a controller's word for the power means to us.</summary>
    public static BareMetalPowerState StateOf(string? said) => said switch
    {
        "On" => BareMetalPowerState.On,
        "Off" => BareMetalPowerState.Off,
        "PoweringOn" or "PoweringOff" or "Paused" => BareMetalPowerState.Changing,
        _ => BareMetalPowerState.Unknown,
    };

    /// <summary>
    /// Which order switches the machine on, or off, out of the ones the controller takes. A
    /// controller that does not say which it takes is given the usual one.
    /// </summary>
    public static string? OrderFor(bool on, IReadOnlyList<string> taken)
    {
        string[] wanted = on ? ["On", "ForceOn"] : ["ForceOff", "GracefulShutdown"];

        if (taken.Count == 0)
        {
            return wanted[0];
        }

        return wanted.FirstOrDefault(taken.Contains);
    }

    /// <summary>A word a controller said about its machine, without control characters and cut to size, or nothing.</summary>
    public static string? Kept(string? word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return null;
        }

        string clean = new string([.. word.Trim().Where(c => !char.IsControl(c))]);

        return clean.Length == 0 ? null : clean.Length > 64 ? clean[..64] : clean;
    }

    /// <summary>The start of what a controller answered, safe to show.</summary>
    public static string WhatItSaid(string body)
    {
        string clean = new string([.. body.Where(c => !char.IsControl(c))]).Trim();

        return clean.Length == 0 ? "(nothing)" : clean.Length > 300 ? clean[..300] + "…" : clean;
    }

    /// <summary>
    /// Is the machine a controller describes the machine that announced itself? Both say a
    /// UUID. Some boards write the first three groups of it backwards in one of the two
    /// places, so that reading is taken for the same machine too.
    /// </summary>
    public static bool IsTheSameMachine(string? controllerSays, string? machineSays)
    {
        if (!Guid.TryParse(controllerSays, out Guid one) || !Guid.TryParse(machineSays, out Guid other) || one == Guid.Empty)
        {
            return false;
        }

        if (one == other)
        {
            return true;
        }

        // .NET keeps a Guid's first three groups the other way round from how they are
        // written, so "read as written" is exactly the backwards reading of the other.

        return new Guid(one.ToByteArray(bigEndian: true)) == other;
    }

    /// <summary>The fingerprint a controller's certificate is recognised by: the SHA-256 of the whole certificate, as small hex letters.</summary>
    public static string FingerprintOf(X509Certificate certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));
}

/// <summary>
/// The real way to a controller: HTTPS with the user name and password, to the address a
/// person gave and nowhere it points on to.
///
/// Controllers almost always show a certificate they made themselves, which no authority
/// vouches for. So the certificate is not checked against authorities at all. The first
/// time, whatever it shows is written down; afterwards only that certificate is spoken to.
/// </summary>
public static class RedfishHttp
{
    public static async Task<RedfishAnswer> SendAsync(RedfishRequest request, CancellationToken ct)
    {
        string? seen = null;

        using SocketsHttpHandler handler = new SocketsHttpHandler
        {
            // A controller that answers "go there instead" is not followed.
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = RedfishRules.Patience,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        return false;
                    }

                    seen = RedfishRules.FingerprintOf(certificate);

                    return request.To.PinnedFingerprint is null || seen == request.To.PinnedFingerprint;
                },
            },
        };

        using HttpClient client = new HttpClient(handler)
        {
            Timeout = RedfishRules.Patience,
            MaxResponseContentBufferSize = RedfishRules.LongestAnswer,
        };

        using HttpRequestMessage message = new HttpRequestMessage(request.Method, new Uri(new Uri(request.To.Endpoint), request.Path));
        message.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{request.To.User}:{request.To.Password}")));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (request.Body is not null)
        {
            message.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");
        }

        try
        {
            using HttpResponseMessage response = await client.SendAsync(message, ct);
            string body = await response.Content.ReadAsStringAsync(ct);

            return new RedfishAnswer((int)response.StatusCode, body, seen);
        }
        catch (HttpRequestException) when (seen is not null && request.To.PinnedFingerprint is not null && seen != request.To.PinnedFingerprint)
        {
            return new RedfishAnswer(0, "", seen,
                "What answers at the controller's address shows another certificate than the one it showed when it was added. Nothing was sent to it. If the controller's certificate was replaced, forget the controller here and add it again.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new RedfishAnswer(0, "", seen, $"The controller did not answer: {ex.GetBaseException().Message}");
        }
    }
}
