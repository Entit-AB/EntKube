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
/// A cluster that scales by itself, on real machines, with the real Kubernetes cluster
/// autoscaler installed in it from the upstream chart and calling this test's listener the
/// way it would call EntKube: a worker that announced itself is in the cluster, a second
/// machine waits, pods that have nowhere to run make the autoscaler ask for one more, the
/// waiting machine is accepted without a person and joins, and when the pods are gone the
/// autoscaler asks for a machine to be taken out, which is wiped and announces itself again.
///
/// <para>A no-op unless these are set. <c>ENTKUBE_AUTOSCALE_TEST_CONTROL_PLANE</c>: the address
/// of a machine that waits for a configuration; it becomes the cluster's one control plane.
/// <c>ENTKUBE_AUTOSCALE_TEST_SOCKET</c> and <c>ENTKUBE_AUTOSCALE_TEST_ADDRESS</c>: the Unix
/// socket this test answers machines' questions on and the address the machines reach it
/// through, as in <see cref="TalosEnrolmentLiveTests"/>. <c>ENTKUBE_AUTOSCALE_TEST_GRPC_SOCKET</c>
/// and <c>ENTKUBE_AUTOSCALE_TEST_GRPC_ADDRESS</c>: a Unix socket whatever relays the
/// autoscaler's calls passes them to, byte for byte, and the address (<c>10.9.0.32:18443</c>)
/// the autoscaler reaches that relay at. <c>ENTKUBE_AUTOSCALE_TEST_BOOT</c>: a program that
/// starts a new machine, given its number and the kernel argument. <c>kubectl</c> and
/// <c>helm</c> must be on the path.</para>
///
/// <para>The background pass is run by the test every fifteen seconds, through the same
/// class the host runs. The host's timer, and the "Autoscaling" section being read from the
/// configuration, are not part of this.</para>
/// </summary>
public sealed class AutoscalingLiveTests(ITestOutputHelper output) : IDisposable
{
    private static string? Variable(string name) => System.Environment.GetEnvironmentVariable($"ENTKUBE_AUTOSCALE_TEST_{name}");

    private static string? ControlPlane => Variable("CONTROL_PLANE");

    private static string? Socket => Variable("SOCKET");

    private static string? Address => Variable("ADDRESS");

    private static string? GrpcSocket => Variable("GRPC_SOCKET");

    private static string? GrpcAddress => Variable("GRPC_ADDRESS");

    private static string? Boot => Variable("BOOT");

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
    private readonly string work = Directory.CreateTempSubdirectory("entkube-autoscale-live-").FullName;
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
    public async Task The_upstream_autoscaler_grows_the_cluster_by_a_machine_that_waits_and_gives_one_back_when_it_is_idle()
    {
        if (ControlPlane is null || Socket is null || Address is null || GrpcSocket is null || GrpcAddress is null || Boot is null)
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
        unattended = gate.DeclareUnattended("autoscaling-live-test");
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

        // ── This test's listener for the autoscaler, with a certificate for the address the
        //    autoscaler will reach it at, and a way in from the relay's socket.

        AutoscalerSettings settings = AListenersSettings();
        BareMetalPower power = new BareMetalPower(testDb.Factory, testDb.CreateVaultService(), enrolment, RedfishHttp.SendAsync, NullLogger<BareMetalPower>.Instance);
        BareMetalAutoscaling autoscaling = new BareMetalAutoscaling(testDb.Factory, enrolment, talos, power, settings, NullLogger<BareMetalAutoscaling>.Instance);

        ServiceCollection services = new ServiceCollection();
        services.AddScoped(_ => autoscaling);
        AutoscalerListener listener = new AutoscalerListener(services.BuildServiceProvider(), settings, NullLoggerFactory.Instance);
        await listener.StartAsync(CancellationToken.None);
        _ = PassOnAsync(GrpcSocket, settings.Port, stop.Token);

        // ── A cluster of one control plane, added by its address.

        BareMetalOutcome created = await talos.CreateAsync(tenantId, new NewTalosCluster(
            environmentId, "ek-autoscale", $"https://{ControlPlane}:6443", "1.37.1", ControlPlanes: 1,
            InstallDisk: Disk, FirstMachineAddress: ControlPlane, FirstMachineFingerprint: null, RegistryMirrors: []));

        created.Succeeded.Should().BeTrue(created.Message);
        Guid clusterId = created.ClusterId!.Value;

        await using WebApplication answering = await StartAnsweringAsync(enrolment);

        // ── The background pass, every fifteen seconds like the host's.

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

            // ── The first worker comes in the way enrolment was built: it announces itself and a person accepts it.

            EnrolmentOpened opened = await enrolment.OpenAsync(tenantId, clusterId);
            opened.Outcome.Succeeded.Should().BeTrue(opened.Outcome.Message);
            string line = EnrolmentRules.KernelArgument(Address, opened.Key!);

            await RunAsync(Boot, "1", line);

            BareMetalWaitingMachine first = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(),
                TimeSpan.FromMinutes(6), "the first machine announces itself");

