using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.OpenApi;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>How far an operation's reads and writes reach.</summary>
public enum TenantReach
{
    /// <summary>
    /// Every row it reads or writes belongs to the tenant named by the bearer token, enforced by a
    /// predicate derived from <c>GetApiPrincipal()!.TenantId</c>.
    /// </summary>
    ConfinedToTheTokenTenant,

    /// <summary>
    /// It reaches rows belonging to other tenants. ⚠️ Not a category anything should be added to
    /// without the decision being made deliberately — see the reason each one carries.
    /// </summary>
    InstallationWide,

    /// <summary>
    /// It touches no tenant-owned data at all — a static document, or a statement about the token
    /// itself. Distinct from "confined" because there is no predicate to point at, and a reader
    /// who found "confined" here would go looking for one.
    /// </summary>
    NoTenantData,
}

/// <summary>
/// Whether the API keeps the promise it makes about itself.
///
/// <para><c>PublicApiEndpoints.cs:11-22</c> says: <i>"Every route is authenticated by a scoped
/// ApiToken and is implicitly scoped to that token's tenant: no route accepts a tenant id from the
/// caller, so a token cannot be pointed at another tenant's data by changing a parameter. That is
/// the single most important property of this file."</i> Nothing tested it.</para>
///
/// <para><b>Measured, operation by operation, with every failure independently attacked.</b> All
/// 24 operations under <c>/api/v1</c> hold it: each derives the tenant only from the principal and
/// passes it as a predicate, and each of the eight that take an entity id from the caller ANDs the
/// tenant clause with the id clause, so naming another tenant's row returns 404 rather than the
/// row. The six user routes under <c>/scim/v2</c> do not hold it at all.</para>
///
/// <para>⚠️ <b>There is no global tenant filter in this codebase</b> — no <c>HasQueryFilter</c>
/// anywhere in <c>src/</c>, and the only EF interceptor is the kubeconfig one. Confinement is
/// per-query, which is why it has to be established per operation and cannot be inferred from the
/// model. It is also why this file is a declaration table rather than a scan: there is no single
/// mechanism a scan could look for.</para>
///
/// <para>⭐ <b>So reach is declared, with no default.</b> Every operation the document describes
/// must appear in <see cref="Reaches"/> or
/// <see cref="Every_operation_declares_how_far_it_reaches"/> fails. That is the same shape as
/// <c>ChangeIntent</c> on the exec verbs and tenant declaration on the sweeps, and for the same
/// reason: the API is about to grow — 77 of the product's capabilities have no route yet — and a
/// defaulted answer lets each new route say nothing while looking considered.</para>
/// </summary>
[Collection(ApiSurfaceCollection.Name)]
public class ApiTenantConfinementTests(GeneratedOpenApiDocumentFixture fixture)
{
    /// <summary>
    /// Every operation, and how far it reaches. Verified by reading each handler into the service
    /// method it calls — not from the path, and not from the handler alone.
    ///
    /// <para>⚠️ Paths keep their route-group prefix here, unlike in
    /// <c>ApiScopeAdvertisementTests</c>. Stripping it would make <c>/api/v1/Users</c> and
    /// <c>/scim/v2/Users</c> the same key, and the whole point of this table is that those two
    /// groups do not behave alike.</para>
    /// </summary>
    /// <summary>The six VM action routes share one handler, so they share one reason.</summary>
    /// <summary>
    /// Every blueprint route goes through BlueprintOperationsApi, which finds what it was named before
    /// it calls the blueprint service — and the service carries its own tenant predicate besides.
    /// </summary>
    private const string BlueprintReach =
        "BlueprintOperationsApi resolves the blueprint by id AND TenantId (a step or variable also by its "
        + "BlueprintId, so one named through another blueprint is a 404) before ClusterBlueprintService, "
        + "whose queries carry the tenant again.";

    private const string BootstrapRunReach =
        "The cluster is resolved by id AND TenantId first; a run is read through Cluster.TenantId and must "
        + "also carry the cluster id in the path, so a run named under another cluster is a 404.";

    private const string RolloutReach =
        "The blueprint by id AND TenantId, then the rollout through Blueprint.TenantId with a check that it "
        + "is this blueprint's; a rollout's clusters must have been bootstrapped from it, which is read "
        + "through Cluster.TenantId.";

    private const string VmActionReach =
        "The cluster is resolved through FleetApi.Scoped (tenant ANDed with id) before the action, and the VM service asks the seam with the same tenant, which refuses a cluster that is not the tenant's.";

    private const string KyvernoReach =
        "KyvernoPolicyOperationsApi answers not-found unless the environment's TenantId is the token's, "
        + "before the service reads or writes anything, and every service call is keyed on that tenant.";

    private const string PostgresReach =
        "PostgresOperationsApi answers not-found unless the Postgres cluster's TenantId is the token's "
        + "(and, for a database, unless it is in that cluster), before CnpgService is called — and every "
        + "service call is keyed on the same tenant.";

    private const string PostgresBindingReach =
        "PostgresOperationsApi asks Delivery for the deployment with the token's tenant (not found "
        + "otherwise), and a binding must be that deployment's own; the database bound must be in one "
        + "of the tenant's Postgres clusters.";

    private const string MongoReach =
        "MongoOperationsApi answers not-found unless the MongoDB cluster's TenantId is the token's "
        + "(and, for a database, unless it is in that cluster), before MongoService is called — and every "
        + "service call is keyed on the same tenant.";

    private const string MongoBindingReach =
        "MongoOperationsApi asks Delivery for the deployment with the token's tenant (not found "
        + "otherwise), and a binding must be that deployment's own; the database bound must be in one "
        + "of the tenant's MongoDB clusters.";

    private const string RedisReach =
        "RedisOperationsApi answers not-found unless the Redis cluster's TenantId is the token's, "
        + "before RedisService is called — and every service call is keyed on the same tenant.";

    private const string RedisBindingReach =
        "RedisOperationsApi asks Delivery for the deployment with the token's tenant (not found "
        + "otherwise), and a binding must be that deployment's own and this tenant's; the Redis bound "
        + "must be one of the tenant's.";

    private const string RabbitMQReach =
        "RabbitMQOperationsApi answers not-found unless the broker's TenantId is the token's, "
        + "before RabbitMQService is called — and every service call is keyed on the same tenant.";

    private const string RabbitMQBindingReach =
        "RabbitMQOperationsApi asks Delivery for the deployment with the token's tenant (not found "
        + "otherwise), and a binding must be that deployment's own and this tenant's, on a broker of the "
        + "tenant's; a new binding's broker must be one of the tenant's.";

    private const string ElasticsearchReach =
        "ElasticsearchOperationsApi answers not-found unless the cluster's TenantId is the token's, "
        + "before ElasticsearchService is called — and every service call is keyed on the same tenant.";

    private const string ElasticsearchUserReach =
        "As for the cluster, and the user must be on that cluster, its own TenantId and its cluster's "
        + "both the token's: a user named through another cluster is not found.";

    private const string ElasticsearchBindingReach =
        "ElasticsearchOperationsApi asks Delivery for the deployment with the token's tenant (not found "
        + "otherwise), and a binding must be that deployment's own and this tenant's, on a cluster and as a "
        + "user of the tenant's; a new binding's user must be on a cluster of the tenant's.";

    private const string StorageLinkReach =
        "StorageOperationsApi answers not-found unless the link's TenantId is the token's, before "
        + "StorageService is called — and every service call is keyed on the same tenant.";

    private const string StorageCreateReach =
        "The environment must be the token's tenant's, and so must the OpenStack connection or the CubeFS "
        + "component named (each asked of StorageService with the tenant), or the answer is not found before "
        + "anything is made; the link is stamped with the tenant.";

    private const string StorageBindingReach =
        "StorageOperationsApi asks Delivery for the deployment with the token's tenant and Fleet for its "
        + "cluster with the same tenant (not found otherwise); a binding must be that deployment's own and "
        + "its link the tenant's, and a new binding's link must be the tenant's.";

    private const string IncidentReach =
        "IncidentOperationsApi reads the incident's status with Cluster.TenantId == the token's tenant "
        + "before IncidentService is called (not found otherwise), and every IncidentService and "
        + "NotificationService call is keyed on the same tenant.";

