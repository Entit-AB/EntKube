using System.Text;

namespace EntKube.Web.Components.Pages.Shared;

/// <summary>
/// A Kubernetes Secret's YAML, as the resource tree and the Manifests tab show it to somebody who
/// may not see secret values: every value blanked, every key kept, so a person can see what the
/// Secret holds without seeing what it is.
/// </summary>
public static class SecretYaml
{
    // kubectl's client-side apply keeps the whole object it applied — the Secret's data included —
    // in this annotation, as JSON. EntKube applies manifests that way, so its Secrets carry it.
    private const string LastApplied = "kubectl.kubernetes.io/last-applied-configuration:";

    /// <summary>
    /// The Secret's YAML with the values of its data, binaryData and stringData blanked, and the
    /// copy of all of them that <c>kubectl apply</c> keeps in its last-applied annotation blanked
    /// too.
    /// </summary>
    public static string Redact(string yaml)
    {
        bool inDataSection = false;
        int? skippingDeeperThan = null;
        StringBuilder sb = new();

        foreach (string raw in yaml.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            string body = line.TrimStart();
            int indent = line.Length - body.Length;

            // Inside the last-applied annotation's value: a block scalar (or a quoted value that
            // wraps) goes on for as long as its lines are indented deeper than the key. All of it
            // is the Secret again, so none of it is shown.
            if (skippingDeeperThan is int keyIndent)
            {
                if (body.Length == 0 || indent > keyIndent)
                {
                    continue;
                }

                skippingDeeperThan = null;
            }

            if (body.StartsWith(LastApplied, StringComparison.Ordinal))
            {
                sb.Append(line[..indent]).Append(LastApplied).Append(" [REDACTED]").Append('\n');
                skippingDeeperThan = indent;
                continue;
            }

            string trimmed = line.TrimEnd();

            if (trimmed is "data:" or "binaryData:" or "stringData:")
            {
                inDataSection = true;
                sb.Append(line).Append('\n');
            }
            else if (inDataSection && line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                int colon = line.IndexOf(':');
                sb.Append(colon >= 0 ? line[..(colon + 1)] + " [REDACTED]" : line).Append('\n');
            }
            else
            {
                if (line.Length > 0 && line[0] != ' ' && line[0] != '\t')
                {
                    inDataSection = false;
                }

                sb.Append(line).Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// A manifest EntKube stores for a deployment, as the Manifests tab may show it: a Secret's
    /// values blanked for somebody who may not see secret values, anything else as stored.
    /// </summary>
    public static string ManifestAsShown(string kind, string yaml, bool maySeeSecretValues)
    {
        // Somebody who may see secret values sees the manifest exactly as it is stored, and so does
        // everybody for a manifest that is not a Secret.
        if (maySeeSecretValues || !IsSecretManifest(kind, yaml))
        {
            return yaml;
        }

        // Everybody else sees the Secret with its values blanked.
        return Redact(yaml);
    }

    /// <summary>
    /// Whether a stored manifest is a Kubernetes Secret. The kind recorded beside it is typed by
    /// whoever added it, while the YAML is what is applied to the cluster, so it is a Secret when
    /// either says so: the recorded kind, or a <c>kind: Secret</c> at the top level of the YAML.
    /// </summary>
    public static bool IsSecretManifest(string kind, string yaml)
    {
        if (string.Equals(kind.Trim(), "Secret", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Only a line that starts in the first column is the object's own kind; a "kind:" further
        // in belongs to something the object refers to.
        foreach (string raw in yaml.Split('\n'))
        {
            string line = raw.TrimEnd('\r', ' ', '\t');

            if (!line.StartsWith("kind:", StringComparison.Ordinal))
            {
                continue;
            }

            string declared = line["kind:".Length..].Trim().Trim('"', '\'');

            if (declared == "Secret")
            {
                return true;
            }
        }

        return false;
    }
}
