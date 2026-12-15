namespace EntKube.Web.Services.PublicApi;

/// <summary>
/// How much trust an AI agent needs before it may use an API operation. Written into every
/// operation of the OpenAPI document as <c>x-entkube-agent-tier</c>, which is the only thing
/// the MCP server reads to decide which tools to show.
/// </summary>
public enum AgentExposure
{
    /// <summary>Answers a question and changes nothing. Shown to every agent.</summary>
    Read,

    /// <summary>Changes something that can be changed back. Shown when the MCP server was
    /// started with <c>--allow-write</c>.</summary>
    Write,

    /// <summary>Loses data or changes what a customer is invoiced. Shown only with
    /// <c>--allow-destructive</c>, and each call must repeat its target.</summary>
    Destructive,

    /// <summary>Never a tool, whatever the flags. Must carry a reason.</summary>
    None,
}

/// <summary>An endpoint's declared exposure to agents, and why when that needs saying.</summary>
public sealed record AgentExposureMetadata(AgentExposure Exposure, string? Note);

public static class AgentExposureExtensions
{
    public const string TierExtension = "x-entkube-agent-tier";

    public const string NoteExtension = "x-entkube-agent-note";

    /// <summary>
    /// Declares a tier other than the one the endpoint's method implies. Most endpoints never
    /// call this: a GET is a read, a DELETE is destructive, and anything else is a write.
    /// </summary>
    public static TBuilder ForAgents<TBuilder>(this TBuilder builder, AgentExposure exposure, string note)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);

        return builder.WithMetadata(new AgentExposureMetadata(exposure, note));
    }

    /// <summary>Keeps an endpoint from every agent, with the reason, which the document carries.</summary>
    public static TBuilder NotForAgents<TBuilder>(this TBuilder builder, string reason)
        where TBuilder : IEndpointConventionBuilder =>
        builder.ForAgents(AgentExposure.None, reason);

    /// <summary>
    /// The tier an endpoint has when it declares none: what its HTTP method implies.
    ///
    /// <para>⚠️ Only a GET defaults to read, so the safe failure is the one a new endpoint gets:
    /// a POST nobody classified is shown as a write, never as a read a model is handed with no
    /// flag at all.</para>
    /// </summary>
    public static AgentExposure Default(string httpMethod) => httpMethod.ToUpperInvariant() switch
    {
        "GET" or "HEAD" => AgentExposure.Read,
        "DELETE" => AgentExposure.Destructive,
        _ => AgentExposure.Write,
    };

    /// <summary>The value written into the document.</summary>
    public static string Wire(this AgentExposure exposure) => exposure.ToString().ToLowerInvariant();
}
