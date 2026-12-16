using EntKube.Web.Authorization;
using EntKube.Web.Client.Pages;
using EntKube.Web.Components.Account;
using EntKube.Web.Components;
using EntKube.Web.Data.Modules;
using EntKube.Web.Data;
using EntKube.Web.Services.Agents;
using EntKube.Web.Services.Telemetry;
using EntKube.Web.Services.Tickets.Bridge;
using EntKube.Web.Services.Tickets;
using EntKube.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace EntKube.Web.Modules.Composition;

/// <summary>
/// Service registrations for the <see cref="Module.Fleet"/> module — clusters, nodes, cloud providers, blueprints, the apply path and disaster recovery.
///
/// <para>Moved out of <c>Program.cs</c>, which had 188 of these in one run with nothing
/// saying which subsystem any of them belonged to. Which module owns a service is recorded
/// in <see cref="ModuleMap.Services"/>, and <c>ModuleCompositionTests</c> keeps that map and
/// these files from drifting apart.</para>
/// </summary>
internal static class FleetServices
{
    internal static IServiceCollection AddFleetModule(this IServiceCollection services)
    {
        services.AddScoped<KubernetesOperationsService>();
        services.AddScoped<NodeManagementService>();
        services.AddScoped<WorkloadService>();
        services.AddScoped<VirtualMachineService>();
        services.AddSingleton<KubernetesProxyClientPool>();
        services.AddScoped<ClusterTenantResolver>();
        services.AddScoped<EntKube.Web.Services.ClusterChanges.IClusterChangeRecorder,
            EntKube.Web.Services.ClusterChanges.AuditClusterChangeRecorder>();
        services.AddScoped<EntKube.Web.Services.ClusterChanges.IClusterChangeGate, EntKube.Web.Services.ClusterChanges.ClusterChangeGate>();
        services.AddScoped<IKubernetesClientFactory, KubernetesClientFactory>();
        services.AddSingleton<OpenStackHttpFactory>();
        services.AddSingleton<ClusterEgressTunnel>();
        services.AddSingleton<AgentRegistry>();
        services.AddScoped<ClusterEgressRelay>();
        services.AddScoped<OpenStackKeystoneClient>();
        services.AddScoped<OpenStackComputeService>();
        services.AddScoped<OpenStackInventoryService>();
        services.AddScoped<ClusterProvisioningService>();

        // Clusters on the customer's own machines. The runner is registered as a function so
        // that the service's decisions can be tested against pretend machines.
        services.AddSingleton<EntKube.Web.Services.BareMetal.TalosCommandRunner>(EntKube.Web.Services.BareMetal.TalosProcess.RunAsync);
        services.AddScoped<EntKube.Web.Services.BareMetal.ISnapshotStore, EntKube.Web.Services.BareMetal.S3SnapshotStore>();
        services.AddScoped<EntKube.Web.Services.BareMetal.NodeForgetter>(sp => sp.GetRequiredService<NodeManagementService>().ForgetNodeAtAsync);
        services.AddScoped<EntKube.Web.Services.BareMetal.NodeEmptier>(sp => sp.GetRequiredService<NodeManagementService>().EmptyNodeAtAsync);
        services.AddScoped<EntKube.Web.Services.BareMetal.NodeReopener>(sp => sp.GetRequiredService<NodeManagementService>().ReopenNodeAtAsync);
        services.AddScoped<EntKube.Web.Services.BareMetal.TalosClusterService>();
        services.AddSingleton<EntKube.Web.Services.BareMetal.IMachineShell, EntKube.Web.Services.BareMetal.SshMachineShell>();
        services.AddScoped<EntKube.Web.Services.BareMetal.PodNetworkInstaller>(sp =>
            new EntKube.Web.Services.BareMetal.CatalogPodNetwork(
                sp.GetRequiredService<CatalogComponentRegistrar>(),
                sp.GetRequiredService<ComponentInstallOrchestrator>()).InstallAsync);
        services.AddScoped<EntKube.Web.Services.BareMetal.KubeadmClusterService>();
        services.AddSingleton<EntKube.Web.Services.BareMetal.AddressProbe>(EntKube.Web.Services.BareMetal.TcpKnock.SomethingAnswersAsync);
        services.AddScoped<EntKube.Web.Services.BareMetal.BareMetalClusters>();
        services.AddScoped<EntKube.Web.Services.BareMetal.BareMetalEssentialsInstaller>();
        services.AddScoped<EntKube.Web.Services.BareMetal.EtcdSnapshotSchedule>();
        services.AddSingletonWork<EntKube.Web.Services.BareMetal.EtcdSnapshotScheduleHost>();
        services.AddScoped<EntKube.Web.Services.BareMetal.KubeadmCertificateSchedule>();
        services.AddSingletonWork<EntKube.Web.Services.BareMetal.KubeadmCertificateScheduleHost>();
        services.AddScoped<EntKube.Web.Services.BareMetal.TalosKubeconfigSchedule>();
        services.AddScoped<EntKube.Web.Services.BareMetal.TalosKubeletCertificateWatch>();
        services.AddScoped<EntKube.Web.Services.BareMetal.KubeadmOsPatchWatch>();
        services.AddSingletonWork<EntKube.Web.Services.BareMetal.TalosKubeconfigScheduleHost>();
        services.AddScoped<EntKube.Web.Services.BareMetal.MachineJoined>(sp => async (tenantId, clusterId, ct) =>
            await sp.GetRequiredService<EntKube.Web.Services.BareMetal.BareMetalEssentialsInstaller>().InstallPlannedAsync(tenantId, clusterId, ct));
        services.AddScoped<EntKube.Web.Services.BareMetal.TalosEnrolment>();
        services.AddScoped<EntKube.Web.Services.BareMetal.TalosEnrolmentFollowUp>();

        // Clusters that grow and shrink by themselves. The settings say whether this EntKube
        // takes calls from autoscalers at all; the listener is every instance's own, because
        // an autoscaler's call lands on whichever instance the load balancer picks.
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("Autoscaling").Get<EntKube.Web.Services.BareMetal.AutoscalerSettings>()
            ?? new EntKube.Web.Services.BareMetal.AutoscalerSettings());
        services.AddScoped<EntKube.Web.Services.BareMetal.BareMetalAutoscaling>();

