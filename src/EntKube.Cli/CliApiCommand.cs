using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using EntKube.ApiClient;
namespace EntKube.Cli;

/// <summary>
/// <c>entkube api</c>: any operation of the public API, by its own name, with its own parameters
/// as options — read out of the API's OpenAPI document rather than written as a command.
///
/// <code>
/// entkube api list
/// entkube api ListClusterComponents --cluster-id 3f2…
/// entkube api SetCostRate --cluster-id 3f2… --body @rates.json --confirm 3f2…
/// entkube api GetCostHistory --help
/// </code>
///
/// <para>The hand-written commands stay, because they print tables an operator reads at a glance.
/// This one exists so that a new endpoint is reachable from the CLI the moment it is in the
/// document, without anyone writing a command for it.</para>
/// </summary>
public static partial class CliApiCommand
{
    private const int ExitOk = 0;
    private const int ExitUsage = 2;

    /// <summary>
    /// The operations this command reaches: everything under <c>/api/v1</c>. SCIM is left out —
    /// it is a directory connector's surface with a scope of its own, and an operator CLI is not
    /// that connector.
    /// </summary>
    public static IReadOnlyList<ApiOperation> Operations(JsonObject document) =>
        [.. ApiOperationCatalog.FromDocument(document)
            .Where(o => o.PathTemplate.StartsWith("/api/v1/", StringComparison.Ordinal))];