            string firstName = AutoscalingRules.ProviderIdOf(first.Id);
            (await enrolment.AcceptAsync(tenantId, clusterId, first.Id, DateTime.UtcNow)).Succeeded.Should().BeTrue();

            await UntilAsync(
                async () => (await StoredAsync(clusterId)).Machines.FirstOrDefault(m => m.ProviderId == firstName && m.State == BareMetalMachineState.Member),
                TimeSpan.FromMinutes(12), "the first worker has joined");

            // Does its node carry the name? This is what the configuration's kubelet argument is for.

            string namesOnNodes = await UntilTextAsync(
                async () =>
                {
                    string names = await RunAsync("kubectl", "--kubeconfig", kubeconfig, "get", "nodes", "-o", "jsonpath={range .items[*]}{.metadata.name}={.spec.providerID} {end}");
                    return names.Contains(firstName) ? names : null;
                },
                TimeSpan.FromMinutes(5), "the first worker's node carries its name");

            output.WriteLine($"Nodes and the names they carry: {namesOnNodes.Trim()}");

            // ── Let the cluster scale by itself between one and three, and install what that says.

            AutoscalingTurnedOn on = await autoscaling.TurnOnAsync(tenantId, clusterId, 1, 3, DateTime.UtcNow);
            on.Outcome.Succeeded.Should().BeTrue(on.Outcome.Message);

            string secret = Path.Combine(work, "entkube-autoscaler.yaml");
            int from = on.Instructions!.IndexOf("apiVersion: v1", StringComparison.Ordinal);
            int to = on.Instructions.IndexOf("# -----", from, StringComparison.Ordinal);
            await File.WriteAllTextAsync(secret, on.Instructions[from..to]);
            output.WriteLine(await RunAsync("kubectl", "--kubeconfig", kubeconfig, "apply", "-f", secret));

            Stopwatch sinceInstall = Stopwatch.StartNew();
            await RunAsync("helm", "repo", "add", "autoscaler", "https://kubernetes.github.io/autoscaler", "--force-update");

            string installed = await RunAsync(
                "helm", "--kubeconfig", kubeconfig, "upgrade", "--install", "cluster-autoscaler", "autoscaler/cluster-autoscaler",
                "--namespace", "kube-system",
                "--set", "cloudProvider=externalgrpc",
                "--set", "autoDiscovery.clusterName=entkube",
                "--set", $"extraArgs.cloud-config={AutoscalingRules.MountPath}/cloud-config",
                "--set", $"extraVolumeSecrets.{AutoscalingRules.SecretName}.name={AutoscalingRules.SecretName}",
                "--set", $"extraVolumeSecrets.{AutoscalingRules.SecretName}.mountPath={AutoscalingRules.MountPath}",

                // Only so that the test does not take an hour: the autoscaler's own defaults
                // are ten minutes of standing idle and ten minutes of peace after a change.
                "--set", "extraArgs.scan-interval=10s",
                "--set", "extraArgs.scale-down-unneeded-time=1m",
                "--set", "extraArgs.scale-down-delay-after-add=1m",
                "--set", "extraArgs.v=4",

                // The rig's one control plane is where it has to run until there are workers to spare.
                "--set", "tolerations[0].key=node-role.kubernetes.io/control-plane",
                "--set", "tolerations[0].operator=Exists",
                "--set", "tolerations[0].effect=NoSchedule",
                "--wait", "--timeout", "8m");

