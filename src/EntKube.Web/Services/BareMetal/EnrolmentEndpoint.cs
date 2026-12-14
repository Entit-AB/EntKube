using System.Net;
using EntKube.Web.Services.PublicApi;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// The address a Talos machine asks for its configuration when it starts from an image that
/// carries a cluster's enrolment key.
///
/// Outside the signed-in application on purpose: the one who asks is a machine with a key in
/// its address, not a person. The key is the only thing that is checked here, and what the
/// machine gets for it is decided by <see cref="TalosEnrolment"/>: nothing, until a person
/// has accepted that machine.
/// </summary>
public static class EnrolmentEndpoint
{
    public const string Path = "/enrol/{key}";

    /// <summary>
    /// Map the address. Its status code is the whole answer for a machine, so it is not
    /// replaced by the "page not found" page, and it is not part of the described API.
    /// </summary>
    public static void MapEnrolmentEndpoint(this IEndpointRouteBuilder app) =>
        app.MapGet(Path, AnswerAsync)
            .AllowAnonymous()
            .ExcludeFromDescription()
            .WithMetadata(ApiStatusIsFinal.Instance);

    /// <summary>
    /// One question from one machine. Talos understands three answers, and they were tried on
    /// a machine before this was written: with "not found" it asks again after a pause that
    /// doubles each time, up to many minutes; with "no content" it asks again about once a
    /// minute; and a configuration it installs.
    /// </summary>
    public static async Task<IResult> AnswerAsync(
        string key, string? uuid, string? serial, string? mac, HttpContext http, TalosEnrolment enrolment)
    {
        // The address the question came from is the address EntKube will later reach the
        // machine on. Without one there is nothing to write down.

        IPAddress? from = http.Connection.RemoteIpAddress;

        if (from is null)
        {
            return Results.NotFound();
        }

        string fromAddress = (from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from).ToString();

        EnrolmentAnswer answer = await enrolment.AnswerAsync(
            key, new MachineAnnouncement(uuid, serial, mac), fromAddress, DateTime.UtcNow, http.RequestAborted);

        // The configuration holds the cluster's keys: nobody between EntKube and the machine
        // should keep a copy of it.

        if (answer.Kind == EnrolmentAnswerKind.Configuration)
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Text(answer.Configuration, "application/yaml");
        }

        return answer.Kind == EnrolmentAnswerKind.Wait ? Results.NoContent() : Results.NotFound();
    }
}