    private const string IncidentListReach =
        "Every id must be the token's tenant's, read through Cluster.TenantId, or the whole list is "
        + "answered not found and nothing is done; the bulk service call is keyed on the same tenant.";

    private const string MaintenanceWindowReach =
        "IncidentService.GetMaintenanceWindowsAsync and DeleteMaintenanceWindowAsync filter on "
        + "MaintenanceWindow.TenantId == the token's tenant; a new window's cluster must be the tenant's "
        + "(not found before anything is written) and the window is stamped with the tenant.";

    private const string AlertmanagerReach =
        "IncidentOperationsApi answers not-found unless the cluster's TenantId is the token's, before "
        + "PrometheusService is called — which resolves the cluster with the same tenant again.";

    private const string RoutingRuleReach =
        "AlertRuleOperationsApi finds a rule among AlertRoutingService.GetRulesAsync(the token's tenant) "
        + "before it reads, changes or deletes it, and the service filters TenantId again; a new or "
        + "changed rule's channel must be the tenant's own (not a customer's) and its cluster the "
        + "tenant's, or nothing is written.";

    private const string TelemetryRuleReach =
        "AlertRuleOperationsApi finds a rule among TelemetryAlertRuleService.ListAsync(the token's tenant) "
        + "before it reads, changes, switches or deletes it, and the service filters Id AND TenantId "
        + "again; a new rule's cluster and RUM site must be the tenant's, and the service stamps the "
        + "rule with the tenant.";

    private const string NotificationChannelReach =
        "NotificationChannelOperationsApi reads, switches, tests and deletes a channel only through a "
        + "query on its Id AND the token's TenantId AND CustomerId null, so a stranger's channel and one "
        + "of the tenant's customers keeps in the portal are not found; a new channel is stamped with the "
        + "token's tenant and no customer, and a deleted one takes only the tenant's routing rules with it.";

    private const string NotificationProviderReach =
        "NotificationProviderOperationsApi reads, saves and deletes a provider only through "
        + "NotificationProviderConfigService, whose every query is on the token's TenantId AND the provider "
        + "type; a new provider is stamped with the token's tenant, and a saved password or client secret is "
        + "only ever read back from that same tenant's row, so another tenant's secret cannot be reused.";

    private const string OnCallReach =
        "OnCallOperationsApi finds a schedule only through OnCallService's query on its Id AND the "
        + "token's TenantId, and a shift (which has no tenant of its own) only through its schedule's "
        + "TenantId, before anything is read or written; a subconsultant named for a shift must be in "
        + "the token's tenant's register, and \"who is on call now\" asks WhoIsOnCallAsync with the "
        + "token's tenant.";

    private const string AutoscalerReach =
        "AutoscalerOperationsApi answers not-found unless the app (through its customer) and the "
        + "environment are both the token's tenant's, before anything is read or written.";

    private const string AutoscalerOwnReach =
        "As for the app and environment, and the autoscaler must be that app's in that environment: "
        + "the service alone found it by id and tenant, so one named through another app was reached.";

    /// <summary>The one reason the component write routes share: they all find the component the same way.</summary>
    private const string ComponentWriteReach =
        "ComponentOperationsApi.FindAsync: Id == componentId && ClusterId == clusterId && "
        + "Cluster.TenantId == tenantId, before anything is stored or run; another tenant's component, "
        + "or this tenant's under another cluster, is NotFound (ClusterComponentApiTests).";

    /// <summary>The three deployment source edits share one loader, so they share one reason.</summary>
    private const string DeploymentSourceEditReach =
        "DeliveryApi loads the deployment to change with its id ANDed with App.Customer.TenantId == tenant, and answers NotFound otherwise; DeploymentSourceApiTests checks a stranger's row is unchanged.";

    /// <summary>
    /// An app's vault routes share one rule: the app is asked of Delivery with the tenant, and a
    /// secret is found by its id, the app AND the tenant's vault — so another app's secret, a
    /// kubeconfig or a stranger's is not found.
    /// </summary>
    private const string AppVaultReach =
        "AppVaultOperationsApi: the app through IDeliveryApi.GetAppAsync(tenant), an environment or cluster by id AND tenant, a secret by id AND app AND the tenant's vault.";