            output.WriteLine($"The upstream chart installed and its pod ready {sinceInstall.Elapsed:m\\:ss} later: {installed.Split('\n').FirstOrDefault(l => l.StartsWith("CHART") || l.StartsWith("STATUS"))}");

            // The autoscaler writes down what it sees. When our group is in it, it has called and been answered.

            string seen;

            try
            {
                seen = await UntilTextAsync(
                    async () =>
                    {
                        string status = await RunAsync(allowFailure: true, "kubectl", "--kubeconfig", kubeconfig, "-n", "kube-system", "get", "configmap", "cluster-autoscaler-status", "-o", "jsonpath={.data.status}");
                        return status.Contains(AutoscalingRules.GroupId) ? status : null;
                    },
                    TimeSpan.FromMinutes(5), "the autoscaler has seen the group");
            }
            catch (Exception)
            {
                // It did not. What the autoscaler itself says is the only place the reason is.

                output.WriteLine(await RunAsync(allowFailure: true, "kubectl", "--kubeconfig", kubeconfig, "-n", "kube-system", "get", "pods", "-o", "wide"));
                output.WriteLine(await RunAsync(allowFailure: true, "kubectl", "--kubeconfig", kubeconfig, "-n", "kube-system", "describe", "pods", "-l", "app.kubernetes.io/name=externalgrpc-cluster-autoscaler"));
                output.WriteLine(await RunAsync(allowFailure: true, "kubectl", "--kubeconfig", kubeconfig, "-n", "kube-system", "logs", "deployment/cluster-autoscaler-externalgrpc-cluster-autoscaler", "--tail", "80"));
                output.WriteLine(await RunAsync(allowFailure: true, "kubectl", "--kubeconfig", kubeconfig, "-n", "kube-system", "get", "deployments,configmaps"));
                throw;
            }

            output.WriteLine($"The autoscaler saw the group {sinceInstall.Elapsed:m\\:ss} after the install. Its own account:\n{seen.Trim()}");

            // ── A second machine starts and waits. Nothing needs it, so nobody accepts it.

            await RunAsync(Boot, "2", line);

