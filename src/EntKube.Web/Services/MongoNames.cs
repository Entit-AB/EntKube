using System.Text.RegularExpressions;

namespace EntKube.Web.Services;

/// <summary>
/// What a MongoDB database or its owner may be called, before EntKube writes the name into a script.
///
/// <para>EntKube creates, drops and re-passwords a database's owner by sending mongosh a script
/// that runs as the cluster's admin, with the database's name and its owner written into it between
/// quotes — <c>createUser({ user: "orders_owner", roles: [{ role: "readWrite", db: "orders" }] })</c>.
/// A database migration writes the names between single quotes in a shell command, in a Job that
/// holds both clusters' admin passwords. A name is text a person typed. One with a quote in it
/// closes the string early, and whatever follows runs as the admin. So a name is checked here
/// before it is written anywhere.</para>
///
/// <para>There are two questions, because there are two kinds of name, as for Postgres
/// (<see cref="PostgresNames"/>):</para>
/// <list type="bullet">
/// <item>A database EntKube is about to <b>create</b> gets a name every later step can use.</item>
/// <item>A name already <b>stored</b> — registered from an external cluster, discovered on one, or
/// left by an earlier version — and a name a migration writes into, are only asked whether they can
/// stay inside their quotes. Refusing a stored name for being unusual would lock a real, working
/// database out of its own rotation and delete.</item>
/// </list>
/// </summary>
public static partial class MongoNames
{
    /// <summary>
    /// The longest name a new database may have: what EntKube stores for one, and within MongoDB's
    /// own limit of fewer than 64 characters.
    /// </summary>
    public const int MaxNewDatabaseNameLength = 63;

    /// <summary>
    /// Why <paramref name="name"/> cannot be a new database's name, or null when it can.
    ///
    /// <para>The name has to work in three places. In MongoDB, as the database. In MongoDB again,
    /// inside the owner <c>{name}_owner</c>. And in Kubernetes, inside the Secret that delivers the
    /// credentials, <c>{cluster}-{name}-credentials</c> — which allows only lower-case letters,
    /// digits and hyphens, beginning and ending with a letter or digit. MongoDB would accept
    /// <c>my_db</c> or <c>Orders</c>; Kubernetes would then refuse the Secret, and the database
    /// would exist with credentials nobody could be given. So the rule is Kubernetes', starting
    /// with a letter so the name also reads as an ordinary identifier.</para>
    /// </summary>
    public static string? WhyNotANewDatabaseName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "A database needs a name.";
        }

        if (name.Length > MaxNewDatabaseNameLength)
        {
            return $"'{name}' is too long for a database name: at most {MaxNewDatabaseNameLength} characters.";
        }

        if (!NewDatabaseName().IsMatch(name))
        {
            return $"'{name}' cannot be a database name: use lower-case letters, digits and '-', "
                + "starting with a letter and ending with a letter or digit, so its credentials can be "
                + "delivered as a Kubernetes Secret.";
        }

        return null;
    }

    /// <summary>
    /// Why <paramref name="name"/> cannot be put into a script, or null when it can.
    ///
    /// <para>The question is only whether the name can leave its quotes. A double or single quote
    /// ends a string in JavaScript, and a single quote ends one in the shell; a backslash changes
    /// what the next character means in JavaScript and in the YAML a Job is written in; and a
    /// control character — a newline, a NUL — ends a JavaScript string or cuts the command. Anything
    /// else stays inside, so capitals, underscores and hyphens in an existing database are left
    /// alone, and so is an owner of any length.</para>
    /// </summary>
    public static string? WhyNotSafeInScript(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "The name is empty.";
        }

        if (name.Any(c => c is '"' or '\'' or '\\' || char.IsControl(c)))
        {
            return $"The name '{name}' contains a quote, a backslash or a control character, so EntKube "
                + "will not write it into a script. Rename it on the server first.";
        }

        return null;
    }

    /// <summary>
    /// Refuses, with the reason, unless <paramref name="name"/> can be a new database's name. Called
    /// before anything is stored or sent.
    /// </summary>
    public static void RequireNewDatabaseName(string? name)
    {
        if (WhyNotANewDatabaseName(name) is { } why)
        {
            throw new InvalidOperationException(why);
        }
    }

    /// <summary>
    /// Refuses, with the reason, unless every one of <paramref name="names"/> can be put into a
    /// script. Called before the first script that carries them.
    /// </summary>
    public static void RequireSafeInScript(params string?[] names)
    {
        foreach (string? name in names)
        {
            if (WhyNotSafeInScript(name) is { } why)
            {
                throw new InvalidOperationException(why);
            }
        }
    }

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex NewDatabaseName();
}
