using EntKube.Web.Authorization;
using EntKube.Web.Client.Pages;
using EntKube.Web.Components.Account;
using EntKube.Web.Components;
using EntKube.Web.Data.Modules;
using EntKube.Web.Data;
using EntKube.Web.Modules.Composition;
using EntKube.Web.Services.Agents;
using EntKube.Web.Services.ScrapeMonitors;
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
using StackExchange.Redis;

namespace EntKube.Web.Modules;

/// <summary>
/// Which module owns which service, the counterpart to <see cref="ModuleMap.Entities"/>.
///
/// <para>Keyed on the <em>implementation</em> type, because that is the thing a module owns;
/// an interface may well be the contract another module is allowed to depend on later.</para>
///
/// <para><c>ModuleCompositionTests</c> holds this to the services actually registered, so a
/// new service has to be given an owner — or named as platform wiring — before it builds.</para>
/// </summary>
public static partial class ModuleMap
{
    /// <summary>Every module-owned service, and the module that owns it.</summary>
    public static readonly IReadOnlyDictionary<Type, Module> Services = new Dictionary<Type, Module>
    {
        // ---- Identity --------------------------------------------------------------
        [typeof(EntKube.Web.Services.PublicApi.ApiTokenService)] = Module.Identity,
        // The hosted MCP server's way back into the API, as the caller's token: API access is Identity's.
        [typeof(EntKube.Web.Services.Mcp.McpLoopback)] = Module.Identity,
        [typeof(AuditService)] = Module.Identity,
        [typeof(CustomerAccessService)] = Module.Identity,
        [typeof(EntKube.Web.Services.Sso.ExternalGroupSync)] = Module.Identity,
        [typeof(EntKube.Web.Services.Jit.JitAccessService)] = Module.Identity,
        [typeof(EntKube.Web.Services.Jit.JitGrantReaperService)] = Module.Identity,
        [typeof(EntKube.Web.Services.Jit.JitProxyService)] = Module.Identity,
        [typeof(EntKube.Web.Services.Jit.JitUpstreamClientPool)] = Module.Identity,
        [typeof(KeycloakBackupSchedulerService)] = Module.Identity,
        [typeof(KeycloakService)] = Module.Identity,
        [typeof(EntKube.Web.Services.Scim.ScimUserService)] = Module.Identity,
        [typeof(TenantRoleService)] = Module.Identity,
        [typeof(TenantService)] = Module.Identity,
        [typeof(UserAccessService)] = Module.Identity,
        [typeof(UserManagementService)] = Module.Identity,

        // ---- Fleet -----------------------------------------------------------------
        [typeof(AgentRegistry)] = Module.Fleet,
        [typeof(Services.Clusters.ClusterClientFactory)] = Module.Fleet,
        [typeof(Api.FleetApi)] = Module.Fleet,
        [typeof(Api.BlueprintOperationsApi)] = Module.Fleet,
        [typeof(BlueprintFromClusterService)] = Module.Fleet,
        [typeof(BootstrapRunnerService)] = Module.Fleet,
        [typeof(ClusterBlueprintService)] = Module.Fleet,
        [typeof(EntKube.Web.Services.ClusterChanges.ClusterChangeGate)] = Module.Fleet,
        [typeof(EntKube.Web.Services.ClusterChanges.AuditClusterChangeRecorder)] = Module.Fleet,
        [typeof(ClusterEgressRelay)] = Module.Fleet,
        [typeof(ClusterEgressTunnel)] = Module.Fleet,
        [typeof(ClusterProvisioningService)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.TalosClusterService)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.KubeadmClusterService)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.BareMetalClusters)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.SshMachineShell)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.PodNetworkInstaller)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.BareMetalEssentialsInstaller)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.TalosCommandRunner)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.NodeForgetter)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.NodeEmptier)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.NodeReopener)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.AddressProbe)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.S3SnapshotStore)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.EtcdSnapshotSchedule)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.EtcdSnapshotScheduleHost)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.KubeadmCertificateSchedule)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.KubeadmCertificateScheduleHost)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.TalosKubeconfigSchedule)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.TalosKubeconfigScheduleHost)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.TalosKubeletCertificateWatch)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.KubeadmOsPatchWatch)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.MachineJoined)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.TalosEnrolment)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.TalosEnrolmentFollowUp)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.AutoscalerSettings)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.BareMetalAutoscaling)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.BareMetalPower)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.RedfishTransport)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.AutoscalerListener)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.RollingRestart)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.RollingRestartHost)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.KubernetesUpgrade)] = Module.Fleet,
        [typeof(EntKube.Web.Services.BareMetal.KubernetesUpgradeHost)] = Module.Fleet,
        [typeof(ClusterTenantResolver)] = Module.Fleet,
        [typeof(EntKube.Web.Services.Dr.DrScanCache)] = Module.Fleet,
        [typeof(EntKube.Web.Services.Dr.DrScanService)] = Module.Fleet,
        [typeof(KubernetesClientFactory)] = Module.Fleet,
        [typeof(KubernetesOperationsService)] = Module.Fleet,
        [typeof(KubernetesProxyClientPool)] = Module.Fleet,
        [typeof(NodeManagementService)] = Module.Fleet,
        [typeof(OpenStackComputeService)] = Module.Fleet,
        [typeof(OpenStackHttpFactory)] = Module.Fleet,
        [typeof(OpenStackInventoryService)] = Module.Fleet,
        [typeof(OpenStackKeystoneClient)] = Module.Fleet,
        [typeof(RemediationService)] = Module.Fleet,
        [typeof(EntKube.Web.Services.Dr.VeleroService)] = Module.Fleet,
        [typeof(WorkloadService)] = Module.Fleet,
        [typeof(VirtualMachineService)] = Module.Fleet,

        // ---- Catalog ---------------------------------------------------------------
        [typeof(Api.CatalogApi)] = Module.Catalog,
        [typeof(Api.ComponentOperationsApi)] = Module.Catalog,
        [typeof(CatalogComponentRegistrar)] = Module.Catalog,
        [typeof(CertificateDistributionReconcileService)] = Module.Catalog,
        [typeof(CertificateDistributionService)] = Module.Catalog,
        [typeof(ClusterProvidedComponents)] = Module.Catalog,
        [typeof(ComponentInstallOrchestrator)] = Module.Catalog,
        [typeof(ComponentLifecycleService)] = Module.Catalog,
        [typeof(ComponentScanService)] = Module.Catalog,
        [typeof(KyvernoUpgradeGuard)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Upgrades.ComponentUpgradeRunner)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Upgrades.ComponentUpgradeService)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Adoption.DriftAdoptionService)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Upgrades.DriftDetectionService)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Upgrades.DriftScanCache)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Upgrades.DriftScanService)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Upgrades.HelmRepoIndexClient)] = Module.Catalog,
        [typeof(EntKube.Web.Services.Upgrades.ReleaseVolumeGuard)] = Module.Catalog,
        [typeof(EntKube.Web.Services.SupplyChain.SupplyChainScanCache)] = Module.Catalog,
        [typeof(EntKube.Web.Services.SupplyChain.SupplyChainScanService)] = Module.Catalog,
        [typeof(EntKube.Web.Services.SupplyChain.SupplyChainService)] = Module.Catalog,
        [typeof(TrustBundleService)] = Module.Catalog,

        // ---- DataServices ----------------------------------------------------------
        [typeof(Api.DataServicesApi)] = Module.DataServices,
        [typeof(Api.PostgresOperationsApi)] = Module.DataServices,
        [typeof(Api.MongoOperationsApi)] = Module.DataServices,
        [typeof(Api.RedisOperationsApi)] = Module.DataServices,
        [typeof(Api.RabbitMQOperationsApi)] = Module.DataServices,
        [typeof(Api.ElasticsearchOperationsApi)] = Module.DataServices,
        [typeof(Api.StorageOperationsApi)] = Module.DataServices,
        [typeof(CnpgService)] = Module.DataServices,
        [typeof(DatabaseService)] = Module.DataServices,
        [typeof(DockerRegistryService)] = Module.DataServices,
        [typeof(ElasticsearchService)] = Module.DataServices,
        [typeof(HarborService)] = Module.DataServices,
        [typeof(KafkaService)] = Module.DataServices,
        [typeof(MessagingStatusPollingService)] = Module.DataServices,
        [typeof(MongoService)] = Module.DataServices,
        [typeof(OpenLdapService)] = Module.DataServices,
        [typeof(OpenStackS3Service)] = Module.DataServices,
        [typeof(RabbitMQService)] = Module.DataServices,
        [typeof(RedisService)] = Module.DataServices,
        [typeof(RegisteredPostgresService)] = Module.DataServices,
        [typeof(SearchStatusPollingService)] = Module.DataServices,
        [typeof(RedisUserReconcileService)] = Module.DataServices,
        [typeof(StorageBrowserService)] = Module.DataServices,
        [typeof(StorageLinkClientFactory)] = Module.DataServices,
        [typeof(StorageService)] = Module.DataServices,

        // ---- Mail ------------------------------------------------------------------
        [typeof(EntKube.Web.Services.Mail.MailDnsCheck)] = Module.Mail,
        [typeof(EntKube.Web.Services.Mail.StalwartDnsService)] = Module.Mail,
        [typeof(StalwartService)] = Module.Mail,

        // ---- Delivery --------------------------------------------------------------
        [typeof(Api.DeliveryApi)] = Module.Delivery,
        [typeof(Api.KyvernoPolicyOperationsApi)] = Module.Delivery,
        [typeof(Api.AutoscalerOperationsApi)] = Module.Delivery,
        [typeof(AppGovernanceService)] = Module.Delivery,
        [typeof(AppOfAppsService)] = Module.Delivery,
        [typeof(CustomerGitService)] = Module.Delivery,
        [typeof(DeploymentImportService)] = Module.Delivery,
        [typeof(DeploymentService)] = Module.Delivery,
        [typeof(DeploymentStatusNotifier)] = Module.Delivery,
        [typeof(DeploymentSyncService)] = Module.Delivery,
        [typeof(GitOperationsService)] = Module.Delivery,
        [typeof(GitSyncService)] = Module.Delivery,
        [typeof(GitWebhookService)] = Module.Delivery,
        [typeof(KedaScalerService)] = Module.Delivery,
        [typeof(KyvernoPolicyService)] = Module.Delivery,
        [typeof(KyvernoPolicyReportService)] = Module.Delivery,
        [typeof(PortalServiceScopeService)] = Module.Delivery,
        [typeof(EntKube.Web.Services.Rollouts.RolloutService)] = Module.Delivery,
        [typeof(EntKube.Web.Services.Rollouts.RolloutWatcherService)] = Module.Delivery,

        // ---- Connectivity ----------------------------------------------------------
        [typeof(AppL4RouteHealthService)] = Module.Connectivity,
        [typeof(AppL4RouteService)] = Module.Connectivity,
        [typeof(VmRouteService)] = Module.Connectivity,
        [typeof(AppRouteService)] = Module.Connectivity,
        [typeof(ConnectivityGraphService)] = Module.Connectivity,
        [typeof(ExternalRouteHealthService)] = Module.Connectivity,
        [typeof(ExternalRouteService)] = Module.Connectivity,
        [typeof(HeadscaleCertSyncService)] = Module.Connectivity,
        [typeof(HeadscaleService)] = Module.Connectivity,
        [typeof(IngressDashboardService)] = Module.Connectivity,
        [typeof(MeshMtlsService)] = Module.Connectivity,
        [typeof(MtlsService)] = Module.Connectivity,
        [typeof(OutboundMtlsService)] = Module.Connectivity,
        [typeof(TailscaleService)] = Module.Connectivity,
        [typeof(VpnService)] = Module.Connectivity,

        // ---- Secrets ---------------------------------------------------------------
        [typeof(ObservedSecretRefreshService)] = Module.Secrets,
        [typeof(SecretExpiryNotificationService)] = Module.Secrets,
        [typeof(SecretExpiryService)] = Module.Secrets,
        [typeof(VaultService)] = Module.Secrets,
        // Orchestrates DataServices, Identity and Delivery services from Secrets — a Phase 0 edge
        // that Phase 1's module contracts are meant to replace. See AppSecretSyncService's doc.
        [typeof(AppSecretSyncService)] = Module.Secrets,
        // The sixth module contract's implementation. Mapped like FleetApi, CatalogApi and the
        // rest, so ModuleCompositionTests can hold Secrets to registering only what it owns.
        [typeof(Api.SecretsApi)] = Module.Secrets,
        [typeof(Api.AppVaultOperationsApi)] = Module.Secrets,

        // ---- Telemetry -------------------------------------------------------------
        [typeof(AlertEscalationService)] = Module.Telemetry,
        [typeof(AlertRoutingService)] = Module.Telemetry,
        [typeof(AlertSyncService)] = Module.Telemetry,
        [typeof(EntKube.Web.Services.Tickets.AlertTicketBridge)] = Module.Telemetry,
        [typeof(EntKube.Web.Services.Tickets.FeedbackTicketBridge)] = Module.Telemetry,
        [typeof(Api.TelemetryApi)] = Module.Telemetry,
        [typeof(Api.IncidentOperationsApi)] = Module.Telemetry,
        [typeof(Api.AlertRuleOperationsApi)] = Module.Telemetry,
        [typeof(Api.NotificationChannelOperationsApi)] = Module.Telemetry,
        [typeof(Api.NotificationProviderOperationsApi)] = Module.Telemetry,
        [typeof(TelemetryBackendRouter)] = Module.Telemetry,
        [typeof(CustomerNotificationService)] = Module.Telemetry,
        [typeof(DashboardService)] = Module.Telemetry,
        [typeof(EfSegmentCatalog)] = Module.Telemetry,
        [typeof(EntKubeTelemetryService)] = Module.Telemetry,
        [typeof(ErrorBudgetService)] = Module.Telemetry,
        [typeof(IncidentCorrelationService)] = Module.Telemetry,
        [typeof(IncidentDispatcher)] = Module.Telemetry,
        [typeof(IncidentService)] = Module.Telemetry,
        [typeof(IngestRateLimiter)] = Module.Telemetry,
        [typeof(IngestTokenService)] = Module.Telemetry,
        [typeof(LogQueryService)] = Module.Telemetry,
        [typeof(EntKube.Web.Services.Telemetry.MetricRollupWriter)] = Module.Telemetry,
        [typeof(LokiService)] = Module.Telemetry,
        [typeof(MimirService)] = Module.Telemetry,
        // NodeLogBackend and NodeTraceService are deliberately absent: they take the tenant they
        // ask the node as, so TelemetryBackendRouter constructs one of each per tenant instead of
        // DI resolving them. That is the same reason ClusterRoutedLogBackend and
        // ClusterRoutedTraceService have never been here — only the router that builds them is.
        [typeof(NotificationProviderConfigService)] = Module.Telemetry,
        [typeof(NotificationService)] = Module.Telemetry,
        [typeof(PromMetricsService)] = Module.Telemetry,
        [typeof(PrometheusService)] = Module.Telemetry,
        [typeof(RumSiteService)] = Module.Telemetry,
        [typeof(LiveScrapeStateReader)] = Module.Telemetry,
        [typeof(ScrapeMonitorService)] = Module.Telemetry,
        [typeof(IScrapeMonitors)] = Module.Telemetry,
        [typeof(ScrapeMonitorReconcileService)] = Module.Telemetry,
        [typeof(SloService)] = Module.Telemetry,
        [typeof(SloTallySweep)] = Module.Telemetry,
        [typeof(ErrorTrackingService)] = Module.Telemetry,
        [typeof(ErrorScanSweep)] = Module.Telemetry,
        [typeof(FeedbackService)] = Module.Telemetry,
        [typeof(FeedbackRetentionService)] = Module.Telemetry,
        [typeof(LogPipelineService)] = Module.Telemetry,
        [typeof(SavedLogQueryService)] = Module.Telemetry,
        [typeof(SyntheticCheckService)] = Module.Telemetry,
        [typeof(SyntheticCheckRunner)] = Module.Telemetry,
        [typeof(SegmentLogService)] = Module.Telemetry,
        [typeof(SegmentRumService)] = Module.Telemetry,
        [typeof(SegmentTelemetryStore)] = Module.Telemetry,
        [typeof(EntKube.Web.Services.Telemetry.TelemetrySegmentBlobStore)] = Module.Telemetry,
        [typeof(SegmentTraceService)] = Module.Telemetry,
        [typeof(StormSuppressionService)] = Module.Telemetry,
        [typeof(TelemetryAlertEvaluator)] = Module.Telemetry,
        [typeof(TelemetryAlertRuleService)] = Module.Telemetry,
        [typeof(TelemetryNodeClient)] = Module.Telemetry,
        [typeof(TelemetryStorageSettingService)] = Module.Telemetry,
        [typeof(TempoService)] = Module.Telemetry,
        [typeof(TenantBlobStoreFactory)] = Module.Telemetry,
        [typeof(UptimeTrackingService)] = Module.Telemetry,

        // ---- Cost ------------------------------------------------------------------
        [typeof(EntKube.Web.Services.Cost.CostLedgerService)] = Module.Cost,
        [typeof(EntKube.Web.Services.Cost.CostLedgerWriter)] = Module.Cost,
        [typeof(Api.CostApi)] = Module.Cost,
        [typeof(EntKube.Web.Services.Cost.CostRateService)] = Module.Cost,
        [typeof(EntKube.Web.Services.Cost.CostReportService)] = Module.Cost,
        [typeof(EntKube.Web.Services.Cost.CostScanCache)] = Module.Cost,
        [typeof(EntKube.Web.Services.Cost.CostScanService)] = Module.Cost,
        [typeof(ResourceUsageCollectorService)] = Module.Cost,

        // ---- Support ---------------------------------------------------------------
        [typeof(Api.SupportApi)] = Module.Support,
        [typeof(Api.TicketApi)] = Module.Support,
        [typeof(EntKube.Web.Services.Contracts.ContractService)] = Module.Support,
        [typeof(JiraAdapter)] = Module.Support,
        [typeof(EntKube.Web.Services.Knowledge.KnowledgeService)] = Module.Support,
        [typeof(EntKube.Web.Services.Mail.MailTriageRuleService)] = Module.Support,
        [typeof(EntKube.Web.Services.Mail.MailboxTokenProvider)] = Module.Support,
        [typeof(EntKube.Web.Services.Reporting.MonthlyReportService)] = Module.Support,
        [typeof(OnCallService)] = Module.Support,
        [typeof(Api.OnCallOperationsApi)] = Module.Support,
        [typeof(ServiceNowAdapter)] = Module.Support,
        [typeof(EntKube.Web.Services.Mail.SmtpSettingsResolver)] = Module.Support,
        [typeof(EntKube.Web.Services.Support.SupportDutyService)] = Module.Support,
        [typeof(EntKube.Web.Services.Mail.SupportMailPoller)] = Module.Support,
        [typeof(EntKube.Web.Services.Mail.SupportMailService)] = Module.Support,
        [typeof(EntKube.Web.Services.Mail.SupportMailboxService)] = Module.Support,
        [typeof(TicketBridgeAdmin)] = Module.Support,
        [typeof(TicketBridgeService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketNotifier)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketWorkService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketOverviews)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketBulkService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TextModuleService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketTemplateService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.MacroService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketChecklistService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketDraftService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.S3AttachmentObjectStore)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketAttachmentService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketNotificationService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketNotifierMailer)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.OutOfOfficeService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketPresenceService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.CalendarFeedService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.KnowledgeBaseService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.SupportReportService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.IssueLinkService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketHighlightService)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.SupportQuickSearch)] = Module.Support,
        [typeof(EntKube.Web.Services.Knowledge.KnowledgeMerge)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.VaultIssueTrackerTokens)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketFollowUp)] = Module.Support,
        [typeof(EntKube.Web.Services.Tickets.TicketFollowUpSweep)] = Module.Support,
        [typeof(EntKube.Web.Services.Time.TimeService)] = Module.Support,

        // ---- Advisor ---------------------------------------------------------------
        [typeof(Api.AdvisorApi)] = Module.Advisor,
        [typeof(AdvisorDigestConfigService)] = Module.Advisor,
        [typeof(AdvisorScanService)] = Module.Advisor,
        [typeof(AdvisorStateService)] = Module.Advisor,
        [typeof(OperationsAdvisorService)] = Module.Advisor,
    };

    /// <summary>
    /// Cross-cutting wiring that belongs to no business module: presence tracking, the
    /// current actor, toasts, kubeconfig materialisation, the backup bundle. These stay
    /// registered in <c>Program.cs</c> rather than in a module's composition file.
    /// </summary>
    public static readonly IReadOnlySet<Type> PlatformServices = new HashSet<Type>
    {
        typeof(BackupService),
        typeof(EntKube.Web.Services.CurrentActor),
        typeof(HasTenantAccessHandler),
        typeof(IdentityRedirectManager),
        typeof(IdentityRevalidatingAuthenticationStateProvider),
        typeof(InMemoryPresenceTracker),
        typeof(KubeconfigMaterializationInterceptor),
        typeof(KubeconfigResolver),
        typeof(PresenceCircuitHandler),
        typeof(PresenceHeartbeatService),
        typeof(RedisPresenceTracker),
        typeof(ToastService),
    };

    /// <summary>The module owning <paramref name="service"/>, or null when it is platform wiring or unmapped.</summary>
    public static Module? ServiceOwner(Type service) => Services.TryGetValue(service, out Module m) ? m : null;
}
