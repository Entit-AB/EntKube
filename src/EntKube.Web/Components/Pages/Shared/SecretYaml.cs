using System.Text;
using System.Text.RegularExpressions;
using EntKube.Web.Data;
using EntKube.Web.Services;

namespace EntKube.Web.Components.Pages.Shared;

/// <summary>
/// A Kubernetes Secret's YAML, as the resource tree and the Manifests tab show it to somebody who
/// may not see secret values: every value blanked, every key kept, so a person can see what the
/// Secret holds without seeing what it is.
/// </summary>
public static partial class SecretYaml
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
        int? dataKeyIndent = null;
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

            // Inside the data: every value is blanked and only the keys are kept.
            if (inDataSection)
            {
                // A blank line does not end the data, and neither does a comment in the first
                // column — in YAML the indented values after it still belong to the data. A
                // comment there may well name a value, so it is left out.
                if (body.Length == 0)
                {
                    sb.Append(line).Append('\n');
                    continue;
                }

                if (body.StartsWith('#'))
                {
                    continue;
                }

                if (indent > 0)
                {
                    // The first key sets how far in the keys are. A line further in than that is
                    // the rest of the value above it — a key or certificate pasted as a block —
                    // and is left out whole.
                    dataKeyIndent ??= indent;

                    if (indent > dataKeyIndent)
                    {
                        continue;
                    }

                    int colon = line.IndexOf(':');
                    sb.Append(colon >= 0 ? line[..(colon + 1)] + " [REDACTED]" : line[..indent] + "[REDACTED]").Append('\n');
                    continue;
                }

                // A key in the first column is the next part of the object: the data has ended.
                inDataSection = false;
            }

            // A data key in the first column, with nothing after it but perhaps a comment, starts
            // the data. It is shown without the comment, which may name a value.
            string header = WithoutComment(line).TrimEnd();

            if (header is "data:" or "binaryData:" or "stringData:")
            {
                inDataSection = true;
                dataKeyIndent = null;
                sb.Append(header).Append('\n');
                continue;
            }

            sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }

    // A YAML comment starts at a # at the beginning of the line or after a space.
    private static string WithoutComment(string line)
    {
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '#' && (i == 0 || line[i - 1] is ' ' or '\t'))
            {
                return line[..i];
            }
        }

        return line;
    }

    /// <summary>
    /// What is shown in place of a Secret manifest whose values cannot be blanked one by one, to
    /// somebody who may not see them: that it is there, and what would show it.
    /// </summary>
    public static string HiddenSecretManifest =>
        $"# A Secret manifest: its values are hidden. Seeing them needs {PermissionCatalog.Describe(TenantFeature.Secrets).Label}: View.\n";

    /// <summary>
    /// A manifest EntKube stores for a deployment, as the Manifests tab may show it: a Secret's
    /// values blanked for somebody who may not see secret values — or, when the Secret is written
    /// in a shape the blanking cannot read, not shown at all — and anything else as stored.
    /// </summary>
    public static string ManifestAsShown(string kind, string yaml, bool maySeeSecretValues)
    {
        // Somebody who may see secret values sees the manifest exactly as it is stored, and so does
        // everybody for a manifest that is not a Secret.
        if (maySeeSecretValues || !IsSecretManifest(kind, yaml))
        {
            return yaml;
        }

        // A Secret written as JSON (or as one flow mapping in braces) has no lines of values to
        // blank one by one, so none of it is shown.
        string start = yaml.TrimStart();

        if (start.StartsWith('{') || start.StartsWith('['))
        {
            return HiddenSecretManifest;
        }

        // Everybody else sees the Secret with its values blanked — but the blanking knows one
        // shape: a data key in the first column with its values on the lines below. A person
        // pastes whatever they were given, so the blanked copy is checked before it is shown: if
        // a data key is still there in any other shape — its values written on the same line,
        // its name in quotes, or indented under something else — its values may still be in it,
        // and the manifest is not shown at all. When in doubt, hide.
        string redacted = Redact(yaml);

        if (StillHoldsValues(redacted))
        {
            return HiddenSecretManifest;
        }

        return redacted;
    }

    private static bool StillHoldsValues(string redacted)
    {
        foreach (string raw in redacted.Split('\n'))
        {
            string line = raw.TrimEnd('\r');

            if (DataKey().IsMatch(line) && !BlankedDataKey().IsMatch(line))
            {
                return true;
            }
        }

        return false;
    }

    // A data, stringData or binaryData key anywhere on a line, quoted or not, in YAML or JSON —
    // and in JSON escaped inside a quoted string, as a last-applied annotation under a quoted key
    // holds it (,\"data\":), where a backslash comes before each quote.
    [GeneratedRegex(@"(?:^|[\s{,\-])\\?[""']?(?:data|stringData|binaryData)\\?[""']?[ \t]*:")]
    private static partial Regex DataKey();

    // The one shape the blanking reads: the key in the first column, nothing after it but a comment.
    [GeneratedRegex(@"^(?:data|stringData|binaryData):[ \t]*(?:#.*)?$")]
    private static partial Regex BlankedDataKey();

    // "kind: Secret" anywhere — indented under a List's items, or as JSON — but not SecretStore.
    [GeneratedRegex(@"(?:^|[\s{,\-])[""']?kind[""']?[ \t]*:[ \t]*[""']?Secret[""']?(?![\w-])", RegexOptions.Multiline)]
    private static partial Regex SecretKind();

    /// <summary>
    /// Whether a stored manifest is a Kubernetes Secret, or holds one. The kind recorded beside it
    /// is typed by whoever added it, while the YAML is what is applied to the cluster, so it is a
    /// Secret when either says so: the recorded kind, or a <c>kind: Secret</c> anywhere in the
    /// YAML — at the top, in a List's items, or written as JSON. A <c>kind: Secret</c> that is not
    /// the object's own makes it count as one too: better a manifest hidden that need not be than
    /// a Secret shown.
    /// </summary>
    public static bool IsSecretManifest(string kind, string yaml)
    {
        if (string.Equals(kind.Trim(), "Secret", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return SecretKind().IsMatch(yaml);
    }
}
