using EntKube.Web.Services;

namespace EntKube.Web.Components.Pages.Tenants;

/// <summary>
/// A component's config form keeps some of its fields in the vault instead of the Helm values
/// (<see cref="ComponentFormField.StoreAsSecret"/>). When the form is opened by someone who may
/// change the component but may not see secrets, those fields are never loaded from the vault —
/// and a field that was not loaded must never be written back, or saving the form would replace
/// the stored secret with whatever the field happened to hold (the catalog's default, typically).
///
/// <para>These three small decisions are the whole rule, kept apart from the cluster page so they
/// can be tested on their own.</para>
/// </summary>
public static class SecretFormFields
{
    /// <summary>
    /// Which of the form's vault-backed fields this person's form does not hold. Someone who may
    /// see secrets has them loaded (or deliberately left blank, as with passwords), so nothing is
    /// held back from them; for anyone else, every vault-backed field is.
    /// </summary>
    public static IReadOnlySet<string> NotLoaded(IEnumerable<ComponentFormField> fields, bool maySeeSecrets)
    {
        if (maySeeSecrets)
        {
            return new HashSet<string>();
        }

        return fields.Where(f => f.StoreAsSecret).Select(f => f.Key).ToHashSet();
    }

    /// <summary>
    /// Whether saving the form writes this vault-backed field. An empty field means "leave the
    /// stored value alone", and a field the form never loaded is not this person's to write at all,
    /// whatever it holds.
    /// </summary>
    public static bool ShouldWrite(string key, string? value, IReadOnlySet<string> notLoaded) =>
        !notLoaded.Contains(key) && !string.IsNullOrEmpty(value);

    /// <summary>
    /// The form's values without the fields it never loaded — what the per-component save steps
    /// (Keycloak, Harbor, OpenLDAP, mail…) are handed, so they see no opinion at all about a secret
    /// the person was not shown, rather than a blank or a default they might act on.
    /// </summary>
    public static Dictionary<string, string> Savable(IReadOnlyDictionary<string, string> values, IReadOnlySet<string> notLoaded) =>
        values.Where(v => !notLoaded.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value);
}
