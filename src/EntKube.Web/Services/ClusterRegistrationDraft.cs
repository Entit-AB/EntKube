namespace EntKube.Web.Services;

/// <summary>
/// The form someone fills in to register a cluster that already runs. They hand over a
/// kubeconfig and pick one of its contexts; everything the context can answer — the cluster's
/// name, its API server, the context to connect with and the day the credential expires — is
/// filled in from that choice, so they only have to say which environment it belongs to.
/// </summary>
public class ClusterRegistrationDraft
{
    // What we last filled in ourselves. A field that still holds it was not touched by the
    // person, so it is ours to replace when they pick another context.
    private string suggestedName = "";
    private DateTime? suggestedExpiry;

    /// <summary>The name the cluster will go by in EntKube. Suggested from the context, free to change.</summary>
    public string Name { get; set; } = "";

    /// <summary>The day the kubeconfig stops working, when known. Suggested from the client certificate.</summary>
    public DateTime? KubeconfigExpiresAt { get; set; }

    /// <summary>The kubeconfig and the context picked from it, or null while nothing is picked.</summary>
    public KubeconfigSelection? Chosen { get; private set; }

    /// <summary>The API server of the chosen context. It always belongs to the context, never typed.</summary>
    public string ApiServerUrl => Chosen?.ServerUrl ?? "";

    /// <summary>The name of the chosen context, which is what EntKube will connect with.</summary>
    public string ContextName => Chosen?.ContextName ?? "";

    /// <summary>Whether there is enough here to register: a chosen context and a name.</summary>
    public bool IsComplete => Chosen is not null && Name.Trim().Length > 0;

    /// <summary>
    /// The person picked a context (or cleared the kubeconfig, which arrives as null).
    /// We fill in what the context knows, taking care not to overwrite anything they typed.
    /// </summary>
    public void Choose(KubeconfigSelection? selection)
    {
        // The name follows the context only while it is still the one we suggested (or empty).
        // Once the person has typed their own, it stays whatever they pick next.

        string nameFromContext = selection?.ContextName ?? "";

        if (string.IsNullOrWhiteSpace(Name) || Name == suggestedName)
        {
            Name = nameFromContext;
        }

        suggestedName = nameFromContext;

        // The expiry works the same way. The form asks for a day, so the certificate's exact
        // moment is rounded down to its date — which warns a little early, never late.

        DateTime? expiryFromContext = selection?.CredentialExpiresAt?.Date;

        if (KubeconfigExpiresAt is null || KubeconfigExpiresAt == suggestedExpiry)
        {
            KubeconfigExpiresAt = expiryFromContext;
        }

        suggestedExpiry = expiryFromContext;

        // The API server and context name are read straight from the choice itself.

        Chosen = selection;
    }
}