    private static readonly Dictionary<string, (TenantReach Reach, string Why)> Reaches =
        new(StringComparer.Ordinal)
        {
            ["GET /api/v1/whoami"] =
                (TenantReach.NoTenantData, "Reports the calling token's own tenant and scopes."),

            ["GET /api/v1/clusters"] =
                (TenantReach.ConfinedToTheTokenTenant, "FleetApi.Scoped: Where(c => c.TenantId == tenantId)."),
            ["GET /api/v1/clusters/{clusterId}/components"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The tenant clause is ANDed with the id clause in one query, and the component "
                 + "read carries its own predicate through Cluster.TenantId, so deleting the 404 "
                 + "guard would yield an empty list rather than another tenant's components."),
            ["GET /api/v1/catalog"] =
                (TenantReach.NoTenantData,
                 "ComponentCatalog.Entries is a static list compiled into EntKube, the same for every "
                 + "tenant; the handler takes no principal and reads no table."),
            ["GET /api/v1/catalog/{key}"] =
                (TenantReach.NoTenantData,
                 "ComponentCatalog.GetByKey over the same static list; no principal, no table."),
            ["GET /api/v1/clusters/{clusterId}/components/{componentId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "ICatalogApi.GetComponentAsync is tenant-first (c.Cluster.TenantId == tenantId); the "
                 + "route then requires the component's cluster to be the one in the path."),
            ["PUT /api/v1/clusters/{clusterId}/components/{componentId}/values"] =
                (TenantReach.ConfinedToTheTokenTenant, ComponentWriteReach),
            ["POST /api/v1/clusters/{clusterId}/components/{componentId}/apply"] =
                (TenantReach.ConfinedToTheTokenTenant, ComponentWriteReach),
            ["POST /api/v1/clusters/{clusterId}/components/{componentId}/apply-breaking"] =
                (TenantReach.ConfinedToTheTokenTenant, ComponentWriteReach),
            ["POST /api/v1/clusters/{clusterId}/components/{componentId}/uninstall"] =
                (TenantReach.ConfinedToTheTokenTenant, ComponentWriteReach),
            ["POST /api/v1/clusters/{clusterId}/components"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "ComponentOperationsApi.InstallAsync lists the cluster's components only after "
                 + "KubernetesClusters.Any(Id == clusterId && TenantId == tenantId); a stranger's "
                 + "cluster is NotFound before anything is registered (ClusterComponentApiTests)."),

            ["GET /api/v1/environments/{environmentId}/kyverno-policies"] = (TenantReach.ConfinedToTheTokenTenant, KyvernoReach),
            ["GET /api/v1/environments/{environmentId}/kyverno-policies/results"] = (TenantReach.ConfinedToTheTokenTenant, KyvernoReach),
            ["PUT /api/v1/environments/{environmentId}/kyverno-policies/{policyType}"] = (TenantReach.ConfinedToTheTokenTenant, KyvernoReach),
            ["DELETE /api/v1/environments/{environmentId}/kyverno-policies/{policyType}"] = (TenantReach.ConfinedToTheTokenTenant, KyvernoReach),
            ["POST /api/v1/environments/{environmentId}/kyverno-policies/detect"] = (TenantReach.ConfinedToTheTokenTenant, KyvernoReach),
            ["POST /api/v1/environments/{environmentId}/kyverno-policies/apply"] = (TenantReach.ConfinedToTheTokenTenant, KyvernoReach),
            ["POST /api/v1/environments/{environmentId}/kyverno-policies/custom"] = (TenantReach.ConfinedToTheTokenTenant, KyvernoReach),
            ["DELETE /api/v1/environments/{environmentId}/kyverno-policies/custom/{policyId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The policy must be a custom one of this tenant AND of the environment in the path, so "
                 + "another environment's — or another tenant's — is not found and is left alone."),
            ["GET /api/v1/postgres-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant, "CnpgService.GetClustersAsync: Where(c => c.TenantId == tenantId)."),
            ["GET /api/v1/postgres-clusters/{postgresClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The Kubernetes cluster is asked of Fleet and the storage link of DataServices, both with the "
                 + "token's tenant, before anything is created; the record is stamped with that tenant."),
            ["POST /api/v1/postgres-clusters/import"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The Kubernetes cluster is asked of Fleet with the token's tenant before anything is read; the "
                 + "record is stamped with that tenant."),
            ["DELETE /api/v1/postgres-clusters/{postgresClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/unregister"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/storage"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/restart"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/reapply"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["GET /api/v1/postgres-clusters/{postgresClusterId}/backups"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/backups"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["PUT /api/v1/postgres-clusters/{postgresClusterId}/backup-settings"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/backups/cleanup"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/restore"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/upgrade"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/major-upgrade"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/restore-in-place"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/databases"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/databases/import"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["DELETE /api/v1/postgres-clusters/{postgresClusterId}/databases/{databaseId}"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/databases/{databaseId}/rotate-password"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["POST /api/v1/postgres-clusters/{postgresClusterId}/databases/{databaseId}/sync-credentials"] = (TenantReach.ConfinedToTheTokenTenant, PostgresReach),
            ["GET /api/v1/deployments/{deploymentId}/postgres-bindings"] = (TenantReach.ConfinedToTheTokenTenant, PostgresBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/postgres-bindings"] = (TenantReach.ConfinedToTheTokenTenant, PostgresBindingReach),
            ["DELETE /api/v1/deployments/{deploymentId}/postgres-bindings/{bindingId}"] = (TenantReach.ConfinedToTheTokenTenant, PostgresBindingReach),
            ["GET /api/v1/mongo-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant, "MongoService.GetClustersAsync: Where(c => c.TenantId == tenantId)."),
            ["GET /api/v1/mongo-clusters/{mongoClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The Kubernetes cluster is asked of Fleet and the storage link of DataServices, both with the "
                 + "token's tenant, before anything is created; the record is stamped with that tenant."),
            ["POST /api/v1/mongo-clusters/import"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The Kubernetes cluster is asked of Fleet with the token's tenant before anything is read; the "
                 + "record is stamped with that tenant."),
            ["DELETE /api/v1/mongo-clusters/{mongoClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/unregister"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/restart"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/resize"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/databases"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/databases/register"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["DELETE /api/v1/mongo-clusters/{mongoClusterId}/databases/{databaseId}"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/databases/{databaseId}/unregister"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/databases/{databaseId}/sync-credentials"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/databases/{databaseId}/rotate-password"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["GET /api/v1/mongo-clusters/{mongoClusterId}/backups"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["GET /api/v1/mongo-clusters/{mongoClusterId}/backup-schedule"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/backups"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["PUT /api/v1/mongo-clusters/{mongoClusterId}/backup-settings"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["POST /api/v1/mongo-clusters/{mongoClusterId}/backups/cleanup"] = (TenantReach.ConfinedToTheTokenTenant, MongoReach),
            ["GET /api/v1/deployments/{deploymentId}/mongo-bindings"] = (TenantReach.ConfinedToTheTokenTenant, MongoBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/mongo-bindings"] = (TenantReach.ConfinedToTheTokenTenant, MongoBindingReach),
            ["DELETE /api/v1/deployments/{deploymentId}/mongo-bindings/{bindingId}"] = (TenantReach.ConfinedToTheTokenTenant, MongoBindingReach),
            ["GET /api/v1/redis-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant, "RedisService.GetClustersAsync: Where(c => c.TenantId == tenantId)."),
            ["GET /api/v1/redis-clusters/{redisClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, RedisReach),
            ["POST /api/v1/redis-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The Kubernetes cluster is asked of Fleet with the token's tenant before anything is created; "
                 + "the record is stamped with that tenant."),
            ["DELETE /api/v1/redis-clusters/{redisClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, RedisReach),
            ["POST /api/v1/redis-clusters/{redisClusterId}/per-app-users"] = (TenantReach.ConfinedToTheTokenTenant, RedisReach),
            ["GET /api/v1/deployments/{deploymentId}/redis-bindings"] = (TenantReach.ConfinedToTheTokenTenant, RedisBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/redis-bindings"] = (TenantReach.ConfinedToTheTokenTenant, RedisBindingReach),
            ["DELETE /api/v1/deployments/{deploymentId}/redis-bindings/{bindingId}"] = (TenantReach.ConfinedToTheTokenTenant, RedisBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/redis-bindings/{bindingId}/sync"] = (TenantReach.ConfinedToTheTokenTenant, RedisBindingReach),
            ["PUT /api/v1/deployments/{deploymentId}/redis-bindings/{bindingId}/key-prefix"] = (TenantReach.ConfinedToTheTokenTenant, RedisBindingReach),
            ["GET /api/v1/rabbitmq-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant, "RabbitMQService.GetClustersAsync: Where(c => c.TenantId == tenantId)."),
            ["GET /api/v1/rabbitmq-clusters/{rabbitmqClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, RabbitMQReach),
            ["POST /api/v1/rabbitmq-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The Kubernetes cluster is asked of Fleet with the token's tenant before anything is created, and "
                 + "RabbitMQService asks the cluster seam with that tenant before it records; the record is stamped with it."),
            ["DELETE /api/v1/rabbitmq-clusters/{rabbitmqClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, RabbitMQReach),
            ["GET /api/v1/deployments/{deploymentId}/rabbitmq-bindings"] = (TenantReach.ConfinedToTheTokenTenant, RabbitMQBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/rabbitmq-bindings"] = (TenantReach.ConfinedToTheTokenTenant, RabbitMQBindingReach),
            ["DELETE /api/v1/deployments/{deploymentId}/rabbitmq-bindings/{bindingId}"] = (TenantReach.ConfinedToTheTokenTenant, RabbitMQBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/rabbitmq-bindings/{bindingId}/sync"] = (TenantReach.ConfinedToTheTokenTenant, RabbitMQBindingReach),
            ["GET /api/v1/elasticsearch-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant, "ElasticsearchOperationsApi.ListClustersAsync: Where(c => c.TenantId == tenantId)."),
            ["GET /api/v1/elasticsearch-clusters/{elasticsearchClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchReach),
            ["POST /api/v1/elasticsearch-clusters"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The Kubernetes cluster is asked of Fleet with the token's tenant before anything is created, and "
                 + "ElasticsearchService asks the cluster seam with that tenant before it records; the record is stamped with it."),
            ["DELETE /api/v1/elasticsearch-clusters/{elasticsearchClusterId}"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchReach),
            ["GET /api/v1/elasticsearch-clusters/{elasticsearchClusterId}/users"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchReach),
            ["POST /api/v1/elasticsearch-clusters/{elasticsearchClusterId}/users"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchReach),
            ["PUT /api/v1/elasticsearch-clusters/{elasticsearchClusterId}/users/{userId}/access"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchUserReach),
            ["POST /api/v1/elasticsearch-clusters/{elasticsearchClusterId}/users/{userId}/apply"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchUserReach),
            ["DELETE /api/v1/elasticsearch-clusters/{elasticsearchClusterId}/users/{userId}"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchUserReach),
            ["GET /api/v1/deployments/{deploymentId}/elasticsearch-bindings"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/elasticsearch-bindings"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchBindingReach),
            ["DELETE /api/v1/deployments/{deploymentId}/elasticsearch-bindings/{bindingId}"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/elasticsearch-bindings/{bindingId}/sync"] = (TenantReach.ConfinedToTheTokenTenant, ElasticsearchBindingReach),
            ["GET /api/v1/storage-links"] =
                (TenantReach.ConfinedToTheTokenTenant, "StorageOperationsApi.ListLinksAsync: Where(l => l.TenantId == tenantId)."),
            ["GET /api/v1/storage-links/{storageLinkId}"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["GET /api/v1/storage-links/{storageLinkId}/buckets"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["GET /api/v1/storage-links/{storageLinkId}/cors"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["GET /api/v1/storage-links/{storageLinkId}/policy"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["PUT /api/v1/storage-links/{storageLinkId}/cors"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["PUT /api/v1/storage-links/{storageLinkId}/policy"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["POST /api/v1/storage-links/{storageLinkId}/rotate-credentials"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["DELETE /api/v1/storage-links/{storageLinkId}"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["DELETE /api/v1/storage-links/{storageLinkId}/bucket"] = (TenantReach.ConfinedToTheTokenTenant, StorageLinkReach),
            ["POST /api/v1/storage-links"] = (TenantReach.ConfinedToTheTokenTenant, StorageCreateReach),
            ["POST /api/v1/storage-links/cleura-buckets"] = (TenantReach.ConfinedToTheTokenTenant, StorageCreateReach),
            ["POST /api/v1/storage-links/cubefs-buckets"] = (TenantReach.ConfinedToTheTokenTenant, StorageCreateReach),
            ["GET /api/v1/deployments/{deploymentId}/storage-bindings"] = (TenantReach.ConfinedToTheTokenTenant, StorageBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/storage-bindings"] = (TenantReach.ConfinedToTheTokenTenant, StorageBindingReach),
            ["DELETE /api/v1/deployments/{deploymentId}/storage-bindings/{bindingId}"] = (TenantReach.ConfinedToTheTokenTenant, StorageBindingReach),
            ["POST /api/v1/deployments/{deploymentId}/storage-bindings/{bindingId}/sync"] = (TenantReach.ConfinedToTheTokenTenant, StorageBindingReach),

            ["GET /api/v1/apps/{appId}/environments/{environmentId}/autoscalers"] = (TenantReach.ConfinedToTheTokenTenant, AutoscalerReach),
            ["GET /api/v1/apps/{appId}/environments/{environmentId}/autoscalers/scan"] = (TenantReach.ConfinedToTheTokenTenant, AutoscalerReach),
            ["POST /api/v1/apps/{appId}/environments/{environmentId}/autoscalers"] = (TenantReach.ConfinedToTheTokenTenant, AutoscalerReach),
            ["PUT /api/v1/apps/{appId}/environments/{environmentId}/autoscalers/{autoscalerId}"] = (TenantReach.ConfinedToTheTokenTenant, AutoscalerOwnReach),
            ["DELETE /api/v1/apps/{appId}/environments/{environmentId}/autoscalers/{autoscalerId}"] = (TenantReach.ConfinedToTheTokenTenant, AutoscalerOwnReach),
            ["POST /api/v1/apps/{appId}/environments/{environmentId}/autoscalers/apply"] = (TenantReach.ConfinedToTheTokenTenant, AutoscalerReach),

            ["GET /api/v1/clusters/{clusterId}/virtual-machines"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "FleetApi returns null for a cluster that is not the tenant's (a 404) before any cluster "
                 + "is read, and the read itself goes through ForAsync with the same tenant."),
            ["POST /api/v1/clusters/{clusterId}/virtual-machines/{ns}/{name}/start"] =
                (TenantReach.ConfinedToTheTokenTenant, VmActionReach),
            ["POST /api/v1/clusters/{clusterId}/virtual-machines/{ns}/{name}/stop"] =
                (TenantReach.ConfinedToTheTokenTenant, VmActionReach),
            ["POST /api/v1/clusters/{clusterId}/virtual-machines/{ns}/{name}/restart"] =
                (TenantReach.ConfinedToTheTokenTenant, VmActionReach),
            ["POST /api/v1/clusters/{clusterId}/virtual-machines/{ns}/{name}/pause"] =
                (TenantReach.ConfinedToTheTokenTenant, VmActionReach),
            ["POST /api/v1/clusters/{clusterId}/virtual-machines/{ns}/{name}/unpause"] =
                (TenantReach.ConfinedToTheTokenTenant, VmActionReach),
            ["POST /api/v1/clusters/{clusterId}/virtual-machines/{ns}/{name}/migrate"] =
                (TenantReach.ConfinedToTheTokenTenant, VmActionReach),

            ["GET /api/v1/blueprints"] =
                (TenantReach.ConfinedToTheTokenTenant, "ClusterBlueprintService.GetBlueprintsAsync: Where(b => b.TenantId == tenantId)."),
            ["POST /api/v1/blueprints"] =
                (TenantReach.ConfinedToTheTokenTenant, "Created with the principal's tenant; the taken-name check is per tenant."),
            ["GET /api/v1/blueprints/{blueprintId}"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["PUT /api/v1/blueprints/{blueprintId}"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["DELETE /api/v1/blueprints/{blueprintId}"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["GET /api/v1/blueprints/{blueprintId}/preview/{clusterId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Both the blueprint and the cluster are resolved by id AND TenantId before the preview, which "
                 + "reads the cluster's environment through the same predicate."),
            ["POST /api/v1/blueprints/{blueprintId}/steps"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["PUT /api/v1/blueprints/{blueprintId}/steps/{stepId}"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["POST /api/v1/blueprints/{blueprintId}/steps/{stepId}/move"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["DELETE /api/v1/blueprints/{blueprintId}/steps/{stepId}"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["POST /api/v1/blueprints/{blueprintId}/variables"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["PUT /api/v1/blueprints/{blueprintId}/variables/{variableId}"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["DELETE /api/v1/blueprints/{blueprintId}/variables/{variableId}"] = (TenantReach.ConfinedToTheTokenTenant, BlueprintReach),
            ["PUT /api/v1/blueprints/{blueprintId}/variables/{variableId}/environments/{environmentId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 BlueprintReach + " The environment is resolved by id AND TenantId too, so a value cannot be written against another tenant's."),
            ["GET /api/v1/blueprints/{blueprintId}/rollouts"] = (TenantReach.ConfinedToTheTokenTenant, RolloutReach),
            ["POST /api/v1/blueprints/{blueprintId}/rollouts"] = (TenantReach.ConfinedToTheTokenTenant, RolloutReach),
            ["POST /api/v1/blueprints/{blueprintId}/rollouts/{rolloutId}/promote"] = (TenantReach.ConfinedToTheTokenTenant, RolloutReach),
            ["POST /api/v1/blueprints/{blueprintId}/rollouts/{rolloutId}/cancel"] = (TenantReach.ConfinedToTheTokenTenant, RolloutReach),
            ["POST /api/v1/clusters/{clusterId}/blueprint"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The cluster by id AND TenantId first; BlueprintFromClusterService.GenerateAsync loads it with "
                 + "the same predicate and reads its services through tenant-scoped service queries."),
            ["GET /api/v1/clusters/{clusterId}/bootstrap-runs"] = (TenantReach.ConfinedToTheTokenTenant, BootstrapRunReach),
            ["POST /api/v1/clusters/{clusterId}/bootstrap-runs"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 BootstrapRunReach + " The blueprint is resolved by id AND TenantId, and each override must name one of its steps."),
            ["GET /api/v1/clusters/{clusterId}/bootstrap-runs/{runId}"] = (TenantReach.ConfinedToTheTokenTenant, BootstrapRunReach),
            ["POST /api/v1/clusters/{clusterId}/bootstrap-runs/{runId}/resume"] = (TenantReach.ConfinedToTheTokenTenant, BootstrapRunReach),
            ["POST /api/v1/clusters/{clusterId}/bootstrap-runs/{runId}/cancel"] = (TenantReach.ConfinedToTheTokenTenant, BootstrapRunReach),

            ["GET /api/v1/apps"] =
                (TenantReach.ConfinedToTheTokenTenant, "Tenant predicate in the delivery service."),
            ["GET /api/v1/deployments"] =
                (TenantReach.ConfinedToTheTokenTenant, "Tenant predicate; the optional appId filter is ANDed with it."),
            ["POST /api/v1/deployments/{deploymentId}/sync"] =
                (TenantReach.ConfinedToTheTokenTenant, "The deployment is resolved tenant-first before the sync runs."),
            ["POST /api/v1/deployments/{deploymentId}/restart"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The deployment is resolved through the tenant-scoped delivery query before the "
                 + "restart, and the workload name is passed as an SDK argument rather than "
                 + "interpolated into a command."),
            ["GET /api/v1/deployments/{deploymentId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "DeliveryApi.GetDeploymentSourceAsync reads the deployment through ScopedDeployments "
                 + "(App.Customer.TenantId == tenant) and its manifests through the same path, so a "
                 + "stranger's deployment is a 404 — DeploymentSourceApiTests probes it."),
            ["GET /api/v1/deployments/{deploymentId}/resources"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The deployment is checked through ScopedDeployments first (a 404, not an empty list), "
                 + "and the resources carry their own Deployment.App.Customer.TenantId predicate."),
            ["PUT /api/v1/deployments/{deploymentId}/chart"] =
                (TenantReach.ConfinedToTheTokenTenant, DeploymentSourceEditReach),
            ["PUT /api/v1/deployments/{deploymentId}/helm-values"] =
                (TenantReach.ConfinedToTheTokenTenant, DeploymentSourceEditReach),
            ["PUT /api/v1/deployments/{deploymentId}/git"] =
                (TenantReach.ConfinedToTheTokenTenant, DeploymentSourceEditReach),
            ["PUT /api/v1/deployments/{deploymentId}/manifests/{manifestId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The manifest is loaded with its id AND the path's deployment id AND "
                 + "Deployment.App.Customer.TenantId in one predicate, so neither a stranger's manifest "
                 + "nor one of the tenant's own under another deployment is reached."),
            ["POST /api/v1/apps/{appId}/secrets/sync"] =
                (TenantReach.ConfinedToTheTokenTenant, "The app is resolved tenant-first before any secret is read or pushed."),
            ["GET /api/v1/apps/{appId}/secrets"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["GET /api/v1/apps/{appId}/secrets/{secretId}/versions"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["PUT /api/v1/apps/{appId}/secrets"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["PUT /api/v1/apps/{appId}/certificates"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["PUT /api/v1/apps/{appId}/oauth-clients"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["PUT /api/v1/apps/{appId}/secrets/{secretId}/scope"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["PUT /api/v1/apps/{appId}/secrets/{secretId}/sync"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["POST /api/v1/apps/{appId}/secrets/{secretId}/rollback"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["POST /api/v1/apps/{appId}/secrets/{secretId}/refresh"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),
            ["DELETE /api/v1/apps/{appId}/secrets/{secretId}"] = (TenantReach.ConfinedToTheTokenTenant, AppVaultReach),

            ["GET /api/v1/advisor/findings"] =
                (TenantReach.ConfinedToTheTokenTenant, "Findings are computed for the token's tenant."),
            // The handler's own comment says why the predicate is indirect: an incident carries
            // no TenantId, it belongs to a cluster and the cluster belongs to the tenant.
            ["GET /api/v1/incidents"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Filtered through the cluster, because an incident has no tenant column of its "
                 + "own; the contract applies that once rather than each route repeating it."),
            ["GET /api/v1/incidents/{incidentId}"] = (TenantReach.ConfinedToTheTokenTenant,
                "IncidentService.GetByIdAsync and GetDeliveriesAsync both ask through Cluster.TenantId == the token's tenant."),
            ["GET /api/v1/incidents/groups"] = (TenantReach.ConfinedToTheTokenTenant,
                "IncidentCorrelationService groups GetActiveIncidentsForTenantAsync, which filters Cluster.TenantId."),
            ["GET /api/v1/incidents/stats"] = (TenantReach.ConfinedToTheTokenTenant,
                "GetStatsForTenantAsync, GetTopAlertsAsync and GetAlertsByClusterAsync each filter Cluster.TenantId."),
            ["POST /api/v1/incidents/{incidentId}/acknowledge"] = (TenantReach.ConfinedToTheTokenTenant, IncidentReach),
            ["POST /api/v1/incidents/{incidentId}/resolve"] = (TenantReach.ConfinedToTheTokenTenant, IncidentReach),
            ["PUT /api/v1/incidents/{incidentId}/assignee"] = (TenantReach.ConfinedToTheTokenTenant, IncidentReach),
            ["POST /api/v1/incidents/{incidentId}/notes"] = (TenantReach.ConfinedToTheTokenTenant, IncidentReach),
            ["POST /api/v1/incidents/{incidentId}/renotify"] = (TenantReach.ConfinedToTheTokenTenant, IncidentReach),
            ["POST /api/v1/incidents/acknowledge"] = (TenantReach.ConfinedToTheTokenTenant, IncidentListReach),
            ["POST /api/v1/incidents/resolve"] = (TenantReach.ConfinedToTheTokenTenant, IncidentListReach),
            ["GET /api/v1/maintenance-windows"] = (TenantReach.ConfinedToTheTokenTenant, MaintenanceWindowReach),
            ["POST /api/v1/maintenance-windows"] = (TenantReach.ConfinedToTheTokenTenant, MaintenanceWindowReach),
            ["DELETE /api/v1/maintenance-windows/{windowId}"] = (TenantReach.ConfinedToTheTokenTenant, MaintenanceWindowReach),
            ["GET /api/v1/clusters/{clusterId}/alerts"] = (TenantReach.ConfinedToTheTokenTenant, AlertmanagerReach),
            ["GET /api/v1/clusters/{clusterId}/silences"] = (TenantReach.ConfinedToTheTokenTenant, AlertmanagerReach),
            ["POST /api/v1/clusters/{clusterId}/silences"] = (TenantReach.ConfinedToTheTokenTenant, AlertmanagerReach),
            ["DELETE /api/v1/clusters/{clusterId}/silences/{silenceId}"] = (TenantReach.ConfinedToTheTokenTenant, AlertmanagerReach),
            ["GET /api/v1/alert-routing-rules"] = (TenantReach.ConfinedToTheTokenTenant, RoutingRuleReach),
            ["GET /api/v1/alert-routing-rules/{ruleId}"] = (TenantReach.ConfinedToTheTokenTenant, RoutingRuleReach),
            ["POST /api/v1/alert-routing-rules"] = (TenantReach.ConfinedToTheTokenTenant, RoutingRuleReach),
            ["PUT /api/v1/alert-routing-rules/{ruleId}"] = (TenantReach.ConfinedToTheTokenTenant, RoutingRuleReach),
            ["DELETE /api/v1/alert-routing-rules/{ruleId}"] = (TenantReach.ConfinedToTheTokenTenant, RoutingRuleReach),
            ["GET /api/v1/alert-routing-rules/match"] = (TenantReach.ConfinedToTheTokenTenant,
                "AlertRoutingService.MatchAsync tries only the token tenant's rules, and a cluster in the "
                + "question must be the tenant's (not found before anything is asked)."),
            ["GET /api/v1/telemetry-alert-rules"] = (TenantReach.ConfinedToTheTokenTenant, TelemetryRuleReach),
            ["GET /api/v1/telemetry-alert-rules/{ruleId}"] = (TenantReach.ConfinedToTheTokenTenant, TelemetryRuleReach),
            ["POST /api/v1/telemetry-alert-rules"] = (TenantReach.ConfinedToTheTokenTenant, TelemetryRuleReach),
            ["PUT /api/v1/telemetry-alert-rules/{ruleId}"] = (TenantReach.ConfinedToTheTokenTenant, TelemetryRuleReach),
            ["PUT /api/v1/telemetry-alert-rules/{ruleId}/enabled"] = (TenantReach.ConfinedToTheTokenTenant, TelemetryRuleReach),
            ["DELETE /api/v1/telemetry-alert-rules/{ruleId}"] = (TenantReach.ConfinedToTheTokenTenant, TelemetryRuleReach),
            ["GET /api/v1/notification-channels"] = (TenantReach.ConfinedToTheTokenTenant, NotificationChannelReach),
            ["GET /api/v1/notification-channels/{channelId}"] = (TenantReach.ConfinedToTheTokenTenant, NotificationChannelReach),
            ["POST /api/v1/notification-channels"] = (TenantReach.ConfinedToTheTokenTenant, NotificationChannelReach),
            ["PUT /api/v1/notification-channels/{channelId}/enabled"] = (TenantReach.ConfinedToTheTokenTenant, NotificationChannelReach),
            ["DELETE /api/v1/notification-channels/{channelId}"] = (TenantReach.ConfinedToTheTokenTenant, NotificationChannelReach),
            ["POST /api/v1/notification-channels/{channelId}/test"] = (TenantReach.ConfinedToTheTokenTenant, NotificationChannelReach),
            ["GET /api/v1/notification-providers"] = (TenantReach.ConfinedToTheTokenTenant, NotificationProviderReach),
            ["PUT /api/v1/notification-providers/smtp"] = (TenantReach.ConfinedToTheTokenTenant, NotificationProviderReach),
            ["POST /api/v1/notification-providers/smtp/test"] = (TenantReach.ConfinedToTheTokenTenant, NotificationProviderReach),
            ["DELETE /api/v1/notification-providers/smtp"] = (TenantReach.ConfinedToTheTokenTenant, NotificationProviderReach),
            ["PUT /api/v1/notification-providers/teams-graph"] = (TenantReach.ConfinedToTheTokenTenant, NotificationProviderReach),
            ["POST /api/v1/notification-providers/teams-graph/test"] = (TenantReach.ConfinedToTheTokenTenant, NotificationProviderReach),
            ["DELETE /api/v1/notification-providers/teams-graph"] = (TenantReach.ConfinedToTheTokenTenant, NotificationProviderReach),
            ["GET /api/v1/on-call/schedules"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["GET /api/v1/on-call/schedules/{scheduleId}"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["GET /api/v1/on-call/now"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["POST /api/v1/on-call/schedules"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["PUT /api/v1/on-call/schedules/{scheduleId}"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["DELETE /api/v1/on-call/schedules/{scheduleId}"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["POST /api/v1/on-call/schedules/{scheduleId}/shifts"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["DELETE /api/v1/on-call/shifts/{shiftId}"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            ["PUT /api/v1/on-call/shifts/{shiftId}/handover"] = (TenantReach.ConfinedToTheTokenTenant, OnCallReach),
            // ⚠️ The reason first written here was wrong, and the verdict was right for a
            // different reason than the one given. AdvisorStateService.MutateAsync looks up
            // (TenantId == tenantId && FindingKey == key) and INSERTS a row stamped with the
            // caller's tenant when nothing matches — so the id is never joined to the tenant's
            // computed finding set, and an arbitrary key creates a junk row rather than a 404.
            // Confined because the row carries the caller's own tenant either way.
            ["GET /api/v1/tickets"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "TicketOverviews reads the token tenant's queue; there is no tenant parameter."),
            ["GET /api/v1/tickets/search"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "TicketService.SearchAsync applies the token's tenant before the compiled query, so no "
                 + "query can reach another tenant's tickets."),
            ["GET /api/v1/tickets/{number}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The number is resolved inside the token's tenant (FindByNumberAsync); another "
                 + "tenant's number is no ticket here and answers 404."),
            ["POST /api/v1/tickets/{number}/tags"] =
                (TenantReach.ConfinedToTheTokenTenant, "Number resolved inside the token's tenant first."),
            ["DELETE /api/v1/tickets/{number}/tags/{tag}"] =
                (TenantReach.ConfinedToTheTokenTenant, "Number resolved inside the token's tenant first."),
            ["POST /api/v1/tickets/{number}/links"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Both numbers are looked up inside the token's tenant; a link to another tenant's "
                 + "ticket is refused as no such ticket."),
            ["DELETE /api/v1/tickets/{number}/links/{linkId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The link row is matched on the token's tenant as well as on the ticket."),
            ["POST /api/v1/tickets/{number}/merge"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Both the duplicate and the original are looked up inside the token's tenant, and "
                 + "a merge across customers is refused besides."),
            ["PUT /api/v1/tickets/{number}/reminder"] =
                (TenantReach.ConfinedToTheTokenTenant, "Number resolved inside the token's tenant first."),
            ["DELETE /api/v1/tickets/{number}/reminder"] =
                (TenantReach.ConfinedToTheTokenTenant, "Number resolved inside the token's tenant first."),
            ["POST /api/v1/tickets/{number}/notes"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Number resolved inside the token's tenant; AddEventAsync checks the tenant again."),
            ["POST /api/v1/advisor/findings/{findingId}/acknowledge"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The state row is written with the caller's own tenant id; an unknown finding "
                 + "key inserts a row for that tenant rather than reaching another's."),
            ["GET /api/v1/feedback"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "FeedbackService.ListAsync filters on the token's tenant; the status query "
                 + "parameter narrows within it and no id is accepted."),
            // ⚠️ Takes a clusterId, and the log layer does not refuse a foreign one, so the route's
            // own IFleetApi.GetClusterAsync(tenantId, clusterId) is what confines this.
            ["GET /api/v1/logs/query"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The cluster is looked up under the token's tenant first, and a foreign id is a 404."),
            ["GET /api/v1/error-issues"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "ErrorTrackingService.ListAsync filters on the token's tenant; the status query "
                 + "parameter narrows within it and no id is accepted."),
            ["GET /api/v1/slos"] =
                (TenantReach.ConfinedToTheTokenTenant, "Tenant predicate; no caller-supplied id."),
            ["GET /api/v1/synthetic-checks"] =
                (TenantReach.ConfinedToTheTokenTenant, "Tenant predicate; no caller-supplied id."),
            ["GET /api/v1/error-budgets"] =
                (TenantReach.ConfinedToTheTokenTenant, "Tenant predicate; no caller-supplied id."),
            ["GET /api/v1/upgrades"] =
                (TenantReach.ConfinedToTheTokenTenant, "Tenant predicate; no route, query or body parameter at all."),
            ["GET /api/v1/rollouts"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Rollout judgements are read under a tenant predicate; the route accepts no "
                 + "parameter a caller could redirect."),

            // ⚠️ These three read a process-wide *ScanCache singleton rather than the database,
            // which is the shape that would leak across tenants if the cache were keyed wrongly.
            // Checked specifically: the lookup is by the principal's tenant.
            ["GET /api/v1/drift"] =
                (TenantReach.ConfinedToTheTokenTenant, "DriftScanCache is read by the principal's tenant id."),
            ["GET /api/v1/supply-chain"] =
                (TenantReach.ConfinedToTheTokenTenant, "SupplyChainScanCache is read by the principal's tenant id."),
            ["GET /api/v1/disaster-recovery"] =
                (TenantReach.ConfinedToTheTokenTenant, "DrScanCache is read by the principal's tenant id."),

            ["GET /api/v1/cost"] =
                (TenantReach.ConfinedToTheTokenTenant, "CostScanCache is read by the principal's tenant id."),
            // ⚠️ Three caller-supplied ids, not one. The reason first written here named only
            // customerId; the route also takes appId and clusterId, and all three are ANDed onto
            // a query already carrying e.TenantId == tenantId. A reason that names one of three
            // filters is how the fourth gets added unchecked.
            ["GET /api/v1/cost/history"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Tenant predicate in SQL; the optional customerId, appId and clusterId filters "
                 + "are each ANDed onto it, and the side queries clusterId reaches keep their own."),
            ["GET /api/v1/cost/months"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "Ledger rows are summed under e.TenantId == tenantId, and the route passes "
                 + "customerId: null rather than accepting one."),

            ["GET /api/v1/cost-rates"] =
                (TenantReach.ConfinedToTheTokenTenant, "Rates are selected through the tenant's own clusters."),
            ["GET /api/v1/cost-rates/{clusterId}"] =
                (TenantReach.ConfinedToTheTokenTenant, "Ownership of clusterId is established against the token's tenant first."),
            ["PUT /api/v1/cost-rates/{clusterId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "PatchAsync refuses on AnyAsync(c => c.Id == clusterId && c.TenantId == tenantId) "
                 + "before it touches the row, so the write cannot reach a foreign cluster."),
            ["DELETE /api/v1/cost-rates/{clusterId}"] =
                (TenantReach.ConfinedToTheTokenTenant,
                 "The delete is scoped through Cluster.TenantId, so a foreign cluster id matches "
                 + "no row rather than deleting one."),

            ["GET /scim/v2/ServiceProviderConfig"] =
                (TenantReach.NoTenantData, "A static SCIM capability document; no data of any tenant's."),

            // ⚠️ The exception, and the whole reason this file exists. Six routes, all of them.
            // ScimUserService queries IdentityDbContext.ApplicationUsers with no tenant predicate
            // and no SCIM method accepts a tenant id — it cannot, because ApplicationUser has no
            // tenant column; tenancy lives in TenantMembership. ScimEndpoints never calls
            // GetApiPrincipal at all. (An earlier draft cited docs/api-scope-coverage.md here;
            // that file lands with a different branch, so the reason is stated in full above
            // rather than pointed at. A dangling pointer is how an exemption loses its reason.)
            ["GET /scim/v2/Users"] =
                (TenantReach.InstallationWide,
                 "Enumerates every account in the installation — sign-in name, email, enabled "
                 + "flag — 200 at a time with pagination. No tenant predicate."),
            ["GET /scim/v2/Users/{id}"] =
                (TenantReach.InstallationWide, "Fetches any account by id, with no tenant check on the row."),
            ["POST /scim/v2/Users"] =
                (TenantReach.InstallationWide, "Creates an installation-wide account with no membership in the calling tenant."),
            ["PUT /scim/v2/Users/{id}"] =
                (TenantReach.InstallationWide, "Replaces any account by id, with no tenant check on the row."),
            ["PATCH /scim/v2/Users/{id}"] =
                (TenantReach.InstallationWide,
                 "Deprovisions any account by id. The lockout is immediate and stamps the security "
                 + "stamp, so it signs the user out of every session and keeps them out."),
            ["DELETE /scim/v2/Users/{id}"] =
                (TenantReach.InstallationWide, "Deletes (locks out) any account by id, with no tenant check on the row."),
        };

    /// <summary>
    /// Names a caller-supplied parameter would use to point a request at a tenant. Matched as a
    /// substring, case-insensitively, so <c>tenantId</c>, <c>tenant_slug</c> and <c>TenantSlug</c>
    /// are all caught.
    /// </summary>
    private static readonly string[] TenantParameterNames = ["tenant"];

    /// <summary>
    /// How many times <c>PublicApiEndpoints.cs</c> reads the API principal: once per /api/v1
    /// operation. Measured, not bounded — see the assertion for why a bound was not enough.
    ///
    /// <para>36 → 47 with the ten ticket routes: one read each for the tenant, and one in the
    /// shared <c>Actor(ctx)</c> helper that names the token on the ticket's history. The helper
    /// reads only the token's name, never a tenant.</para>
    ///
    /// <para>48 → 54 with the six deployment-source routes (read, resources, chart, values, Git,
    /// manifest): one tenant read each.</para>
    ///
    /// <para>54 → 60: the cluster-component routes. Their merge with the deployment-source routes
    /// took one side's number instead of counting the combined file; measured here.</para>
    ///
    /// <para>60 → 84 with the 24 blueprint routes, one read each.</para>
    ///
    /// <para>84 → 98 with the eight Kyverno policy routes and the six autoscaler routes, one read each.</para>
    ///
    /// <para>98 → 108 with the ten routes of an app's vault, one read each.</para>
    ///
    /// <para>108 → 125 with the seventeen Postgres cluster routes, one read each.</para>
    ///
    /// <para>125 → 131 with the six Postgres backup, restore and upgrade routes, one read each.</para>
    ///
    /// <para>131 → 133 with the Postgres major upgrade and restore in place, one read each.</para>
    ///
    /// <para>133 → 149 with the sixteen MongoDB cluster routes, one read each.</para>
    ///
    /// <para>149 → 150 with rotating a MongoDB database's password, one read.</para>
    ///
    /// <para>150 → 155 with a MongoDB cluster's backups: listing them, checking the schedule,
    /// backing up now, setting the schedule and limits, and cleaning up, one read each.</para>
    ///
    /// <para>155 → 165 with the ten Redis cluster routes, one read each.</para>
    ///
    /// <para>165 → 173 with the eight RabbitMQ broker routes, one read each.</para>
    ///
    /// <para>173 → 186 with the thirteen Elasticsearch cluster, user and binding routes, one read each.</para>
    ///
    /// <para>186 → 203 with the seventeen storage link, bucket and binding routes, one read each.</para>
    ///
    /// <para>203 → 219 with the sixteen incident, maintenance window and silence routes, one read each.</para>
    ///
    /// <para>219 → 231 with the twelve routing rule and telemetry alert rule routes, one read each.</para>
    ///
    /// <para>231 → 237 with the six notification channel routes, one read each.</para>
    ///
    /// <para>237 → 246 with the nine on-call routes, one read each.</para>
    /// <para>246 → 253 with the seven notification-provider routes, one read each.</para>
    ///
    /// <para>253 → 254 with ending a silence early, one read.</para>
    /// </summary>
    private const int ApiV1PrincipalReads = 254;

    private IReadOnlyList<string> DocumentedOperations()
    {
        fixture.GenerationFailure.Should().BeNull(
            "every assertion below reads the generated document, so a generation failure must be "
            + "reported as itself rather than as an empty document that silently passes");

        return
        [
            .. from operation in fixture.Operations
               select $"{operation.Method} {operation.Path}"
        ];
    }

    /// <summary>
    /// ⚠️ The measure, not the finding: a comparison against an empty document passes every
    /// assertion below.
    /// </summary>
    [Fact]
    public void Both_sides_of_the_comparison_were_actually_found()
    {
        DocumentedOperations().Should().HaveCountGreaterThan(20,
            "the API had 31 operations when this was written");

        Reaches.Values.Select(v => v.Reach).Distinct().Should().HaveCountGreaterThan(1,
            "a table where every operation carries the same verdict is not a measurement");

        // ⚠️ The parameter collection itself, not just the operations. If generation stopped
        // emitting parameters, No_operation_accepts_a_tenant_from_the_caller would iterate
        // nothing and pass on an API with eight route-parameterised operations.
        IReadOnlyList<(string Operation, string Source, string Name)> supplied = CallerSuppliedNames();

        supplied.Should().Contain(n => n.Source == "Path",
            "eight operations take a route parameter, so none being visible means the check is "
            + "passing because it inspected nothing");

        supplied.Should().Contain(n => n.Source == "Query", "several take a query parameter; same reason");
    }

    /// <summary>
    /// The composition of the table, pinned.
    ///
    /// <para>⚠️ <b>Review found this file's weakest point by replay, and it was here.</b> The
    /// assertions pinned the <see cref="TenantReach.InstallationWide"/> set and the key set and
    /// nothing else, so 25 of 31 verdicts could be changed to a wrong value with every test green.
    /// <see cref="TenantReach.NoTenantData"/> was the escape hatch: all 23 confined rows could be
    /// relabelled as touching no tenant data, and
    /// <see cref="Both_sides_of_the_comparison_were_actually_found"/> would still see two distinct
    /// verdicts and pass. Two is small enough to name, so it is named.</para>
    /// </summary>
    [Fact]
    public void The_two_operations_that_touch_no_tenant_data_are_named()
    {
        string[] noTenantData =
        [
            .. from entry in Reaches
               where entry.Value.Reach == TenantReach.NoTenantData
               orderby entry.Key
               select entry.Key
        ];

        noTenantData.Should().BeEquivalentTo([
            "GET /api/v1/catalog",
            "GET /api/v1/catalog/{key}",
            "GET /api/v1/whoami",
            "GET /scim/v2/ServiceProviderConfig",
        ], "relabelling a confined operation as touching no tenant data would otherwise hide it "
         + "from every assertion in this file");

        Reaches.Values.Count(v => v.Reach == TenantReach.ConfinedToTheTokenTenant)
            .Should().Be(252, "the three counts have to add up to the operation count, or a row "
                + "has gone missing from the arithmetic");
    }

    /// <summary>
    /// Every row says why — not only the ones that leave the tenant.
    ///
    /// <para>⚠️ The first version checked a reason's length only for
    /// <see cref="TenantReach.InstallationWide"/> rows and <c>continue</c>d past the other 25, so
    /// a confined row could carry the empty string. The reason is the only part of a confined row
    /// a reader can check against the code, which makes it the only part worth having.</para>
    /// </summary>
    [Fact]
    public void Every_operation_says_why_it_reaches_what_it_reaches()
    {
        foreach ((string operation, (TenantReach _, string why)) in Reaches)
        {
            why.Should().NotBeNullOrWhiteSpace("{0} has no stated reason", operation);
            why.Length.Should().BeGreaterThan(25,
                "{0}'s reason has to name the mechanism — a predicate, a cache key, a guard — "
                + "because a verdict with no mechanism cannot be checked against the code by the "
                + "next person to read it", operation);
        }
    }

    /// <summary>
    /// ⭐ Declare or refuse. A route added without an entry here fails, which is the point: the
    /// API is going to grow by many routes, and "did anyone check the tenancy" is not a question
    /// that survives being optional.
    /// </summary>
    [Fact]
    public void Every_operation_declares_how_far_it_reaches()
    {
        DocumentedOperations().Should().BeEquivalentTo(Reaches.Keys,
            "every operation must state whether it is confined to the token's tenant, and every "
            + "entry here must name an operation that still exists");
    }

    /// <summary>
    /// Every name by which a caller could supply a tenant, across every operation: path, query,
    /// header and cookie parameters, and the properties of a request body.
    ///
    /// <para>⚠️ The request body half is not decoration. An earlier version of this read only
    /// <c>operation.Parameters</c>, and a body property named <c>tenantId</c> is not a parameter —
    /// it lives under <c>requestBody.content[*].schema</c>. So the assertion's name claimed "from
    /// the caller" while checking only some of the ways a caller supplies things, which is the
    /// same overclaim this file exists to stop. <c>PUT /api/v1/cost-rates/{clusterId}</c> takes a
    /// body, so the gap was reachable rather than theoretical.</para>
    /// </summary>
    private IReadOnlyList<(string Operation, string Source, string Name)> CallerSuppliedNames()
    {
        fixture.GenerationFailure.Should().BeNull();

        OpenApiDocument document = fixture.Document!;
        List<(string, string, string)> names = [];

        foreach ((string path, IOpenApiPathItem item) in document.Paths ?? [])
        {
            foreach ((HttpMethod verb, OpenApiOperation operation) in item.Operations ?? [])
            {
                string where = $"{verb.Method.ToUpperInvariant()} {path}";

                // Operation-level AND path-item-level: a parameter declared on the path item
                // applies to every operation under it and is a legal OpenAPI location, so reading
                // only the operation's own list would leave a place for one to hide.
                foreach (IOpenApiParameter parameter in
                         (operation.Parameters ?? []).Concat(item.Parameters ?? []))
                {
                    names.Add((where, parameter.In?.ToString() ?? "parameter", parameter.Name ?? ""));
                }

                foreach ((string media, OpenApiMediaType content) in
                         operation.RequestBody?.Content ?? new Dictionary<string, OpenApiMediaType>())
                {
                    foreach (string property in PropertyNames(content.Schema))
                    {
                        names.Add((where, $"body({media})", property));
                    }
                }
            }
        }

        return names;
    }

    /// <summary>
    /// A schema's property names.
    ///
    /// <para>⚠️ <b>Measured, because the obvious guess was wrong.</b> The body schema for a record
    /// parameter IS an <c>OpenApiSchemaReference</c> rather than an inline object — probed, and it
    /// is — so this first resolved the reference through <c>Components.Schemas</c> by hand, with a
    /// comment saying that was what stopped the check inspecting air. Removing that branch changed
    /// nothing: in OpenAPI.NET v2 a reference proxies to its target, so <c>.Properties</c> on the
    /// reference returns the target's nine properties directly. The branch was dead code carrying
    /// a false rationale, which is worse than no branch.</para>
    ///
    /// <para>So the protection is <see cref="The_body_inspection_actually_reaches_a_body"/>, which
    /// names a property the body is known to carry. If a future version stops proxying, that test
    /// fails rather than this one quietly returning nothing.</para>
    /// </summary>
    private static IEnumerable<string> PropertyNames(IOpenApiSchema? schema) =>
        schema?.Properties?.Keys ?? (IEnumerable<string>)[];

    /// <summary>
    /// ⭐ The property the file claims about itself, asserted literally: no operation accepts a
    /// tenant from the caller — by parameter or by request body.
    /// </summary>
    [Fact]
    public void No_operation_accepts_a_tenant_from_the_caller()
    {
        foreach ((string operation, string source, string name) in CallerSuppliedNames())
        {
            TenantParameterNames.Should().NotContain(
                n => name.Contains(n, StringComparison.OrdinalIgnoreCase),
                "{0} accepts '{1}' as {2}, so a caller can point it at a tenant of their "
                + "choosing — which is the one thing the API promises cannot happen",
                operation, name, source);
        }
    }

    /// <summary>
    /// ⚠️ The measure for the body half. A <c>$ref</c> that failed to resolve, or a document that
    /// stopped describing request bodies, would make the check above inspect nothing and report a
    /// clean bill of health. This fails if no body property is found anywhere.
    /// </summary>
    [Fact]
    public void The_body_inspection_actually_reaches_a_body()
    {
        IReadOnlyList<(string Operation, string Source, string Name)> supplied = CallerSuppliedNames();

        supplied.Should().Contain(
            n => n.Source.StartsWith("body(", StringComparison.Ordinal),
            "PUT /api/v1/cost-rates/{clusterId} takes a CostRateInput body, so at least one body "
            + "property must be visible — otherwise the tenant check above is reading air");

        supplied.Should().Contain(
            n => n.Source.StartsWith("body(", StringComparison.Ordinal)
                 && n.Name.Equals("chargeIdleCapacity", StringComparison.OrdinalIgnoreCase),
            "naming one property the body is known to carry keeps this from passing on a body "
            + "schema that resolved to some other type's properties");
    }

    /// <summary>
    /// The exception is exactly the six SCIM user routes — not five, and not seven.
    /// </summary>
    [Fact]
    public void Only_the_scim_user_routes_reach_beyond_the_token_tenant()
    {
        string[] installationWide =
        [
            .. from entry in Reaches
               where entry.Value.Reach == TenantReach.InstallationWide
               orderby entry.Key
               select entry.Key
        ];

        installationWide.Should().BeEquivalentTo([
            "DELETE /scim/v2/Users/{id}",
            "GET /scim/v2/Users",
            "GET /scim/v2/Users/{id}",
            "PATCH /scim/v2/Users/{id}",
            "POST /scim/v2/Users",
            "PUT /scim/v2/Users/{id}",
        ], "an operation joining this set is a decision, not a refactor");
    }

    /// <summary>Every operation that leaves the tenant says what it reaches and how.</summary>
    [Fact]
    public void Every_operation_that_leaves_the_tenant_states_what_it_reaches()
    {
        foreach ((string operation, (TenantReach reach, string why)) in Reaches)
        {
            if (reach != TenantReach.InstallationWide)
            {
                continue;
            }

            why.Should().NotBeNullOrWhiteSpace();
            why.Length.Should().BeGreaterThan(40,
                "{0} reaches other tenants' data, and a one-word reason is how an exemption "
                + "outlives the thing that justified it", operation);
        }
    }

    /// <summary>
    /// ⚠️ The self-retiring half, and the one countable cross-check available: the file serving
    /// the unconfined routes does not read the token's tenant, and the file serving the confined
    /// ones does.
    ///
    /// <para>So when SCIM is given a tenant predicate this test FAILS, and whoever fixes it is
    /// forced to move those six rows out of <see cref="TenantReach.InstallationWide"/> rather than
    /// leaving a table that describes a defect no longer present. A reason nobody is obliged to
    /// revisit is how a wrong rationale stays green for a year.</para>
    ///
    /// <para>⚠️ Line comments are stripped before matching. <c>RazorGodContextRatchetTests</c>
    /// records a scan that counted a code COMMENT about its own subject and reported two
    /// components that inject nothing; the comment immediately above the SCIM rows in this very
    /// file names <c>GetApiPrincipal</c>, so without stripping, this assertion would be reading
    /// its own prose.</para>
    /// </summary>
    [Fact]
    public void The_file_serving_the_unconfined_routes_does_not_read_the_token_tenant()
    {
        static int PrincipalReads(string relativePath)
        {
            string source = File.ReadAllText(Path.Combine(RepoRoot(), relativePath));
            // Block comments as well as line comments. With only `//` stripped, one
            // `/* ... */` naming .GetApiPrincipal() four times would buy four routes' worth of
            // headroom under the count below — review found exactly that.
            string stripped = Regex.Replace(source, @"/\*.*?\*/", "", RegexOptions.Singleline);
            stripped = Regex.Replace(stripped, @"//[^\n]*", "");

            return Regex.Matches(stripped, @"\.GetApiPrincipal\(\)").Count;
        }

        PrincipalReads(Path.Combine("src", "EntKube.Web", "Services", "Scim", "ScimEndpoints.cs"))
            .Should().Be(0,
                "the six SCIM user routes are banked as InstallationWide precisely because this "
                + "file never asks who is calling. If it now does, the bank above is describing a "
                + "defect that may have been fixed, and has to be re-measured rather than trusted");

        PrincipalReads(Path.Combine("src", "EntKube.Web", "Services", "PublicApi", "PublicApiEndpoints.cs"))
            .Should().Be(ApiV1PrincipalReads,
                "the /api/v1 operations read the principal exactly once each (plus the ticket routes' Actor helper) — measured, not "
                + "assumed. This was BeGreaterThan(20), which left three routes free to stop "
                + "scoping themselves with nothing noticing, and the doc never stated the real "
                + "number so a reader could not see the slack was 12.5%. ⚠️ A legitimate "
                + "refactor — extracting a Tenant(ctx) funnel, or splitting this 987-line file — "
                + "fails here with confinement perfect. That is a prompt to re-measure, not a "
                + "defect to work around");
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "charts")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