    /// <summary>
    /// Runs <c>entkube api …</c>. <paramref name="args"/> is everything after the word <c>api</c>:
    /// the operation's name, then its options.
    /// </summary>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args, IReadOnlyList<ApiOperation> operations, EntKubeApiClient api,
        TextWriter output, TextWriter error, CancellationToken ct)
    {
        // With no operation named, or asked for the list, show what there is.
        if (args.Count == 0 || args[0] is "list" or "--help" or "-h")
        {
            WriteList(operations, output);
            return ExitOk;
        }

        ApiOperation? operation = Find(operations, args[0]);

        if (operation is null)
        {
            error.WriteLine($"entkube api: there is no operation called '{args[0]}'. "
                + "Run `entkube api list` to see them.");
            return ExitUsage;
        }

        CliArgs parsed = CliArgs.Parse(args.Skip(1));

        if (parsed.Flag("help"))
        {
            WriteHelp(operation, output);
            return ExitOk;
        }

        // ── Gather the arguments, checking each before anything is sent ──

        JsonObject callArgs = [];

        foreach (ApiOperationParameter parameter in operation.Parameters)
        {
            string? value = parsed.Optional(Option(parameter.Name)) ?? parsed.Optional(parameter.Name);

            if (value is not null)
            {
                callArgs[parameter.Name] = value;
            }
            else if (parameter.Required)
            {
                error.WriteLine($"entkube api {operation.OperationId}: --{Option(parameter.Name)} is required.");
                return ExitUsage;
            }
        }

        if (operation.BodySchema is not null && parsed.Optional("body") is string raw)
        {
            if (ReadBody(raw, out JsonNode? body, out string? problem))
            {
                callArgs[ApiOperation.BodyArgument] = body;
            }
            else
            {
                error.WriteLine($"entkube api {operation.OperationId}: --body {problem}");
                return ExitUsage;
            }
        }

        // ── What cannot be undone is named twice ──

        if (!operation.IsConfirmed(callArgs, parsed.Optional("confirm")))
        {
            string target = operation.ConfirmTarget is null
                ? operation.OperationId
                : EntKubeApiClient.OptionalString(callArgs, operation.ConfirmTarget)!;

            error.WriteLine($"entkube api {operation.OperationId}: this cannot be undone. "
                + $"Repeat its target to confirm: --confirm {target}");
            return ExitUsage;
        }

        // ── Send it, and show the answer the way every other command does ──

        ApiResult result;
        try
        {
            result = await operation.SendAsync(api, callArgs, ct);
        }
        catch (ArgumentException ex)
        {
            // The body is the only argument the checks above leave to the operation.
            error.WriteLine($"entkube api {operation.OperationId}: {ex.Message}");
            return ExitUsage;
        }

        CliCommand shape = new()
        {
            Path = ["api", operation.OperationId],
            Description = operation.Summary,
            BuildPath = _ => operation.PathTemplate,
        };

        return Program.Render(result, parsed, shape, output, error);
    }

    /// <summary>Finds an operation by its operationId in any case, or in kebab case.</summary>
    private static ApiOperation? Find(IReadOnlyList<ApiOperation> operations, string name)
    {
        string wanted = name.Replace("-", "", StringComparison.Ordinal);

        return operations.FirstOrDefault(o => string.Equals(o.OperationId, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary><c>clusterId</c> is given as <c>--cluster-id</c>; its own spelling works too.</summary>
    public static string Option(string parameterName) =>
        WordBoundary().Replace(parameterName, "-").ToLowerInvariant();

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex WordBoundary();

    /// <summary>Reads <c>--body</c>: JSON inline, or <c>@path</c> for a file holding it.</summary>
    private static bool ReadBody(string raw, out JsonNode? body, out string? problem)
    {
        body = null;
        problem = null;
        string text = raw;

        if (raw.StartsWith('@'))
        {
            string path = raw[1..];

            if (!File.Exists(path))
            {
                problem = $"names a file that does not exist: {path}";
                return false;
            }

            text = File.ReadAllText(path);
        }

        try
        {
            body = JsonNode.Parse(text);
            return true;
        }
        catch (JsonException ex)
        {
            problem = $"is not valid JSON: {ex.Message}";
            return false;
        }
    }

    private static string TierText(ApiOperation operation) =>
        operation.Tier?.ToString().ToLowerInvariant() ?? "-";

    private static void WriteList(IReadOnlyList<ApiOperation> operations, TextWriter output)
    {
        List<string[]> rows =
        [
            ["OPERATION", "ROUTE", "TIER", "SUMMARY"],
            .. operations
                .OrderBy(o => o.OperationId, StringComparer.Ordinal)
                .Select(o => new[] { o.OperationId, $"{o.Method} {o.PathTemplate}", TierText(o), o.Summary }),
        ];

        int[] widths = [.. Enumerable.Range(0, 3).Select(c => rows.Max(r => r[c].Length))];

        foreach (string[] row in rows)
        {
            output.WriteLine($"{row[0].PadRight(widths[0])}  {row[1].PadRight(widths[1])}  {row[2].PadRight(widths[2])}  {row[3]}");
        }

        output.WriteLine();
        output.WriteLine("Run `entkube api <OPERATION> --help` for what one takes.");
    }

    private static void WriteHelp(ApiOperation operation, TextWriter output)
    {
        output.WriteLine($"{operation.OperationId} — {operation.Method} {operation.PathTemplate} ({TierText(operation)})");
        output.WriteLine();

        foreach (string text in new[] { operation.Summary, operation.Description }.Where(t => t.Length > 0))
        {
            output.WriteLine(text);
            output.WriteLine();
        }

        output.WriteLine("Options:");

        foreach (ApiOperationParameter parameter in operation.Parameters)
        {
            string type = parameter.Schema["format"]?.GetValue<string>() ?? TypeOf(parameter.Schema);
            string note = parameter.Schema["description"]?.GetValue<string>() ?? "";
            output.WriteLine($"  --{Option(parameter.Name)} <{type}>{(parameter.Required ? "  (required)" : "")}  {note}".TrimEnd());
        }

        if (operation.BodySchema is not null)
        {
            string fields = operation.BodySchema["properties"] is JsonObject properties
                ? " with " + string.Join(", ", properties.Select(p => p.Key))
                : "";

            output.WriteLine($"  --body <json|@file>{(operation.BodyRequired ? "  (required)" : "")}  A JSON object{fields}");
        }

        if (operation.Tier == OperationTier.Destructive)
        {
            output.WriteLine($"  --confirm <value>  (required)  Repeat {(operation.ConfirmTarget is null ? operation.OperationId : "--" + Option(operation.ConfirmTarget))}: this cannot be undone");
        }

        output.WriteLine("  --json  Print the raw response");
    }

    /// <summary>A parameter's type as a word; OpenAPI 3.1 may give an array such as ["integer", "string"].</summary>
    private static string TypeOf(JsonObject schema) => schema["type"] switch
    {
        JsonValue value => value.GetValue<string>(),
        JsonArray types => types.Select(t => t?.GetValue<string>()).FirstOrDefault(t => t is not null and not "null") ?? "value",
        _ => "value",
    };
}
