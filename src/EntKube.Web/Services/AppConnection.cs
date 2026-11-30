namespace EntKube.Web.Services;

/// <summary>
/// What one service hands an app: the keys a binding's sync writes into the app's Kubernetes
/// Secret, read the way the sync reads them, for a customer to check in the portal.
///
/// <para>A key whose value is null is one the platform does not show — it does not exist yet, or it
/// is a shared password the portal does not spread — and <see cref="Notice"/> says which. It is
/// never shown as an empty string, which is a value an app could really have been handed.</para>
/// </summary>
/// <param name="SecretName">The Kubernetes Secret the keys are written into.</param>
/// <param name="Namespace">The namespace that Secret lives in: the deployment's.</param>
/// <param name="Keys">Each key the sync writes, with the value it writes.</param>
/// <param name="Notice">Why a value is missing, in words a customer can act on; null when none is.</param>
public sealed record AppConnection(
    string SecretName,
    string Namespace,
    IReadOnlyDictionary<string, string?> Keys,
    string? Notice = null)
{
    /// <summary>
    /// Whether a key's value is a credential, which the portal masks until asked: passwords,
    /// secret and access keys, and connection URLs, which carry the password inside them.
    /// </summary>
    public static bool IsSensitive(string key) =>
        key.Contains("PASSWORD", StringComparison.Ordinal)
        || key.Contains("SECRET", StringComparison.Ordinal)
        || key.Contains("ACCESS_KEY", StringComparison.Ordinal)
        || key.EndsWith("_URL", StringComparison.Ordinal);
}