        // Switching machines on and off through their management controllers. The one way
        // out to a controller is registered here, so a test can stand a pretend one in.
        services.AddSingleton<EntKube.Web.Services.BareMetal.RedfishTransport>(_ => EntKube.Web.Services.BareMetal.RedfishHttp.SendAsync);
        services.AddScoped<EntKube.Web.Services.BareMetal.BareMetalPower>();
        services.AddPerInstanceWork<EntKube.Web.Services.BareMetal.AutoscalerListener>();
        services.AddScoped<EntKube.Web.Services.BareMetal.RollingRestart>();
        services.AddSingletonWork<EntKube.Web.Services.BareMetal.RollingRestartHost>();
        services.AddScoped<EntKube.Web.Services.BareMetal.KubernetesUpgrade>();
        services.AddSingletonWork<EntKube.Web.Services.BareMetal.KubernetesUpgradeHost>();
        services.AddScoped<RemediationService>();
        services.AddScoped<EntKube.Web.Services.Dr.VeleroService>();
        services.AddSingleton<EntKube.Web.Services.Dr.DrScanCache>();
        services.AddSingletonWork<EntKube.Web.Services.Dr.DrScanService>();
        services.AddScoped<ClusterBlueprintService>();
        services.AddScoped<BlueprintFromClusterService>();
        services.AddSingletonWork<BootstrapRunnerService>();

        // The module's contract — what everyone else is allowed to know about it.
        services.AddScoped<EntKube.Contracts.Fleet.IFleetApi, EntKube.Web.Modules.Api.FleetApi>();

        // Blueprints for callers outside the Blueprints page — the public API, and through it agents.
        services.AddScoped<EntKube.Contracts.Fleet.IBlueprintOperations, EntKube.Web.Modules.Api.BlueprintOperationsApi>();

        // Reaching a cluster without holding its credentials — see docs/decomposition.md §4.0.1.
        services.AddScoped<EntKube.Web.Services.Clusters.IClusterClientFactory,
            EntKube.Web.Services.Clusters.ClusterClientFactory>();

        return services;
    }
}
