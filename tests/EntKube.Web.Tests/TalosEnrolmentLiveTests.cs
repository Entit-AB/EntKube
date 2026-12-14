using System.Diagnostics;
using System.Net;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.BareMetal;
using EntKube.Web.Services.ClusterChanges;
using EntKube.Web.Services.Clusters;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EntKube.Web.Tests;

/// <summary>
/// Enrolment at boot on a real machine, with the real <c>talosctl</c>: a Talos machine is
/// started from the kernel with the line EntKube gives out, announces itself, is given
/// nothing, is accepted, fetches its configuration by itself, installs, and joins as a worker.
///
/// <para>A no-op unless these are set. <c>ENTKUBE_ENROL_TEST_CONTROL_PLANE</c>: the address of a
/// machine that waits for a configuration; it becomes the cluster's one control plane.
/// <c>ENTKUBE_ENROL_TEST_SOCKET</c>: the path of a Unix socket this test answers the machines
/// on. <c>ENTKUBE_ENROL_TEST_ADDRESS</c>: the address the machines reach that socket through,
/// for example <c>http://10.9.0.32:18099</c>; whatever relays it must say where each question
/// came from in an <c>X-Forwarded-For</c> header. <c>ENTKUBE_ENROL_TEST_BOOT</c>: a program
/// that starts a new machine with the kernel argument it is given as its only argument.
/// <c>ENTKUBE_ENROL_TEST_DISK</c> names the disk Talos installs to (<c>/dev/vda</c> when unset).</para>
///
/// <para>The follow-up is called by the test, the way the host calls it every fifteen
/// seconds. The timer itself, and EntKube's own handling of forwarded headers, are not part
/// of this.</para>
/// </summary>
public sealed class TalosEnrolmentLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? ControlPlane => System.Environment.GetEnvironmentVariable("ENTKUBE_ENROL_TEST_CONTROL_PLANE");

    private static string? Socket => System.Environment.GetEnvironmentVariable("ENTKUBE_ENROL_TEST_SOCKET");

    private static string? Address => System.Environment.GetEnvironmentVariable("ENTKUBE_ENROL_TEST_ADDRESS");

    private static string? Boot => System.Environment.GetEnvironmentVariable("ENTKUBE_ENROL_TEST_BOOT");

    private static string Disk => System.Environment.GetEnvironmentVariable("ENTKUBE_ENROL_TEST_DISK") ?? "/dev/vda";

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private IDisposable? unattended;

    public void Dispose()
    {
        unattended?.Dispose();
        testDb.Dispose();
    }

    [Fact]
    public async Task A_machine_that_starts_with_the_line_announces_itself_gets_nothing_until_accepted_and_then_joins()
    {
        if (ControlPlane is null || Socket is null || Address is null || Boot is null)
        {
            return;
        }

        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "rig" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("talos-enrolment-live-test");
        KubernetesProxyClientPool pool = new(NullLogger<KubernetesProxyClientPool>.Instance);
        KubernetesClientFactory k8s = new(gate, pool);

        NodeManagementService nodes = new NodeManagementService(
            testDb.Factory, new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new ClusterClientFactory(testDb.Factory, k8s, pool), NullLogger<NodeManagementService>.Instance);

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, new InMemorySnapshotStore(),
            nodes.ForgetNodeAtAsync, nodes.EmptyNodeAtAsync, nodes.ReopenNodeAtAsync,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        int toldThatItJoined = 0;

        TalosEnrolment enrolment = new TalosEnrolment(
            testDb.Factory, talos,
            (_, _, _) =>
            {
                toldThatItJoined++;
                return Task.CompletedTask;
            },
            NullLogger<TalosEnrolment>.Instance);

        // ── A cluster of one control plane, added the old way, by its address.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-enrol", $"https://{ControlPlane}:6443", "1.37.1", ControlPlanes: 1,
            InstallDisk: Disk, FirstMachineAddress: ControlPlane, FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        // ── The address the machines ask, answered by the same code EntKube maps.

        await using WebApplication answering = await StartAnsweringAsync(enrolment);

        try
        {
            // ── Open the cluster to machines that announce themselves, and make the line for them.

            EnrolmentOpened opened = await enrolment.OpenAsync(tenantId, clusterId);
            opened.Outcome.Succeeded.Should().BeTrue(opened.Outcome.Message);
            string line = EnrolmentRules.KernelArgument(Address, opened.Key!);

            // ── Start a machine with the line, and wait for it to announce itself.

            Stopwatch sinceBoot = Stopwatch.StartNew();
            await RunAsync(Boot, line);

            BareMetalWaitingMachine announced = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(),
                TimeSpan.FromMinutes(6), "the machine announces itself");

            output.WriteLine($"Announced itself {sinceBoot.Elapsed:m\\:ss} after it was started: address {announced.Address}, serial {announced.Serial}, uuid {announced.Uuid}, network card {announced.Mac}");

            announced.Uuid.Should().NotBeNullOrWhiteSpace();
            announced.Mac.Should().MatchRegex("^([0-9a-f]{2}:){5}[0-9a-f]{2}$");
            announced.Address.Should().NotBe(ControlPlane);

            // ── Nobody has accepted it. It asks again and is given nothing.

            Stopwatch betweenAsks = Stopwatch.StartNew();

            BareMetalWaitingMachine askedAgain = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(w => w.LastAskedAt > announced.LastAskedAt),
                TimeSpan.FromMinutes(5), "the machine asks again while it waits");

            output.WriteLine($"Asked again {askedAgain.LastAskedAt - announced.LastAskedAt:m\\:ss} after the first time (waited {betweenAsks.Elapsed:m\\:ss} for it)");

            askedAgain.HandedOutAt.Should().BeNull();
            (await StoredAsync(clusterId)).Machines.Should().ContainSingle("the machine that waits is not part of the cluster");

            // This is why the machine is answered and not sent anything: while it waits on its
            // configuration address it does not take a configuration from anybody else.

            TalosCommandResult asAWaitingMachine = await TalosProcess.RunAsync(
                TalosCommands.StageOfWaitingMachine(announced.Address), TimeSpan.FromSeconds(30), CancellationToken.None);

            output.WriteLine($"Asked the way a machine added by address is asked, it said: {(asAWaitingMachine.Succeeded ? asAWaitingMachine.Output : asAWaitingMachine.Error).Trim()}");
            asAWaitingMachine.Succeeded.Should().BeFalse("a machine that waits on its configuration address refuses the open service");

            // ── It is accepted. Somebody else asks in its name from another address first.

            MachineAnnouncement inItsName = new MachineAnnouncement(announced.Uuid, announced.Serial, announced.Mac);

            BareMetalOutcome accepted = await enrolment.AcceptAsync(tenantId, clusterId, announced.Id, DateTime.UtcNow);
            accepted.Succeeded.Should().BeTrue(accepted.Message);
            output.WriteLine(accepted.Message);
            Stopwatch sinceAccepted = Stopwatch.StartNew();

            EnrolmentAnswer toAStranger = await enrolment.AnswerAsync(opened.Key!, inItsName, "10.9.0.250", DateTime.UtcNow);
            toAStranger.Kind.Should().Be(EnrolmentAnswerKind.Wait, "the question came from another address than the machine's");

            // ── The machine asks by itself and is handed the configuration.

            BareMetalWaitingMachine handed = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(w => w.HandedOutAt is not null && w.MachineId is not null),
                TimeSpan.FromMinutes(5), "the accepted machine fetches its configuration");

            output.WriteLine($"Fetched its configuration {sinceAccepted.Elapsed:m\\:ss} after it was accepted, from {handed.Address}");
            handed.Address.Should().Be(announced.Address);

            BareMetalMachine joining = (await StoredAsync(clusterId)).Machines.Single(m => m.Id == handed.MachineId);
            joining.Role.Should().Be(BareMetalMachineRole.Worker);
            joining.Address.Should().Be(announced.Address);

            // ── Whoever asks in its name right afterwards from another address gets no copy.
            //    From the machine's own address, a question later than the two minutes in
            //    which a lost copy is made good gets none either. (The machine itself is not
            //    asked for here inside those two minutes: that would hand out a copy.)

            EnrolmentAnswer toAStrangerAfterwards = await enrolment.AnswerAsync(opened.Key!, inItsName, "10.9.0.250", DateTime.UtcNow);
            toAStrangerAfterwards.Kind.Should().Be(EnrolmentAnswerKind.Wait);

            DateTime later = DateTime.UtcNow + EnrolmentRules.LostCopyMadeGoodWithin + TimeSpan.FromSeconds(30);
            EnrolmentAnswer aSecondTime = await enrolment.AnswerAsync(opened.Key!, inItsName, announced.Address, later);
            aSecondTime.Kind.Should().Be(EnrolmentAnswerKind.Wait);

            // ── The follow-up comes by until the machine has joined.

            Stopwatch untilMember = Stopwatch.StartNew();

            while ((await StoredAsync(clusterId)).Machines.Single(m => m.Id == handed.MachineId).State == BareMetalMachineState.Joining)
            {
                untilMember.Elapsed.Should().BeLessThan(EnrolmentRules.ComesUpWithin + TimeSpan.FromMinutes(2), "the follow-up settles it within its own limit");
                await enrolment.FollowUpAsync(tenantId, clusterId, DateTime.UtcNow);
                await Task.Delay(TimeSpan.FromSeconds(5));
            }

            BareMetalMachine member = (await StoredAsync(clusterId)).Machines.Single(m => m.Id == handed.MachineId);
            output.WriteLine($"{member.State} {untilMember.Elapsed:m\\:ss} after it fetched its configuration ({sinceBoot.Elapsed:m\\:ss} after it was started). {member.LastError}");

            member.State.Should().Be(BareMetalMachineState.Member, member.LastError);
            toldThatItJoined.Should().Be(1);
            (await enrolment.ListAsync(tenantId, clusterId)).Should().BeEmpty("it no longer waits for anything");

            // ── It answers as one of the cluster's, and Kubernetes has it as a node that is ready.

            IReadOnlyDictionary<string, string?> versions = await talos.TalosVersionsAsync(tenantId, clusterId);
            output.WriteLine("Talos releases: " + string.Join(", ", versions.OrderBy(v => v.Key).Select(v => $"{v.Key} {v.Value ?? "no answer"}")));
            versions[announced.Address].Should().NotBeNull("it answers with the cluster's own credentials now");

            Stopwatch untilReady = Stopwatch.StartNew();

            List<NodeInfo> ready = await UntilAsync(
                async () =>
                {
                    KubernetesOperationResult<List<NodeInfo>> asked = await nodes.GetNodesAsync(tenantId, clusterId);
                    return asked.IsSuccess && asked.Data is { Count: 2 } two && two.All(n => n.Ready) ? two : null;
                },
                TimeSpan.FromMinutes(6), "Kubernetes has two nodes that are ready");

            output.WriteLine($"Nodes ready {untilReady.Elapsed:m\\:ss} later: " + string.Join(", ", ready.Select(n => $"{n.Name} [{string.Join(",", n.Roles)}]")));

            // ── Did the machine ask again after it had its configuration?

            await Task.Delay(TimeSpan.FromSeconds(100));
            IReadOnlyList<BareMetalWaitingMachine> backOnTheList = await enrolment.ListAsync(tenantId, clusterId);
            output.WriteLine(backOnTheList.Count == 0
                ? "In the 100 seconds after it joined, it did not ask again"
                : $"After it joined it ASKED AGAIN, at {backOnTheList[0].LastAskedAt:HH:mm:ss}");

            // ── Closing: the key is worth nothing afterwards.

            (await enrolment.CloseAsync(tenantId, clusterId)).Succeeded.Should().BeTrue();
            (await enrolment.AnswerAsync(opened.Key!, new MachineAnnouncement(Guid.NewGuid().ToString(), "x", null), "10.9.0.251", DateTime.UtcNow))
                .Kind.Should().Be(EnrolmentAnswerKind.Unknown);
        }
        finally
        {
            if (System.Environment.GetEnvironmentVariable("ENTKUBE_KEEP_CLUSTER") is null)
            {
                BareMetalOutcome gone = await talos.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
                output.WriteLine(gone.Message);
            }
        }
    }

    /// <summary>
    /// Answer on the Unix socket with the endpoint EntKube maps. Whatever relays the machines'
    /// questions to the socket says where each came from; here that is taken at its word,
    /// which is right for a rig and is what EntKube's forwarded-headers setting decides in
    /// earnest.
    /// </summary>
    private static async Task<WebApplication> StartAnsweringAsync(TalosEnrolment enrolment)
    {
        if (File.Exists(Socket))
        {
            File.Delete(Socket!);
        }

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(Socket!));
        builder.Services.AddSingleton(enrolment);

        WebApplication app = builder.Build();

        app.Use(async (context, next) =>
        {
            string? from = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();

            if (IPAddress.TryParse(from, out IPAddress? address))
            {
                context.Connection.RemoteIpAddress = address;
            }

            await next();
        });

        app.MapEnrolmentEndpoint();
        await app.StartAsync();

        // The relay runs as another user: let it connect.

        File.SetUnixFileMode(Socket!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        return app;
    }

    private async Task RunAsync(string program, string argument)
    {
        ProcessStartInfo start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(argument);

        using Process process = Process.Start(start)!;
        string said = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        output.WriteLine($"{program}: {said.Trim()}");
        process.ExitCode.Should().Be(0, said);
    }

    /// <summary>Ask every three seconds until there is an answer. Gives up by a stopwatch, not by the clock on the wall.</summary>
    private static async Task<T> UntilAsync<T>(Func<Task<T?>> ask, TimeSpan patience, string what)
        where T : class
    {
        Stopwatch waited = Stopwatch.StartNew();

        while (true)
        {
            T? answer = await ask();

            if (answer is not null)
            {
                return answer;
            }

            waited.Elapsed.Should().BeLessThan(patience, $"waiting until {what}");
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }
}
