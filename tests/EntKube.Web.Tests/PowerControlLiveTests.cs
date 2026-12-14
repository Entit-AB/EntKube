using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
/// Power control on real machines behind a real management controller: EntKube speaks
/// Redfish over TLS to a controller that looks after two machines, switches one on for a
/// person, and lets the upstream cluster autoscaler grow the cluster by the other, which is
/// off: it is switched on, starts, announces itself, is accepted without a person and joins.
/// When the pods are gone the autoscaler has a machine taken out; it is wiped, starts anew
/// and is switched off. Then the cluster grows by it once more.
///
/// <para>A no-op unless these are set. <c>ENTKUBE_POWER_TEST_CONTROL_PLANE</c>,
/// <c>_SOCKET</c>, <c>_ADDRESS</c>, <c>_GRPC_SOCKET</c> and <c>_GRPC_ADDRESS</c> as in
/// <see cref="AutoscalingLiveTests"/>. <c>ENTKUBE_POWER_TEST_BMC</c>: the controller's
/// address; <c>_USER</c> and <c>_PASSWORD</c>: what it takes; <c>_SYSTEMS</c>: the paths of
/// its two machines, with a comma between. <c>ENTKUBE_POWER_TEST_RIG</c>: a program that
/// does to the rig what a person in the server room would: <c>define &lt;line&gt;</c> makes
/// both machines start from a kernel with that line when they are switched on,
/// <c>state &lt;n&gt;</c> says whether machine n really runs, <c>fingerprint</c> prints the
/// fingerprint of the controller's certificate, and <c>newcert</c> gives the controller
/// another certificate. <c>kubectl</c> and <c>helm</c> must be on the path.</para>
///
/// <para>The background pass is run by the test every fifteen seconds, through the same
/// class the host runs.</para>
/// </summary>
public sealed class PowerControlLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Variable(string name) => System.Environment.GetEnvironmentVariable($"ENTKUBE_POWER_TEST_{name}");

    private static string? ControlPlane => Variable("CONTROL_PLANE");

    private static string? Socket => Variable("SOCKET");

    private static string? Address => Variable("ADDRESS");

    private static string? GrpcSocket => Variable("GRPC_SOCKET");

    private static string? GrpcAddress => Variable("GRPC_ADDRESS");

    private static string? Rig => Variable("RIG");

    private static string? Bmc => Variable("BMC");

    private static string? Systems => Variable("SYSTEMS");

    private static string Disk => Variable("DISK") ?? "/dev/vda";

    private const string Workload = """
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: one-per-machine
          namespace: default
        spec:
          replicas: 2
          selector:
            matchLabels:
              app: one-per-machine
          template:
            metadata:
              labels:
                app: one-per-machine
            spec:
              terminationGracePeriodSeconds: 1
              affinity:
                podAntiAffinity:
                  requiredDuringSchedulingIgnoredDuringExecution:
                    - labelSelector:
                        matchLabels:
                          app: one-per-machine
                      topologyKey: kubernetes.io/hostname
              containers:
                - name: pause
                  image: registry.k8s.io/pause:3.10
                  resources:
                    requests:
                      cpu: 100m
        """;

    private readonly InterceptingTestDb testDb = new(Convert.FromBase64String(TestServices.TestRootKeyBase64));
    private readonly Guid tenantId = Guid.NewGuid();
    private readonly string work = Directory.CreateTempSubdirectory("entkube-power-live-").FullName;
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private IDisposable? unattended;

    public void Dispose()
    {
        stop.Cancel();
        unattended?.Dispose();
        testDb.Dispose();
        Directory.Delete(work, recursive: true);
    }

    [Fact]
    public async Task A_machine_that_is_off_is_switched_on_when_the_autoscaler_asks_and_switched_off_after_it_was_taken_out()
    {
        if (ControlPlane is null || Socket is null || Address is null || GrpcSocket is null || GrpcAddress is null
            || Rig is null || Bmc is null || Systems is null || Variable("USER") is null || Variable("PASSWORD") is null)
        {
            return;
        }

        string user = Variable("USER")!;
        string password = Variable("PASSWORD")!;
        string[] systems = Systems.Split(',');
        Guid environmentId = Guid.NewGuid();

        using (ApplicationDbContext db = testDb.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "live", Slug = $"live-{tenantId:N}" });
            db.Environments.Add(new Data.Environment { Id = environmentId, TenantId = tenantId, Name = "rig" });
            await db.SaveChangesAsync();
        }

        VaultService vault = testDb.CreateVaultService();

        ClusterChangeGate gate = new(new ConfigurationBuilder().Build(), NullLogger<ClusterChangeGate>.Instance);
        unattended = gate.DeclareUnattended("power-control-live-test");
        KubernetesProxyClientPool pool = new(NullLogger<KubernetesProxyClientPool>.Instance);
        KubernetesClientFactory k8s = new(gate, pool);

        NodeManagementService nodes = new NodeManagementService(
            testDb.Factory, new AuditService(testDb.Factory, new EntKube.Web.Modules.Api.DeliveryApi(testDb.Factory)),
            new ClusterClientFactory(testDb.Factory, k8s, pool), NullLogger<NodeManagementService>.Instance);

        TalosClusterService talos = new TalosClusterService(
            testDb.Factory, vault, TalosProcess.RunAsync, new InMemorySnapshotStore(),
            nodes.ForgetNodeAtAsync, nodes.EmptyNodeAtAsync, nodes.ReopenNodeAtAsync,
            NullLogger<TalosClusterService>.Instance, TalosPacing.Patient);

        TalosEnrolment enrolment = new TalosEnrolment(testDb.Factory, talos, (_, _, _) => Task.CompletedTask, NullLogger<TalosEnrolment>.Instance);

        // The real way out to the controller: HTTPS, the certificate written down the first time.
        BareMetalPower power = new BareMetalPower(testDb.Factory, vault, enrolment, RedfishHttp.SendAsync, NullLogger<BareMetalPower>.Instance);

        AutoscalerSettings settings = AListenersSettings();
        BareMetalAutoscaling autoscaling = new BareMetalAutoscaling(testDb.Factory, enrolment, talos, power, settings, NullLogger<BareMetalAutoscaling>.Instance);

        ServiceCollection services = new ServiceCollection();
        services.AddScoped(_ => autoscaling);
        AutoscalerListener listener = new AutoscalerListener(services.BuildServiceProvider(), settings, NullLoggerFactory.Instance);
        await listener.StartAsync(CancellationToken.None);
        _ = PassOnAsync(GrpcSocket, settings.Port, stop.Token);

        // ── A cluster of one control plane, added by its address.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-power", $"https://{ControlPlane}:6443", "1.37.1", ControlPlanes: 1,
            InstallDisk: Disk, FirstMachineAddress: ControlPlane, FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        await using WebApplication answering = await StartAnsweringAsync(enrolment);

        TalosEnrolmentFollowUp pass = new TalosEnrolmentFollowUp(testDb.Factory, enrolment, autoscaling, power, NullLogger<TalosEnrolmentFollowUp>.Instance);

        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await pass.RunOnceAsync(DateTime.UtcNow, stop.Token);
                await Task.Delay(TimeSpan.FromSeconds(15), stop.Token);
            }
        });

        try
        {
            string kubeconfig = Path.Combine(work, "kubeconfig");

            using (ApplicationDbContext db = testDb.CreateContext())
            {
                Guid secretId = (await db.KubernetesClusters.AsNoTracking().SingleAsync(c => c.Id == clusterId)).KubeconfigSecretId!.Value;
                await File.WriteAllTextAsync(kubeconfig, (await vault.GetKubeconfigBundleByIdAsync(tenantId, secretId))!.ConfigYaml);
            }

            // ── The machines are racked, switched off, and set to start from a kernel with the cluster's line.

            EnrolmentOpened opened = await enrolment.OpenAsync(tenantId, clusterId);
            opened.Outcome.Succeeded.Should().BeTrue(opened.Outcome.Message);
            output.WriteLine((await RunAsync(Rig, "define", EnrolmentRules.KernelArgument(Address, opened.Key!))).Trim());

            // ── A person adds the controller. Two things it is refused for first.

            BareMetalOutcome whichOne = await power.AddAsync(tenantId, clusterId, new NewPowerSwitch("unsaid", Bmc, null, user, password), DateTime.UtcNow);
            whichOne.Succeeded.Should().BeFalse();
            output.WriteLine($"Added without saying which machine: {whichOne.Message}");

            BareMetalOutcome wrongPassword = await power.AddAsync(tenantId, clusterId, new NewPowerSwitch("guess", Bmc, systems[0], user, password + "x"), DateTime.UtcNow);
            wrongPassword.Succeeded.Should().BeFalse();
            output.WriteLine($"Added with a wrong password: {wrongPassword.Message}");

            (await power.ListAsync(tenantId, clusterId)).Should().BeEmpty("nothing is kept of a controller that was refused");

            for (int n = 1; n <= 2; n++)
            {
                BareMetalOutcome added = await power.AddAsync(tenantId, clusterId, new NewPowerSwitch($"machine {n}", Bmc, systems[n - 1], user, password), DateTime.UtcNow);
                added.Succeeded.Should().BeTrue(added.Message);
                output.WriteLine($"Added machine {n}: {added.Message}");
            }

            string itsCertificate = (await RunAsync(Rig, "fingerprint")).Trim();
            (await power.ListAsync(tenantId, clusterId)).Should().OnlyContain(p => p.CertificateFingerprint == itsCertificate && p.State == BareMetalPowerState.Off && p.MachineUuid != null);
            output.WriteLine($"openssl says the controller's certificate has the fingerprint {itsCertificate}: the same");

            // ── A person switches the first machine on. It starts, announces itself, and is accepted by hand.

            Stopwatch sinceOn = Stopwatch.StartNew();
            BareMetalOutcome on1 = await power.SwitchAsync(tenantId, clusterId, (await SwitchAsync(power, clusterId, 1)).Id, on: true, DateTime.UtcNow);
            on1.Succeeded.Should().BeTrue(on1.Message);
            output.WriteLine($"Switched machine 1 on. The rig says it is: {(await RunAsync(Rig, "state", "1")).Trim()}; machine 2: {(await RunAsync(Rig, "state", "2")).Trim()}");

            BareMetalWaitingMachine first = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(),
                TimeSpan.FromMinutes(6), "the first machine announces itself");

            BareMetalPowerSwitch its = await SwitchAsync(power, clusterId, 1);

            output.WriteLine(
                $"Machine 1 announced itself {sinceOn.Elapsed:m\\:ss} after it was switched on, from {first.Address}. "
                + $"It says its UUID is {first.Uuid}; its controller says {its.MachineUuid}; taken for the same machine: {RedfishRules.IsTheSameMachine(its.MachineUuid, first.Uuid)}");

            RedfishRules.IsTheSameMachine(its.MachineUuid, first.Uuid).Should().BeTrue();

            string firstName = AutoscalingRules.ProviderIdOf(first.Id);
            (await enrolment.AcceptAsync(tenantId, clusterId, first.Id, DateTime.UtcNow)).Succeeded.Should().BeTrue();

            BareMetalMachine firstWorker = await UntilAsync(
                async () => (await StoredAsync(clusterId)).Machines.FirstOrDefault(m => m.ProviderId == firstName && m.State == BareMetalMachineState.Member),
                TimeSpan.FromMinutes(12), "the first worker has joined");

            (await SwitchAsync(power, clusterId, 1)).MachineId.Should().Be(firstWorker.Id, "the pass learned which controller is whose while the machine was on its way in");

            BareMetalOutcome offRefused = await power.SwitchAsync(tenantId, clusterId, its.Id, on: false, DateTime.UtcNow);
            offRefused.Succeeded.Should().BeFalse();
            (await RunAsync(Rig, "state", "1")).Trim().Should().Be("running");
            output.WriteLine($"Switching machine 1 off while it is a worker: {offRefused.Message}");

            // ── Let the cluster scale by itself between one and three, and install what that says.

            AutoscalingTurnedOn on = await autoscaling.TurnOnAsync(tenantId, clusterId, 1, 3, DateTime.UtcNow);
            on.Outcome.Succeeded.Should().BeTrue(on.Outcome.Message);
            string caller = (await StoredAsync(clusterId)).AutoscalerCertificateFingerprint!;

            string secret = Path.Combine(work, "entkube-autoscaler.yaml");
            int from = on.Instructions!.IndexOf("apiVersion: v1", StringComparison.Ordinal);
            int to = on.Instructions.IndexOf("# -----", from, StringComparison.Ordinal);
            await File.WriteAllTextAsync(secret, on.Instructions[from..to]);
            await RunAsync("kubectl", "--kubeconfig", kubeconfig, "apply", "-f", secret);
            await RunAsync("helm", "repo", "add", "autoscaler", "https://kubernetes.github.io/autoscaler", "--force-update");

            await RunAsync(
                "helm", "--kubeconfig", kubeconfig, "upgrade", "--install", "cluster-autoscaler", "autoscaler/cluster-autoscaler",
                "--namespace", "kube-system",
                "--set", "cloudProvider=externalgrpc",
                "--set", "autoDiscovery.clusterName=entkube",
                "--set", $"extraArgs.cloud-config={AutoscalingRules.MountPath}/cloud-config",
                "--set", $"extraVolumeSecrets.{AutoscalingRules.SecretName}.name={AutoscalingRules.SecretName}",
                "--set", $"extraVolumeSecrets.{AutoscalingRules.SecretName}.mountPath={AutoscalingRules.MountPath}",

                // Only so that the test does not take an hour, as in the autoscaling test.
                "--set", "extraArgs.scan-interval=10s",
                "--set", "extraArgs.scale-down-unneeded-time=1m",
                "--set", "extraArgs.scale-down-delay-after-add=1m",
                "--set", "extraArgs.v=4",
                "--set", "tolerations[0].key=node-role.kubernetes.io/control-plane",
                "--set", "tolerations[0].operator=Exists",
                "--set", "tolerations[0].effect=NoSchedule",
                "--wait", "--timeout", "8m");

            string seen = await UntilTextAsync(
                async () =>
                {
                    string status = await RunAsync(allowFailure: true, "kubectl", "--kubeconfig", kubeconfig, "-n", "kube-system", "get", "configmap", "cluster-autoscaler-status", "-o", "jsonpath={.data.status}");
                    return status.Contains(AutoscalingRules.GroupId) ? status : null;
                },
                TimeSpan.FromMinutes(5), "the autoscaler has seen the group");

            AutoscalerGroup told = (await autoscaling.GroupsAsync(caller, DateTime.UtcNow)).Value!.Single();
            told.Largest.Should().Be(2, "one worker, nothing waits, and one machine is off");
            output.WriteLine($"What the autoscaler is told: {told.Note}; largest {told.Largest}. Its own account:\n{seen.Trim()}");

            // ── Two pods that will not share a machine. Nothing waits; one machine is off.

            string workload = Path.Combine(work, "workload.yaml");
            await File.WriteAllTextAsync(workload, Workload);
            await GrowByTheMachineThatIsOffAsync("The first time", power, enrolment, clusterId, kubeconfig, workload, machineNumber: 2);

            // ── The pods go. Two workers stand idle and one must stay.

            await RunAsync("kubectl", "--kubeconfig", kubeconfig, "delete", "-f", workload);
            Stopwatch sinceIdle = Stopwatch.StartNew();

            BareMetalPowerSwitch toGo = await UntilAsync(
                async () => (await power.ListAsync(tenantId, clusterId)).FirstOrDefault(p => p.SwitchOffSince is not null),
                TimeSpan.FromMinutes(12), "the autoscaler has a machine taken out and it is noted to be switched off");

            output.WriteLine($"{toGo.Name} was taken out of the cluster {sinceIdle.Elapsed:m\\:ss} after the pods were deleted, and is to be switched off once it has started anew");

            BareMetalPowerSwitch off = await UntilAsync(
                async () => (await power.ListAsync(tenantId, clusterId)).FirstOrDefault(p => p.Id == toGo.Id && p.SwitchOffSince is null && p.State == BareMetalPowerState.Off),
                TimeSpan.FromMinutes(12), "the machine that was taken out is switched off");

            int gone = int.Parse(off.Name[^1..]);
            string really = (await RunAsync(Rig, "state", gone.ToString())).Trim();
            output.WriteLine($"{off.Name} was switched off {sinceIdle.Elapsed:m\\:ss} after the pods were deleted. The rig says it is: {really}. It is nobody's machine again: {off.MachineId is null}");
            really.Should().Be("shut off");
            off.MachineId.Should().BeNull();
            off.LastError.Should().BeNull();
            (await enrolment.ListAsync(tenantId, clusterId)).Should().BeEmpty("a machine that is off does not wait");

            AutoscalerGroup afterwards = (await autoscaling.GroupsAsync(caller, DateTime.UtcNow)).Value!.Single();
            afterwards.Largest.Should().Be(2);
            output.WriteLine($"What the autoscaler is told afterwards: {afterwards.Note}; largest {afterwards.Largest}");

            // ── And once more: the machine that was wiped and switched off is the one the cluster grows by.

            await GrowByTheMachineThatIsOffAsync("The second time", power, enrolment, clusterId, kubeconfig, workload, machineNumber: gone);

            // ── Somebody replaces the controller's certificate. EntKube does not speak to it.

            await RunAsync("kubectl", "--kubeconfig", kubeconfig, "delete", "-f", workload);
            (await autoscaling.TurnOffAsync(tenantId, clusterId)).Succeeded.Should().BeTrue();

            string newCertificate = (await RunAsync(Rig, "newcert")).Trim();
            newCertificate.Should().NotBe(itsCertificate);

            BareMetalOutcome stranger = await UntilAsync(
                async () =>
                {
                    BareMetalOutcome asked = await power.CheckAsync(tenantId, clusterId, off.Id, DateTime.UtcNow);
                    return asked.Message.Contains("another certificate") ? asked : null;
                },
                TimeSpan.FromMinutes(2), "the controller shows its new certificate");

            stranger.Succeeded.Should().BeFalse();
            output.WriteLine($"After the controller was given another certificate ({newCertificate}): {stranger.Message}");
            (await power.ListAsync(tenantId, clusterId)).Single(p => p.Id == off.Id).CertificateFingerprint.Should().Be(itsCertificate);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);

            if (System.Environment.GetEnvironmentVariable("ENTKUBE_KEEP_CLUSTER") is null)
            {
                BareMetalOutcome gone = await talos.DecommissionAsync(tenantId, clusterId, withoutSnapshot: true);
                output.WriteLine(gone.Message);
            }
        }
    }

    /// <summary>
    /// Two pods that will not share a machine are created while one worker runs and one
    /// machine is off. The autoscaler asks for one more; EntKube switches the machine on; it
    /// starts, announces itself, is accepted without a person, and both pods run.
    /// </summary>
    private async Task GrowByTheMachineThatIsOffAsync(
        string when, BareMetalPower power, TalosEnrolment enrolment, Guid clusterId, string kubeconfig, string workload, int machineNumber)
    {
        (await RunAsync(Rig!, "state", machineNumber.ToString())).Trim().Should().Be("shut off");
        await RunAsync("kubectl", "--kubeconfig", kubeconfig, "apply", "-f", workload);
        Stopwatch sincePods = Stopwatch.StartNew();

        BareMetalPowerSwitch switchedOn = await UntilAsync(
            async () => (await power.ListAsync(tenantId, clusterId)).FirstOrDefault(p => p.SwitchedOnForGrowthAt is not null),
            TimeSpan.FromMinutes(6), "the autoscaler asks for a machine and one is switched on");

        switchedOn.Name.Should().Be($"machine {machineNumber}");
        output.WriteLine($"{when}: {switchedOn.Name} was switched on {sincePods.Elapsed:m\\:ss} after the pods were created. The rig says it is: {(await RunAsync(Rig!, "state", machineNumber.ToString())).Trim()}");

        BareMetalWaitingMachine announced = await UntilAsync(
            async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(w => RedfishRules.IsTheSameMachine(switchedOn.MachineUuid, w.Uuid)),
            TimeSpan.FromMinutes(8), "the machine that was switched on announces itself");

        output.WriteLine($"{when}: it announced itself {sincePods.Elapsed:m\\:ss} after the pods were created, from {announced.Address}");

        BareMetalMachine joined = await UntilAsync(
            async () => (await StoredAsync(clusterId)).Machines.FirstOrDefault(m => m.Address == announced.Address && m.State == BareMetalMachineState.Member),
            TimeSpan.FromMinutes(14), "the machine that was switched on has joined");

        BareMetalPowerSwitch afterwards = (await power.ListAsync(tenantId, clusterId)).Single(p => p.Id == switchedOn.Id);
        afterwards.SwitchedOnForGrowthAt.Should().BeNull();
        afterwards.MachineId.Should().Be(joined.Id);
        output.WriteLine($"{when}: it was accepted without a person and a member of the cluster {sincePods.Elapsed:m\\:ss} after the pods were created");

        string whereThePodsRun = await UntilTextAsync(
            async () =>
            {
                string pods = await RunAsync("kubectl", "--kubeconfig", kubeconfig, "get", "pods", "-l", "app=one-per-machine", "-o", "jsonpath={range .items[*]}{.status.phase}@{.spec.nodeName} {end}");
                return pods.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(p => p.StartsWith("Running@")) == 2 ? pods : null;
            },
            TimeSpan.FromMinutes(6), "both pods run");

        output.WriteLine($"{when}: both pods ran {sincePods.Elapsed:m\\:ss} after they were created: {whereThePodsRun.Trim()}");
    }

    private async Task<BareMetalPowerSwitch> SwitchAsync(BareMetalPower power, Guid clusterId, int machineNumber) =>
        (await power.ListAsync(tenantId, clusterId)).Single(p => p.Name == $"machine {machineNumber}");

    /// <summary>Settings for a listener on a free port of this machine, with a certificate for the address the autoscaler dials.</summary>
    private AutoscalerSettings AListenersSettings()
    {
        int port;

        using (TcpListener probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        string host = GrpcAddress!.Split(':')[0];

        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256);
        SubjectAlternativeNameBuilder names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Parse(host));
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, 0, critical: true));

        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));

        AutoscalerSettings settings = new AutoscalerSettings
        {
            Port = port,
            Address = GrpcAddress,
            CertificatePath = Path.Combine(work, "tls.crt"),
            KeyPath = Path.Combine(work, "tls.key"),
        };

        File.WriteAllText(settings.KeyPath, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(settings.CertificatePath, certificate.ExportCertificatePem());
        return settings;
    }

    /// <summary>
    /// Pass whatever arrives on the Unix socket on to the listener's port, byte for byte and
    /// both ways. The connection is TLS between the autoscaler and the listener; nothing in
    /// between can read it or answer for either side.
    /// </summary>
    private static async Task PassOnAsync(string socketPath, int port, CancellationToken ct)
    {
        if (File.Exists(socketPath))
        {
            File.Delete(socketPath);
        }

        using Socket door = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        door.Bind(new UnixDomainSocketEndPoint(socketPath));
        door.Listen(64);

        File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);

        while (!ct.IsCancellationRequested)
        {
            Socket arrived = await door.AcceptAsync(ct);

            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        using NetworkStream outside = new NetworkStream(arrived, ownsSocket: true);
                        using TcpClient inside = new TcpClient();
                        await inside.ConnectAsync(IPAddress.Loopback, port, ct);
                        using NetworkStream listener = inside.GetStream();

                        await Task.WhenAny(outside.CopyToAsync(listener, ct), listener.CopyToAsync(outside, ct));
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                    {
                        // One connection that ended badly is that connection's business.
                    }
                },
                ct);
        }
    }

    /// <summary>Answer machines' questions on the Unix socket, with the endpoint EntKube maps; as in the enrolment test.</summary>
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

        File.SetUnixFileMode(Socket!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        return app;
    }

    private Task<string> RunAsync(string program, params string[] arguments) => RunAsync(allowFailure: false, program, arguments);

    private async Task<string> RunAsync(bool allowFailure, string program, params string[] arguments)
    {
        ProcessStartInfo start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        Task<string> said = process.StandardOutput.ReadToEndAsync();
        Task<string> complained = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0 && !allowFailure)
        {
            output.WriteLine($"{program} {string.Join(' ', arguments.Take(6))}: {await complained}");
            process.ExitCode.Should().Be(0, await complained);
        }

        return await said;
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

    private static Task<string> UntilTextAsync(Func<Task<string?>> ask, TimeSpan patience, string what) => UntilAsync(ask, patience, what);

    private async Task<BareMetalCluster> StoredAsync(Guid clusterId)
    {
        using ApplicationDbContext db = testDb.CreateContext();
        return await db.BareMetalClusters.AsNoTracking().Include(b => b.Machines).SingleAsync(b => b.ClusterId == clusterId);
    }
}
