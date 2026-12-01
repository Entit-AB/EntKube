namespace EntKube.Web.Services;

/// <summary>
/// What unregistering an environment would do, worked out before anything is touched, so the
/// person sees it first: what refuses it, what goes with it, and which secrets it would take.
/// <see cref="TenantService.GetEnvironmentUnregisterPlanAsync"/> reads it for the dialog, and
/// <see cref="TenantService.UnregisterEnvironmentAsync"/> reads it again inside its transaction
/// and refuses when the two differ.
/// </summary>
/// <param name="Blockers">
/// Each thing that refuses the unregister, with what to do first. Any blocker means nothing is
/// deleted.
/// </param>
/// <param name="Settings">
/// This tenant's settings that only mean something inside the environment, one line per kind
/// ("Resource quotas: journal"). They go with it.
/// </param>
/// <param name="Credentials">
/// Secrets and credentials bound to the environment. They go only when the person explicitly asks,
/// because they may be the only copy of a password.
/// </param>
public sealed record EnvironmentUnregisterPlan(
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Settings,
    IReadOnlyList<EnvironmentCredential> Credentials)
{
    public static EnvironmentUnregisterPlan Empty { get; } = new([], [], []);

    /// <summary>
    /// Records of another tenant that name this environment. They go with it like ours, and are
    /// counted, never named: their names are not this tenant's to read.
    /// </summary>
    public int OtherTenantsRecords { get; init; }

    /// <summary>
    /// Whether this plan is the one the person was shown. Anything that goes with the environment
    /// must have been on the screen; a plan that takes nothing along needs no screen at all.
    /// </summary>
    public bool IsWhatWasShown(EnvironmentUnregisterPlan? shown)
    {
        if (shown is null)
        {
            return Settings.Count == 0 && Credentials.Count == 0 && OtherTenantsRecords == 0;
        }

        return Settings.SequenceEqual(shown.Settings)
            && Credentials.Select(c => c.Id).OrderBy(id => id).SequenceEqual(shown.Credentials.Select(c => c.Id).OrderBy(id => id))
            && OtherTenantsRecords == shown.OtherTenantsRecords;
    }
}

/// <summary>What kind of secret is bound to the environment.</summary>
public enum EnvironmentCredentialKind
{
    /// <summary>An app's secret in the vault, bound to this environment.</summary>
    VaultSecret,

    /// <summary>An app's container registry pull credential, bound to this environment.</summary>
    RegistryCredential,

    /// <summary>A customer's git credential for this environment, with its vaulted password or key.</summary>
    GitCredential,
}

/// <summary>
/// A secret bound to the environment, named the way the person knows it: its name, and the app or
/// customer it belongs to. Another tenant's is never listed; it is counted in
/// <see cref="EnvironmentUnregisterPlan.OtherTenantsRecords"/>.
/// </summary>
public sealed record EnvironmentCredential(Guid Id, EnvironmentCredentialKind Kind, string Name, string Owner);

public enum EnvironmentUnregisterOutcome
{
    Unregistered,

    /// <summary>No such environment in this tenant — another tenant's is answered the same way.</summary>
    NotFound,

    /// <summary>Something refuses it; the plan's blockers say what, and what to do first.</summary>
    Blocked,

    /// <summary>What it would take along is not what the person was shown. The fresh plan comes back.</summary>
    PlanChanged,

    /// <summary>Secrets are bound to it and the person did not ask for them to go.</summary>
    CredentialsNotConfirmed,

    /// <summary>The database refused, and everything was rolled back.</summary>
    Failed,
}

/// <summary>
/// The answer to an unregister: what happened, in words for the page, and the plan as it stood
/// when the answer was given.
/// </summary>
public sealed record EnvironmentUnregisterResult(EnvironmentUnregisterOutcome Outcome, string Message, EnvironmentUnregisterPlan Plan)
{
    public bool Succeeded => Outcome == EnvironmentUnregisterOutcome.Unregistered;

    public static EnvironmentUnregisterResult Unregistered(EnvironmentUnregisterPlan plan) =>
        new(EnvironmentUnregisterOutcome.Unregistered, "The environment was unregistered. Nothing on any cluster was touched.", plan);

    public static EnvironmentUnregisterResult NotFound() =>
        new(EnvironmentUnregisterOutcome.NotFound, "That environment does not exist in this tenant.", EnvironmentUnregisterPlan.Empty);