            BareMetalWaitingMachine second = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(w => w.Id != first.Id),
                TimeSpan.FromMinutes(6), "the second machine announces itself");

            string secondName = AutoscalingRules.ProviderIdOf(second.Id);
            await Task.Delay(TimeSpan.FromSeconds(60));
            (await enrolment.ListAsync(tenantId, clusterId)).Single(w => w.Id == second.Id).AcceptedAt.Should().BeNull("no pod waits for a machine");
            output.WriteLine($"The second machine waited a minute at {second.Address} and was not accepted: nothing needed it");

            // ── Two pods that will not share a machine. One runs; the other has nowhere to go.

            string workload = Path.Combine(work, "workload.yaml");
            await File.WriteAllTextAsync(workload, Workload);
            await RunAsync("kubectl", "--kubeconfig", kubeconfig, "apply", "-f", workload);
            Stopwatch sincePods = Stopwatch.StartNew();

            BareMetalWaitingMachine acceptedByTheAutoscaler = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(w => w.Id == second.Id && (w.AcceptedAt is not null || w.HandedOutAt is not null)),
                TimeSpan.FromMinutes(5), "the autoscaler asks for a machine and the one that waits is accepted");

            output.WriteLine($"Accepted without a person {sincePods.Elapsed:m\\:ss} after the pods were created, at {acceptedByTheAutoscaler.Address}");

            await UntilAsync(
                async () => (await StoredAsync(clusterId)).Machines.FirstOrDefault(m => m.ProviderId == secondName && m.State == BareMetalMachineState.Member),
                TimeSpan.FromMinutes(12), "the second worker has joined");

            output.WriteLine($"The second worker was a member {sincePods.Elapsed:m\\:ss} after the pods were created");

            string whereThePodsRun = await UntilTextAsync(
                async () =>
                {
                    string pods = await RunAsync("kubectl", "--kubeconfig", kubeconfig, "get", "pods", "-l", "app=one-per-machine", "-o", "jsonpath={range .items[*]}{.status.phase}@{.spec.nodeName} {end}");
                    return pods.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(p => p.StartsWith("Running@")) == 2 ? pods : null;
                },
                TimeSpan.FromMinutes(6), "both pods run");

            output.WriteLine($"Both pods ran {sincePods.Elapsed:m\\:ss} after they were created: {whereThePodsRun.Trim()}");

            // ── The pods go. Two workers stand idle and one must stay.

            await RunAsync("kubectl", "--kubeconfig", kubeconfig, "delete", "-f", workload);
            Stopwatch sinceIdle = Stopwatch.StartNew();

            BareMetalMachine askedToGo = await UntilAsync(
                async () =>
                {
                    BareMetalCluster now = await StoredAsync(clusterId);

                    // Either still marked, or already taken out by the pass that came by.
                    return now.Machines.FirstOrDefault(m => m.RemovalQueuedAt is not null)
                        ?? (now.Machines.Count(m => m.ProviderId is not null) == 1 ? now.Machines.First(m => m.ProviderId is not null) : null);
                },
                TimeSpan.FromMinutes(8), "the autoscaler asks for a machine to be taken out");

            output.WriteLine($"The autoscaler asked for a machine to be taken out {sinceIdle.Elapsed:m\\:ss} after the pods were deleted");

            BareMetalMachine stayed = await UntilAsync(
                async () =>
                {
                    BareMetalCluster now = await StoredAsync(clusterId);
                    List<BareMetalMachine> announced = [.. now.Machines.Where(m => m.ProviderId is not null)];
                    return announced.Count == 1 && announced[0].RemovalQueuedAt is null ? announced[0] : null;
                },
                TimeSpan.FromMinutes(10), "the machine has been taken out");

            output.WriteLine($"One worker that announced itself was left {sinceIdle.Elapsed:m\\:ss} after the pods were deleted: {stayed.Address}. Asked to go, or left: {askedToGo.Address}");

            // ── The machine that was taken out is wiped, starts anew, and waits again.

            BareMetalWaitingMachine back = await UntilAsync(
                async () => (await enrolment.ListAsync(tenantId, clusterId)).FirstOrDefault(w => w.HandedOutAt is null && w.LastAskedAt > DateTime.UtcNow.AddSeconds(-30)),
                TimeSpan.FromMinutes(8), "the machine that was taken out announces itself again");

            output.WriteLine($"The machine that was taken out announced itself again {sinceIdle.Elapsed:m\\:ss} after the pods were deleted: {back.Address}, serial {back.Serial}");

            string nodesLeft = await UntilTextAsync(
                async () =>
                {
                    string names = await RunAsync("kubectl", "--kubeconfig", kubeconfig, "get", "nodes", "-o", "jsonpath={range .items[*]}{.metadata.name}={.spec.providerID} {end}");
                    return names.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 2 ? names : null;
                },
                TimeSpan.FromMinutes(5), "Kubernetes has two nodes left");

            output.WriteLine($"Nodes left: {nodesLeft.Trim()}");

            // ── The last one stays: the cluster is kept at one or more.

            await Task.Delay(TimeSpan.FromMinutes(3));
            BareMetalCluster atTheEnd = await StoredAsync(clusterId);
            atTheEnd.Machines.Where(m => m.ProviderId is not null).Should().ContainSingle().Which.RemovalQueuedAt.Should().BeNull("one must stay");
            (await enrolment.ListAsync(tenantId, clusterId)).Should().OnlyContain(w => w.AcceptedAt == null, "nothing needs a machine");
            output.WriteLine("Three minutes later the last worker was still there, and the machine that waits had not been accepted");

            // ── Turned off: the autoscaler is turned away.

            (await autoscaling.TurnOffAsync(tenantId, clusterId)).Succeeded.Should().BeTrue();

            string turnedAway = await UntilTextAsync(
                async () =>
                {
                    string log = await RunAsync(allowFailure: true, "kubectl", "--kubeconfig", kubeconfig, "-n", "kube-system", "logs", "deployment/cluster-autoscaler-externalgrpc-cluster-autoscaler", "--since=40s");
                    return log.Split('\n').FirstOrDefault(l => l.Contains("Unauthenticated"));
                },
                TimeSpan.FromMinutes(3), "the autoscaler is turned away after autoscaling was turned off");

            output.WriteLine($"After it was turned off the autoscaler logged: {turnedAway.Trim()}");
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
