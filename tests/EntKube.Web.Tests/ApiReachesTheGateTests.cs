using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using EntKube.Contracts.Support;
using EntKube.Contracts.Telemetry;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.PublicApi;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// An API request that changes something reaches the change gate already declared, whichever
/// route it came in on; a request that only reads never does.
///
/// <para><b>Why this is tested over HTTP, with a stand-in.</b> The gate sits inside the real
/// cluster client, and no test host has a cluster: the API's own tests either have no kubeconfig,
/// so the real service stops before the gate, or mock the client away. So nothing in the suite
/// ever asked the gate a question from inside an API request. A route that forgot to declare
/// itself would have every one of its writes refused in production, with every test green. Here
/// the on-call operations are swapped for a stand-in that asks the gate exactly what a real
/// cluster write would ask it, from inside the request, and writes down the answer.</para>
///
/// <para><b>Why the on-call routes.</b> None of them declares anything for itself, and none of
/// them reaches a cluster today. So they stand for the route somebody adds tomorrow and does not
/// think of the gate for: what these get, every route gets.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public sealed class ApiReachesTheGateTests : IDisposable
{
    private readonly GeneratedOpenApiDocumentFixture fixture;
    private readonly ConcurrentQueue<string> answers = new();
    private readonly WebApplicationFactory<Program> host;
    private readonly HttpClient client;

    public ApiReachesTheGateTests(GeneratedOpenApiDocumentFixture fixture)
    {
        this.fixture = fixture;

        // The stand-in is built per request, from the request's own services, so the gate it asks
        // is the one that request's routes and filters see.
        host = fixture.WithServices(services =>
        {
            services.RemoveAll<IOnCallOperations>();
            services.AddScoped<IOnCallOperations>(sp =>
                new GateProbe(sp.GetRequiredService<IClusterChangeGate>(), answers));
        });

        client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public void Dispose()
    {
        client.Dispose();
        host.Dispose();
    }

    [Theory]
    [InlineData("DELETE", "/api/v1/on-call/shifts/{id}", ApiScopes.IncidentsManage, null)]
    [InlineData("PUT", "/api/v1/on-call/shifts/{id}/handover", ApiScopes.IncidentsWrite, "{\"notes\":\"db failover at 02:10\"}")]
    [InlineData("POST", "/api/v1/on-call/schedules", ApiScopes.IncidentsManage, "{\"name\":\"probe\"}")]
    public async Task A_write_reaches_the_gate_declared_for_its_token(string method, string path, string scope, string? body)
    {
        // An agent changes the rota. On the way, the work asks the gate whether it may change a
        // cluster, the way a real apply would.
        HttpStatusCode status = await SendAsync(method, path, scope, body);

        // The request went through, and the gate let the change through as unattended work: the
        // token is who answers for it, and nobody was asked.
        status.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent],
            "the stand-in answers Done whatever the gate said");
        answers.Should().Equal(["applied"],
            "an API write has no operator to ask, so it must arrive at the gate declared; undeclared "
            + "it is refused, and every write that route makes would fail in production");
    }

    [Fact]
    public async Task A_read_reaches_the_gate_undeclared()
    {
        // An agent asks who is on call. Nothing about a read should change a cluster, so if the
        // work ever tried, the gate must turn it away rather than record it as the token's doing.
        HttpStatusCode status = await SendAsync("GET", "/api/v1/on-call/now", ApiScopes.IncidentsRead, null);

        status.Should().Be(HttpStatusCode.OK);
        answers.Should().Equal(["refused"],
            "a token with a read scope must not be able to change a cluster through a read that "
            + "happens to reach one");
    }

    private async Task<HttpStatusCode> SendAsync(string method, string path, string scope, string? body)
    {
        using HttpRequestMessage request = new(new HttpMethod(method), path.Replace("{id}", Guid.NewGuid().ToString()));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.TokenPerScope[scope]);

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>
    /// On-call operations that do nothing but ask the gate, once per call, whether a cluster may
    /// be changed, and note what it said.
    /// </summary>
    private sealed class GateProbe(IClusterChangeGate gate, ConcurrentQueue<string> answers) : IOnCallOperations
    {
        private static readonly OnCallScheduleView Schedule =
            new(Guid.NewGuid(), "probe", null, true, DateTime.UtcNow, []);

        private static readonly OnCallShiftView Shift =
            new(Guid.NewGuid(), Guid.NewGuid(), "probe", null, null, null, "Employee", null,
                DateTime.UtcNow, DateTime.UtcNow.AddHours(1), null, null);

        private async Task AskAsync(CancellationToken ct)
        {
            // What a real write hands the gate just before it touches the cluster.
            PlannedClusterChange change = new()
            {
                Verb = ChangeVerb.Apply,
                Kubeconfig = "probe",
                ClusterLabel = "probe-cluster",
                Summary = "Apply probe",
            };

            try
            {
                await gate.AcknowledgeAsync(change, ct);
                answers.Enqueue("applied");
            }
            catch (InvalidOperationException)
            {
                answers.Enqueue("refused");
            }
        }

        public async Task<IReadOnlyList<OnCallScheduleView>> ListAsync(Guid tenantId, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return [Schedule];
        }

        public async Task<OnCallScheduleView?> GetAsync(Guid tenantId, Guid scheduleId, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return Schedule;
        }

        public async Task<IReadOnlyList<OnCallShiftView>> NowAsync(Guid tenantId, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return [Shift];
        }

        public async Task<IncidentChange<OnCallScheduleView>> CreateScheduleAsync(
            Guid tenantId, NewOnCallSchedule schedule, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return new(IncidentOutcome.Done, null, Schedule);
        }

        public async Task<IncidentChange<OnCallScheduleView>> UpdateScheduleAsync(
            Guid tenantId, Guid scheduleId, OnCallScheduleChange change, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return new(IncidentOutcome.Done, null, Schedule);
        }

        public async Task<IncidentChange> DeleteScheduleAsync(Guid tenantId, Guid scheduleId, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return IncidentChange.Done;
        }

        public async Task<IncidentChange<OnCallShiftView>> AddShiftAsync(
            Guid tenantId, Guid scheduleId, NewOnCallShift shift, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return new(IncidentOutcome.Done, null, Shift);
        }

        public async Task<IncidentChange> DeleteShiftAsync(Guid tenantId, Guid shiftId, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return IncidentChange.Done;
        }

        public async Task<IncidentChange<OnCallShiftView>> RecordHandoverAsync(
            Guid tenantId, Guid shiftId, string? notes, CancellationToken ct = default)
        {
            await AskAsync(ct);
            return new(IncidentOutcome.Done, null, Shift);
        }
    }
}
