using System.Text.RegularExpressions;

namespace EntKube.Web.Services;

/// <summary>
/// What a Postgres database or role may be called, before EntKube writes the name into SQL.
///
/// <para>EntKube creates, drops, re-passwords and re-owns databases by sending SQL that runs as
/// the server's superuser, with the database's name and its owner role written into it between
/// double quotes — <c>CREATE DATABASE "orders" OWNER "orders_owner"</c>. A name is text a person
/// typed. One with a double quote in it closes the identifier early, and whatever follows runs as
/// the superuser; one with a single quote does the same inside the string literals some of that
/// SQL uses. So a name is checked here before it is written anywhere.</para>
///
/// <para>There are two questions, because there are two kinds of name:</para>
/// <list type="bullet">
/// <item>A database EntKube is about to <b>create</b> gets a name every later step can use.</item>
/// <item>A name already <b>stored</b> — imported from a server that had it, or left by an earlier
/// version — is only ever asked whether it can stay inside its quotes. Refusing it for being
/// unusual would lock a real, working database out of its own rotation and delete.</item>
/// </list>
/// </summary>
public static partial class PostgresNames
{
    /// <summary>
    /// Postgres cuts identifiers at 63 bytes. A new database's owner role is
    /// <c>{name}_owner</c>, six more, so the database name itself has 57.
    /// </summary>
    public const int MaxNewDatabaseNameLength = 57;

    /// <summary>The longest identifier Postgres keeps whole.</summary>
    public const int MaxIdentifierLength = 63;

    /// <summary>
    /// Why <paramref name="name"/> cannot be a new database's name, or null when it can.
    ///
    /// <para>The name has to work in three places. In Postgres, as the database. In Postgres again,
    /// inside the owner role <c>{name}_owner</c>. And in Kubernetes, inside the Secret that delivers
    /// the credentials, <c>{cluster}-{name}-credentials</c> — which allows only lower-case letters,
    /// digits and hyphens, beginning and ending with a letter or digit. Postgres would accept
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
            return $"'{name}' is too long for a database name: at most {MaxNewDatabaseNameLength} characters, "
                + "so its owner role still fits Postgres's limit.";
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
    /// Why <paramref name="name"/> cannot be put into SQL, or null when it can.
    ///
    /// <para>The question is only whether the name can leave its quotes. A double quote ends a
    /// quoted identifier; a single quote ends a string literal; a backslash changes what the next
    /// character means in some of them; and a control character — a newline, a NUL — splits or
    /// cuts the statement on its way through <c>psql</c>. Anything else stays inside, so capitals,
    /// underscores and hyphens in an existing database are left alone.</para>
    /// </summary>
    public static string? WhyNotSafeInSql(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "The name is empty.";
        }

        if (name.Length > MaxIdentifierLength)
        {
            return $"'{name}' is longer than the {MaxIdentifierLength} characters Postgres keeps.";
        }

        if (name.Any(c => c is '"' or '\'' or '\\' || char.IsControl(c)))
        {
            return $"The name '{name}' contains a quote, a backslash or a control character, so EntKube "
                + "will not write it into SQL. Rename it on the server first.";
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
    /// Refuses, with the reason, unless every one of <paramref name="names"/> can be put into SQL.
    /// Called before the first statement that carries them.
    /// </summary>
    public static void RequireSafeInSql(params string?[] names)
    {
        foreach (string? name in names)
        {
            if (WhyNotSafeInSql(name) is { } why)
            {
                throw new InvalidOperationException(why);
            }
        }
    }

    [GeneratedRegex("^[a-z]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex NewDatabaseName();
}
