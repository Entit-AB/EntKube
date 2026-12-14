using System.Security.Cryptography.X509Certificates;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace EntKube.Web.Services;

/// <summary>
/// Represents a single context parsed from a kubeconfig file.
/// A context ties together a cluster (server URL) and user (credentials).
/// When the user signs in with a client certificate embedded in the file, we also know the
/// moment that certificate stops working; for any other kind of credential it is left empty.
/// </summary>
public record KubeconfigContext(string Name, string ClusterServer, bool IsCurrent, DateTime? CredentialExpiresAt = null);

/// <summary>
/// The result of choosing a context in the kubeconfig picker: the raw kubeconfig YAML
/// plus the selected context name, its cluster server URL and, when the context's credential
/// is a client certificate, the moment that certificate expires.
/// </summary>
public record KubeconfigSelection(string Yaml, string ContextName, string ServerUrl, DateTime? CredentialExpiresAt = null);

/// <summary>
/// Parses kubeconfig YAML to extract available contexts and their associated
/// cluster server URLs. This lets users paste or upload a kubeconfig and pick
/// which context (cluster) to register.
/// </summary>
public static class KubeconfigParser
{
    /// <summary>
    /// Parses a kubeconfig YAML string and returns all valid contexts.
    /// Each context includes the resolved cluster server URL so the user
    /// can make an informed choice. Invalid or unresolvable contexts are skipped.
    /// </summary>
    public static List<KubeconfigContext> ParseContexts(string kubeconfigYaml)
    {
        if (string.IsNullOrWhiteSpace(kubeconfigYaml))
        {
            return [];
        }

        try
        {
            YamlStream yaml = new();
            using (StringReader reader = new(kubeconfigYaml))
            {
                yaml.Load(reader);
            }

            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            {
                return [];
            }

            // Build a lookup of cluster name → server URL from the "clusters" array.
            Dictionary<string, string> clusterServers = BuildClusterServerMap(root);

            if (clusterServers.Count == 0)
            {
                return [];
            }

            // Each user may sign in with a client certificate, and a certificate has an end date.
            // We note it per user so each context can say when its credential stops working.
            Dictionary<string, DateTime> credentialExpiries = BuildCredentialExpiryMap(root);

            // Determine which context is marked as current.
            string currentContext = GetScalarValue(root, "current-context") ?? "";

            // Walk the "contexts" array and resolve each one against the cluster map.
            YamlSequenceNode? contextsNode = GetSequenceNode(root, "contexts");

            if (contextsNode is null)
            {
                return [];
            }

            List<KubeconfigContext> results = [];

            foreach (YamlNode node in contextsNode)
            {
                if (node is not YamlMappingNode contextEntry)
                {
                    continue;
                }

                string? name = GetScalarValue(contextEntry, "name");

                if (name is null)
                {
                    continue;
                }

                // The "context" sub-object holds the cluster reference.
                YamlMappingNode? contextBody = GetMappingNode(contextEntry, "context");

                if (contextBody is null)
                {
                    continue;
                }

                string? clusterRef = GetScalarValue(contextBody, "cluster");

                if (clusterRef is null || !clusterServers.TryGetValue(clusterRef, out string? serverUrl))
                {
                    continue;
                }

                // The context also names the user it signs in as. If that user's certificate
                // told us when it ends, the context carries that date along.
                string? userRef = GetScalarValue(contextBody, "user");
                DateTime? credentialExpiresAt = null;

                if (userRef is not null && credentialExpiries.TryGetValue(userRef, out DateTime expiresAt))
                {
                    credentialExpiresAt = expiresAt;
                }

                bool isCurrent = string.Equals(name, currentContext, StringComparison.Ordinal);
                results.Add(new KubeconfigContext(name, serverUrl, isCurrent, credentialExpiresAt));
            }

            return results;
        }
        catch
        {
            // Any YAML parsing failure — return empty rather than crash.
            return [];
        }
    }

