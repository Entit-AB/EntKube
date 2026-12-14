using System.Security.Cryptography.X509Certificates;
using EntKube.Web.Services.BareMetal.ExternalGrpc;
using EntKube.Web.Services.ClusterChanges;
using Grpc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Who is calling? An autoscaler is known by the certificate it shows and by nothing else.
/// That it holds the certificate's key was proven when the connection was made; what is
/// left to check here is that the certificate has not run out.
/// </summary>
public static class AutoscalerCaller
{
    /// <summary>The fingerprint to look the caller's cluster up by, or nothing for a caller who showed no certificate or one that is not valid today.</summary>
    public static string? Of(X509Certificate2? shown, DateTime now)
    {
        if (shown is null || now < shown.NotBefore.ToUniversalTime() || now > shown.NotAfter.ToUniversalTime())
        {
            return null;
        }

        return AutoscalingRules.FingerprintOf(shown);
    }
}

/// <summary>
/// The door autoscalers call at. It is a listener of its own, on a port of its own, beside
/// the web application and sharing nothing with it but the services behind: nobody signs in
/// here, there are no pages, and nothing but the autoscaler's interface is answered. Both
/// sides show a certificate. EntKube's comes from the files named in the configuration and
/// is read again when the files change, so that a renewed certificate is taken up without a
/// restart.
///
/// When the configuration names no port there is no listener, and when the certificate
/// cannot be read that is logged and EntKube starts without it.
/// </summary>
public sealed class AutoscalerListener(
    IServiceProvider application,
    AutoscalerSettings settings,
    ILoggerFactory loggers) : IHostedService
{
    private readonly ILogger logger = loggers.CreateLogger<AutoscalerListener>();
    private readonly Lock reading = new Lock();

    private WebApplication? door;
    private X509Certificate2? certificate;
    private DateTime certificateWrittenAt;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!settings.IsOn)
        {
            return;
        }

        // Without a certificate to show there is no point in listening: every autoscaler
        // would hang up. Say so and leave the rest of EntKube to start.

        if (CurrentCertificate() is null)
        {
            return;
        }

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();

        builder.Services.AddSingleton(loggers);
        builder.Services.AddSingleton(new TheApplication(application));
        builder.Services.AddGrpc();

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(settings.Port, port =>
        {
            port.Protocols = HttpProtocols.Http2;

            port.UseHttps(https =>
            {
                https.ServerCertificateSelector = (_, _) => CurrentCertificate();

                // A caller must show a certificate, and any certificate will do for the
                // connection: which one it is, is what decides whose cluster the call is
                // about, and that is looked up for every call.

                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.ClientCertificateValidation = (_, _, _) => true;
            });
        }));

        door = builder.Build();
        door.MapGrpcService<AutoscalerProvider>();

        await door.StartAsync(cancellationToken);

        logger.LogInformation("Listening for cluster autoscalers on port {Port}", settings.Port);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (door is not null)
        {
            await door.StopAsync(cancellationToken);
            await door.DisposeAsync();
        }
    }

    /// <summary>
    /// The certificate EntKube shows, read from its files the first time and again whenever
    /// the certificate file has been written since. A file that cannot be read keeps the
    /// certificate that was read before, if there is one.
    /// </summary>
    private X509Certificate2? CurrentCertificate()
    {
        lock (reading)
        {
            try
            {
                DateTime writtenAt = File.GetLastWriteTimeUtc(settings.CertificatePath!);

                if (certificate is null || writtenAt != certificateWrittenAt)
                {
                    // Read through a copy with the key in it in the one form every
                    // platform's TLS takes: a certificate straight from PEM files cannot be
                    // shown on all of them.

                    using X509Certificate2 fromFiles = X509Certificate2.CreateFromPemFile(settings.CertificatePath!, settings.KeyPath!);
                    certificate = X509CertificateLoader.LoadPkcs12(fromFiles.Export(X509ContentType.Pkcs12), password: null);
                    certificateWrittenAt = writtenAt;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                logger.LogError(ex, "The certificate EntKube shows cluster autoscalers could not be read from {Path}", settings.CertificatePath);
            }

            return certificate;
        }
    }

    /// <summary>The web application's services, handed to the listener's own under a name of their own.</summary>
    public sealed record TheApplication(IServiceProvider Services);
}