    public static EnvironmentUnregisterResult Blocked(EnvironmentUnregisterPlan plan) =>
        new(EnvironmentUnregisterOutcome.Blocked, string.Join(" ", plan.Blockers), plan);

    public static EnvironmentUnregisterResult PlanChanged(EnvironmentUnregisterPlan plan) =>
        new(EnvironmentUnregisterOutcome.PlanChanged,
            "What this environment holds has changed since the confirmation opened, so nothing was removed. Look it over again.",
            plan);

    public static EnvironmentUnregisterResult CredentialsNotConfirmed(EnvironmentUnregisterPlan plan) =>
        new(EnvironmentUnregisterOutcome.CredentialsNotConfirmed,
            $"{EnvironmentUnregisterWording.Secrets(plan.Credentials.Count)} bound to this environment. They are removed with it only when you ask for that.",
            plan);

    public static EnvironmentUnregisterResult Failed(EnvironmentUnregisterPlan plan, string reason) =>
        new(EnvironmentUnregisterOutcome.Failed, $"The environment could not be unregistered, and nothing was changed: {reason}", plan);

    /// <summary>
    /// The database said no. A concurrency conflict is timing, and the person is asked to try
    /// again; anything else is reported in the database's own words.
    /// </summary>
    public static EnvironmentUnregisterResult FromDatabaseRefusal(EnvironmentUnregisterPlan plan, Exception ex)
    {
        if (DatabaseRefusal.IsConcurrencyConflict(ex))
        {
            return new(EnvironmentUnregisterOutcome.Failed,
                "Somebody changed this environment's records while it was being unregistered, so nothing was changed. Please try again.",
                plan);
        }

        // EF wraps what the database said when the refusal came through SaveChanges.
        Exception said = ex.InnerException ?? ex;
        return Failed(plan, said.Message);
    }
}

/// <summary>The words the dialog and the service share, so a count reads the same in both.</summary>
public static class EnvironmentUnregisterWording
{
    public static string Secrets(int count) => count == 1 ? "1 secret is" : $"{count} secrets are";

    public static string RemoveSecretsButton(int count) =>
        count == 1 ? "Unregister and remove this secret" : $"Unregister and remove these {count} secrets";

    /// <summary>The audit trail's text column holds this many characters; Postgres and SQL Server refuse more.</summary>
    public const int AuditDetailsLength = 1000;

    /// <summary>
    /// Text cut to fit the audit trail's column, with an ellipsis where it was cut. An environment
    /// with many settings says less rather than failing its unregister for want of room.
    /// </summary>
    public static string FitAuditDetails(string text)
    {
        if (text.Length <= AuditDetailsLength)
        {
            return text;
        }

        // Room for the ellipsis. A character outside the basic plane (an emoji in a name) is two
        // UTF-16 units; cutting between them leaves half a character, which Postgres refuses to
        // store — so the cut steps back to keep the pair whole.
        int cut = AuditDetailsLength - 1;

        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "…");
    }
}

/// <summary>
/// Reading what a database meant when it refused.
/// </summary>
public static class DatabaseRefusal
{
    /// <summary>
    /// Whether a database error is a concurrency conflict — another transaction got there first —
    /// rather than a fault. Each provider says it its own way, so each is asked in its own words,
    /// anywhere in the chain of exceptions (EF wraps what the database said):
    /// <list type="bullet">
    /// <item>PostgreSQL reports a SQLSTATE: 40001 for a serialization failure, 40P01 for a deadlock.</item>
    /// <item>SQL Server — the default provider — reports no SQLSTATE but an error number: 1205 when
    /// its transaction was chosen as the deadlock victim, 3960 for a snapshot update conflict. Its
    /// exception is recognised by its type's name, so this needs no reference to its client library.</item>
    /// <item>SQLite reports BUSY (5) or LOCKED (6) when another connection holds the database.</item>
    /// </list>
    /// </summary>
    public static bool IsConcurrencyConflict(Exception ex)
    {
        for (Exception? said = ex; said is not null; said = said.InnerException)
        {
            if (said is System.Data.Common.DbException { SqlState: "40001" or "40P01" })
            {
                return true;
            }

            if (said is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 })
            {
                return true;
            }

            // SQL Server's exception, by name: its error number is a public property.
            if (said.GetType().Name == "SqlException"
                && said.GetType().GetProperty("Number")?.GetValue(said) is int number
                && number is 1205 or 3960)
            {
                return true;
            }
        }

        return false;
    }
}