    /// <summary>
    /// Builds a dictionary mapping cluster name to its server URL
    /// from the "clusters" array in the kubeconfig root.
    /// </summary>
    private static Dictionary<string, string> BuildClusterServerMap(YamlMappingNode root)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal);

        YamlSequenceNode? clustersNode = GetSequenceNode(root, "clusters");

        if (clustersNode is null)
        {
            return map;
        }

        foreach (YamlNode node in clustersNode)
        {
            if (node is not YamlMappingNode clusterEntry)
            {
                continue;
            }

            string? name = GetScalarValue(clusterEntry, "name");
            YamlMappingNode? clusterBody = GetMappingNode(clusterEntry, "cluster");

            if (name is null || clusterBody is null)
            {
                continue;
            }

            string? server = GetScalarValue(clusterBody, "server");

            if (server is not null)
            {
                map[name] = server;
            }
        }

        return map;
    }

    /// <summary>
    /// Builds a dictionary mapping user name to the moment its embedded client certificate
    /// expires, from the "users" array in the kubeconfig root. Users that sign in some other
    /// way (a token, an exec plugin, a certificate kept in a separate file) are simply absent.
    /// </summary>
    private static Dictionary<string, DateTime> BuildCredentialExpiryMap(YamlMappingNode root)
    {
        Dictionary<string, DateTime> map = new(StringComparer.Ordinal);

        YamlSequenceNode? usersNode = GetSequenceNode(root, "users");

        if (usersNode is null)
        {
            return map;
        }

        foreach (YamlNode node in usersNode)
        {
            if (node is not YamlMappingNode userEntry)
            {
                continue;
            }

            string? name = GetScalarValue(userEntry, "name");
            YamlMappingNode? userBody = GetMappingNode(userEntry, "user");

            if (name is null || userBody is null)
            {
                continue;
            }

            DateTime? expiresAt = ReadCertificateExpiry(GetScalarValue(userBody, "client-certificate-data"));

            if (expiresAt is not null)
            {
                map[name] = expiresAt.Value;
            }
        }

        return map;
    }

    /// <summary>
    /// A kubeconfig embeds a client certificate as base64 of its PEM text. We open it only to
    /// read its end date. A certificate we cannot read costs us that date and nothing else.
    /// </summary>
    private static DateTime? ReadCertificateExpiry(string? certificateData)
    {
        if (string.IsNullOrWhiteSpace(certificateData))
        {
            return null;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(certificateData.Trim());
            string text = Encoding.ASCII.GetString(decoded);

            // Almost always PEM; a few tools embed the raw binary certificate instead.
            using X509Certificate2 certificate = text.Contains("-----BEGIN", StringComparison.Ordinal)
                ? X509Certificate2.CreateFromPem(text)
                : X509CertificateLoader.LoadCertificate(decoded);

            return certificate.NotAfter.ToUniversalTime();
        }
        catch
        {
            return null;
        }
    }

    // --- YAML navigation helpers ---

    private static string? GetScalarValue(YamlMappingNode mapping, string key)
    {
        YamlScalarNode keyNode = new(key);

        if (mapping.Children.TryGetValue(keyNode, out YamlNode? value) && value is YamlScalarNode scalar)
        {
            return scalar.Value;
        }

        return null;
    }

    private static YamlSequenceNode? GetSequenceNode(YamlMappingNode mapping, string key)
    {
        YamlScalarNode keyNode = new(key);

        if (mapping.Children.TryGetValue(keyNode, out YamlNode? value) && value is YamlSequenceNode seq)
        {
            return seq;
        }

        return null;
    }

    private static YamlMappingNode? GetMappingNode(YamlMappingNode mapping, string key)
    {
        YamlScalarNode keyNode = new(key);

        if (mapping.Children.TryGetValue(keyNode, out YamlNode? value) && value is YamlMappingNode map)
        {
            return map;
        }

        return null;
    }
}