/// <summary>
/// The autoscaler's interface, as the Kubernetes cluster autoscaler defines it for a
/// provider outside itself. Each call is passed to <see cref="BareMetalAutoscaling"/> with
/// who is calling, and the answer is put in the interface's words. Three answers have a
/// word of their own: a caller we do not know, a group the caller does not have, and
/// something that cannot be done now.
///
/// The calls the interface marks as optional (prices, what a machine of the group would
/// look like, per-group settings) are left unanswered, which the autoscaler understands.
/// </summary>
public sealed class AutoscalerProvider(AutoscalerListener.TheApplication application) : CloudProvider.CloudProviderBase
{
    public override Task<NodeGroupsResponse> NodeGroups(NodeGroupsRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            IReadOnlyList<AutoscalerGroup> groups = Checked(await autoscaling.GroupsAsync(caller, now, ct));

            NodeGroupsResponse response = new NodeGroupsResponse();
            response.NodeGroups.AddRange(groups.Select(InTheirWords));
            return response;
        });

    public override Task<NodeGroupForNodeResponse> NodeGroupForNode(NodeGroupForNodeRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            string groupId = Checked(await autoscaling.GroupOfAsync(caller, request.Node?.ProviderID, now, ct));

            // An empty name is how the autoscaler is told that a node is in no group.

            NodeGroup group = new NodeGroup { Id = groupId };

            if (groupId.Length > 0)
            {
                group = InTheirWords(Checked(await autoscaling.GroupsAsync(caller, now, ct)).Single(g => g.Id == groupId));
            }

            return new NodeGroupForNodeResponse { NodeGroup = group };
        });

    public override Task<NodeGroupTargetSizeResponse> NodeGroupTargetSize(NodeGroupTargetSizeRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
            new NodeGroupTargetSizeResponse { TargetSize = Checked(await autoscaling.TargetSizeAsync(caller, request.Id, now, ct)) });

    public override Task<NodeGroupNodesResponse> NodeGroupNodes(NodeGroupNodesRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            IReadOnlyList<AutoscalerMachine> machines = Checked(await autoscaling.MachinesAsync(caller, request.Id, now, ct));

            NodeGroupNodesResponse response = new NodeGroupNodesResponse();

            response.Instances.AddRange(machines.Select(machine => new Instance
            {
                Id = machine.ProviderId,
                Status = new InstanceStatus
                {
                    InstanceState = machine.State switch
                    {
                        AutoscalerMachineState.Running => InstanceStatus.Types.InstanceState.InstanceRunning,
                        AutoscalerMachineState.Coming => InstanceStatus.Types.InstanceState.InstanceCreating,
                        _ => InstanceStatus.Types.InstanceState.InstanceDeleting,
                    },
                },
            }));

            return response;
        });

    public override Task<NodeGroupIncreaseSizeResponse> NodeGroupIncreaseSize(NodeGroupIncreaseSizeRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            Checked(await autoscaling.GrowAsync(caller, request.Id, request.Delta, now, ct));
            return new NodeGroupIncreaseSizeResponse();
        });

    public override Task<NodeGroupDeleteNodesResponse> NodeGroupDeleteNodes(NodeGroupDeleteNodesRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            Checked(await autoscaling.TakeOutAsync(caller, request.Id, [.. request.Nodes.Select(node => node.ProviderID)], now, ct));
            return new NodeGroupDeleteNodesResponse();
        });

    public override Task<NodeGroupDecreaseTargetSizeResponse> NodeGroupDecreaseTargetSize(NodeGroupDecreaseTargetSizeRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            // The autoscaler says "by minus two" where EntKube says "give up on two".

            Checked(await autoscaling.GiveUpOnAsync(caller, request.Id, -request.Delta, now, ct));
            return new NodeGroupDecreaseTargetSizeResponse();
        });

    // Asked at every pass and when the autoscaler stops. There is nothing to refresh or to
    // tidy: every answer is read from the database when it is asked for. They are answered
    // all the same, and only to a caller we know, so that a stranger learns nothing from them.

    public override Task<RefreshResponse> Refresh(RefreshRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            Checked(await autoscaling.GroupsAsync(caller, now, ct));
            return new RefreshResponse();
        });

    public override Task<CleanupResponse> Cleanup(CleanupRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            Checked(await autoscaling.GroupsAsync(caller, now, ct));
            return new CleanupResponse();
        });

    // The machines EntKube knows of are not told apart by their graphics cards.

    public override Task<GPULabelResponse> GPULabel(GPULabelRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            Checked(await autoscaling.GroupsAsync(caller, now, ct));
            return new GPULabelResponse { Label = "" };
        });

    public override Task<GetAvailableGPUTypesResponse> GetAvailableGPUTypes(GetAvailableGPUTypesRequest request, ServerCallContext context) =>
        AnswerAsync(context, async (autoscaling, caller, now, ct) =>
        {
            Checked(await autoscaling.GroupsAsync(caller, now, ct));
            return new GetAvailableGPUTypesResponse();
        });

    /// <summary>
    /// One call: find out who calls, borrow the application's services for as long as the
    /// call lasts, and answer.
    /// </summary>
    private async Task<T> AnswerAsync<T>(
        ServerCallContext context, Func<BareMetalAutoscaling, string?, DateTime, CancellationToken, Task<T>> answer)
    {
        DateTime now = DateTime.UtcNow;
        string? caller = AutoscalerCaller.Of(context.GetHttpContext().Connection.ClientCertificate, now);

        // Nobody is signed in when an autoscaler calls, so the work says what it is. That is
        // the name it goes by wherever a change to a cluster is written down.

        using IServiceScope scope = application.Services.CreateScope();
        using IDisposable unattended = scope.DeclareUnattended("bare-metal-autoscaler");
        BareMetalAutoscaling autoscaling = scope.ServiceProvider.GetRequiredService<BareMetalAutoscaling>();

        return await answer(autoscaling, caller, now, context.CancellationToken);
    }

    /// <summary>The value of an answer that went well, or the interface's word for how it did not.</summary>
    private static T Checked<T>(AutoscalerReply<T> reply) => reply.Kind switch
    {
        AutoscalerReplyKind.Done => reply.Value!,
        AutoscalerReplyKind.UnknownCaller => throw new RpcException(new Status(StatusCode.Unauthenticated, "No cluster of this EntKube was given the certificate this call was made with.")),
        AutoscalerReplyKind.UnknownGroup => throw new RpcException(new Status(StatusCode.NotFound, "This cluster has no group of that name.")),
        _ => throw new RpcException(new Status(StatusCode.FailedPrecondition, reply.Message ?? "That cannot be done now.")),
    };

    private static NodeGroup InTheirWords(AutoscalerGroup group) =>
        new NodeGroup { Id = group.Id, MinSize = group.Smallest, MaxSize = group.Largest, Debug = group.Note };
}
