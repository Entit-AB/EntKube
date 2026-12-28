using System.Text.Json;

namespace EntKube.Web.Modules.Api;

/// <summary>
/// Keeps a notification channel's configuration out of what the API answers about it. The
/// configuration is the channel's secret: a Slack or Teams address carries its token in the path,
/// and a webhook has a bearer token and a signing secret. The incident routes answer a delivery's
/// error and the channel routes a test's problem; both go through here first.
/// </summary>
public static class ChannelSecrets
{
    /// <summary>Shorter values in a channel's configuration ("true", "Slack") are not secrets, and replacing them would garble an error.</summary>
    private const int MinimumSecretLength = 6;

    /// <summary>A word of a value, or a part of an address's path, shorter than this is not taken for a token.</summary>
    private const int MinimumPartLength = 8;

    private const string Redacted = "[redacted]";

    /// <summary>
    /// The text with every string from the channel's configuration that could be a secret taken
    /// out. An HTTP failure can repeat the address it was sent to, and a receiver's refusal can
    /// echo a header back, so an error about a channel is passed through here before it is answered.
    /// </summary>
    public static string? TakenOut(string? error, string configurationJson)
    {
        if (string.IsNullOrEmpty(error))
        {
            return error;
        }

        // Longest first, so a whole URL goes before the token inside it and leaves no tail behind.
        foreach (string secret in SecretsIn(configurationJson).Distinct().OrderByDescending(s => s.Length))
        {
            error = error.Replace(secret, Redacted, StringComparison.Ordinal);
        }

        return error;
    }

    /// <summary>
    /// Every string in a channel's configuration that could be a secret: each value whole, each
    /// word of it (a header's "Bearer x" carries its token as the second), and for an address its
    /// path and each part of the path, where webhook services put their tokens.
    /// </summary>
    private static IEnumerable<string> SecretsIn(string configurationJson)
    {
        List<string> values = [];

        try
        {
            using JsonDocument document = JsonDocument.Parse(configurationJson);
            CollectStrings(document.RootElement, values);
        }
        catch (JsonException)
        {
            // A configuration that is not JSON is taken out whole.
            values.Add(configurationJson);
        }

        foreach (string value in values)
        {
            yield return value;

            // A word or a part of a path short enough to be ordinary ("Bearer", "hooks") is left be.
            foreach (string word in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.Length >= MinimumPartLength)
                {
                    yield return word;
                }
            }

            if (Uri.TryCreate(value, UriKind.Absolute, out Uri? address) && address.PathAndQuery.Length > 1)
            {
                yield return address.PathAndQuery;

                foreach (string part in address.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.Length >= MinimumPartLength)
                    {
                        yield return part;
                    }
                }
            }
        }
    }

    private static void CollectStrings(JsonElement element, List<string> values)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            string? value = element.GetString();

            if (value is { Length: >= MinimumSecretLength })
            {
                values.Add(value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                CollectStrings(property.Value, values);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                CollectStrings(item, values);
            }
        }
    }
}
